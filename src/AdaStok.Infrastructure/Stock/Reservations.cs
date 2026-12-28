using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

public sealed record HeldItem(ItemRow Item, decimal Remaining);
public sealed record ReservationRow(Guid Id, string Number, string SiteCode, string? Party, DateOnly Until, bool Late, IReadOnlyList<HeldItem> Items);
public sealed record ReservationList(IReadOnlyList<ReservationRow> Open, WorkList Work);

/// <summary>Where some of the goods are kept now. Moving a reservation to another place opens a new one of these and empties the old one.</summary>
public sealed record KeptAt(Guid HoldId, PlaceView Place, decimal Remaining);

/// <summary>Handed over and given back are what already left this reservation. With what is still kept they always add up to the quantity.</summary>
public sealed record ReservationLine(ItemRow Item, decimal Quantity, decimal HandedOver, decimal GivenBack, decimal Remaining, IReadOnlyList<KeptAt> Kept);
public sealed record RelatedDocument(DocumentLink Document, DocumentState State, bool Cancelled, DateTimeOffset At, string By, string? Reason, Guid SiteId, bool MayOpen = true);
public sealed record ReservationView(Guid Id, string Number, SiteView Site, string? Party, string? Note, string MadeBy, DateTimeOffset MadeAt, DateOnly Until, bool Late, IReadOnlyList<ReservationLine> Lines,
    IReadOnlyList<RelatedDocument> Events, bool MayHandOver, bool MayRelease, bool MayExtend, IReadOnlyList<PlaceView> MoveTo, DateOnly Today);

/// <summary>
/// Goods kept for a customer. They stay on the shelf but are no longer available to anyone else, until they are
/// handed over, given back or the last day passes.
/// </summary>
public sealed class Reservations(TenantGate gate, StockWork work)
{
    /// <summary>The recorded reason when the clock gave the goods back.</summary>
    public const string Expired = "expired";
    private static readonly Needs ToSee = new(Permissions.ReadStock, Module: Modules.Reservations);

    public async Task<Visit<ReservationList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default)
    {
        // The form and the unfinished drafts come from the shared draft service, which also checks the permission.
        var drafts = await work.ListAsync(caller, tenantId, DocumentKind.Hold, cancel);
        if (!drafts.Result.Ok) return new(drafts.Shell, drafts.Result.Error!);
        return await gate.RunAsync<ReservationList>(caller, tenantId, ToSee, async scope =>
        {
            var sites = drafts.Result.Value.Sites.Select(s => s.Id).ToList();
            return new ReservationList(await OpenAsync(scope, scope.Db.Holds.Where(h => sites.Contains(h.Location.SiteId)), cancel), drafts.Result.Value);
        }, cancel);
    }

    public Task<Visit<ReservationView>> GetAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<ReservationView>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            var document = await db.Documents.AsNoTracking().Include(d => d.Site).Include(d => d.CreatedBy).SingleOrDefaultAsync(d => d.Id == documentId && d.Kind == DocumentKind.Hold && d.State == DocumentState.Posted, cancel);
            if (document is null || !scope.Can(Permissions.ReadStock, document.SiteId)) return Error.NotFound;
            var holds = await db.Holds.AsNoTracking().Where(h => h.DocumentId == documentId).OrderBy(h => h.Id).ToListAsync(cancel);
            var ids = holds.Select(h => h.Id).ToList();
            var events = await db.Movements.AsNoTracking().Where(m => m.HoldId != null && ids.Contains(m.HoldId.Value)).GroupBy(m => new { m.SkuId, Shipped = m.Delta != 0, m.Posting.Document.Kind }).Select(g => new { g.Key.SkuId, g.Key.Shipped, g.Key.Kind, Sum = g.Sum(m => m.ReservedDelta) }).ToListAsync(cancel);
            var places = (await db.Locations.AsNoTracking().Where(l => l.SiteId == document.SiteId && l.Kind == LocationKind.Sellable).OrderByDescending(l => l.IsMain).ThenBy(l => l.Code).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).ToListAsync(cancel)).ToDictionary(p => p.Id);
            var skus = holds.Select(h => h.SkuId).ToList();
            var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            var open = holds.Any(h => h.Remaining > 0);
            var until = holds.Max(h => h.ExpiresAt);
            var mayRelease = MayRelease(scope, document.SiteId);
            return new ReservationView(document.Id, document.Number, new(document.SiteId, document.Site.Code, document.Site.Name, document.Site.Active), document.Party, document.Note, document.CreatedBy.DisplayName, document.CreatedAt,
                LastDay(scope, until), open && until <= scope.Now,
                [.. holds.GroupBy(h => h.SkuId).Select(g => new ReservationLine(items[g.Key], events.Where(e => e.SkuId == g.Key && e.Kind == DocumentKind.Hold).Sum(e => e.Sum), -events.Where(e => e.SkuId == g.Key && e.Shipped).Sum(e => e.Sum),
                    -events.Where(e => e.SkuId == g.Key && e.Kind == DocumentKind.Unhold).Sum(e => e.Sum), g.Sum(h => h.Remaining), [.. g.Where(h => h.Remaining > 0).Select(h => new KeptAt(h.Id, places[h.LocationId], h.Remaining))]))],
                await RelatedAsync(db, documentId, cancel),
                open && scope.Can(Permissions.Issue, document.SiteId) && scope.Settings.Modules.Contains(Modules.DirectIssue), open && mayRelease, open && scope.Can(Permissions.Reserve, document.SiteId),
                open && mayRelease && places.Values.Count(p => p.Active) > 1 ? [.. places.Values.Where(p => p.Active)] : [], Ledger.Today(scope));
        }, cancel);

    /// <summary>Opens a goods-out draft with everything that is still reserved. The person lowers it when the customer takes less.</summary>
    public Task<Visit<Guid>> HandOverAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee with { Permission = Permissions.Issue }, async scope =>
        {
            var hold = await LockAsync(scope, documentId, cancel);
            if (hold is null) return Error.NotFound;
            if (!scope.Can(Permissions.Issue, hold.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Issue);
            if (await scope.Db.Documents.Where(d => d.ParentId == documentId && d.Kind == DocumentKind.Issue && d.State == DocumentState.Draft).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(cancel) is { } unfinished) return unfinished;
            var open = await scope.Db.Holds.AsNoTracking().Where(h => h.DocumentId == documentId && h.Remaining > 0).OrderBy(h => h.Id).ToListAsync(cancel);
            if (open.Count == 0) return Error.Conflict("hold_empty");
            var draft = await Ledger.NewDocumentAsync(scope, DocumentKind.Issue, hold.SiteId, Ledger.Today(scope), cancel, open[0].LocationId);
            (draft.ParentId, draft.Party, draft.Reason, draft.ExchangeId) = (documentId, hold.Party, "sale", hold.ExchangeId);
            var asked = await scope.Db.DocumentLines.AsNoTracking().Include(l => l.Pack).Where(l => l.DocumentId == documentId).ToDictionaryAsync(l => l.Id, l => l.Pack, cancel);
            var skus = open.Select(h => h.SkuId).ToList();
            var units = await scope.Db.Packs.AsNoTracking().Where(p => p.IsBase && skus.Contains(p.SkuId)).ToDictionaryAsync(p => p.SkuId, cancel);
            var number = 0;
            foreach (var h in open)
            {
                // In the pack it was reserved in, unless what is left no longer fills whole packs.
                var pack = asked.GetValueOrDefault(h.Id) is { } same && Units.Fits(h.Remaining / same.Factor, same.EntryScale) ? same : units[h.SkuId];
                scope.Db.DocumentLines.Add(Ledger.NewLine(scope, draft, ++number, h.SkuId, pack.Id, pack.Factor, h.LocationId, h.Remaining / pack.Factor, h.Id));
            }
            return draft.Id;
        }, cancel);

    /// <summary>Gives reserved goods back to the shelf. Amounts are in the counting unit of each item.</summary>
    public Task<Visit<Guid>> ReleaseAsync(Caller caller, Guid tenantId, Guid documentId, IReadOnlyDictionary<Guid, string> typed, string? reason, Guid commandKey, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee, async scope =>
        {
            var hold = await LockAsync(scope, documentId, cancel);
            if (hold is null) return Error.NotFound;
            if (!MayRelease(scope, hold.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Reserve);
            var why = Variants.Clean(reason);
            var fingerprint = Ledger.Fingerprint(["release", documentId, why, .. typed.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value.Trim()}")]);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "ReleaseReason");

            var holds = await scope.Db.Holds.AsNoTracking().Include(h => h.Sku).Where(h => h.DocumentId == documentId).OrderBy(h => h.Id).ToListAsync(cancel);
            var amounts = new List<(Hold Hold, decimal Amount)>();
            foreach (var h in holds)
            {
                var text = typed.GetValueOrDefault(h.Id)?.Trim() ?? "";
                if (text.Length == 0) continue;
                if (await IsCodeAsync(scope.Db, text, cancel)) return Error.Invalid("quantity_is_code", h.Id.ToString()) with { Names = [text] };
                if (Numbers.Parse(text, scope.Settings.Locale) is not { } amount) return Error.Invalid("number_format", h.Id.ToString()) with { Names = [scope.Settings.Locale] };
                if (!Units.Fits(amount, h.Sku.Scale)) return Error.Invalid("line_fraction", h.Id.ToString());
                if (amount > 0) amounts.Add((h, amount));
            }
            if (amounts.Count == 0) return Error.Conflict("release_nothing");
            var released = await GiveBackAsync(scope, hold, amounts, why, commandKey, cancel);
            if (!released.Ok) return released.Error!;
            Ledger.Remember(scope, commandKey, fingerprint, released.Value.Id);
            scope.Audit("hold.released", hold.Number, ("by", released.Value.Number), ("note", why));
            return released.Value.Id;
        }, cancel);

    /// <summary>
    /// Keeps the same goods for the same customer at another place in the site. The old promise ends and the new one
    /// starts in one step, so nobody can take the goods in between. It is needed before handing them over from there.
    /// </summary>
    public Task<Visit<Guid>> MoveAsync(Caller caller, Guid tenantId, Guid documentId, Guid holdId, Guid toPlaceId, Guid commandKey, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee, async scope =>
        {
            var reservation = await LockAsync(scope, documentId, cancel);
            if (reservation is null) return Error.NotFound;
            if (!MayRelease(scope, reservation.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Reserve);
            var fingerprint = Ledger.Fingerprint("rehold", documentId, holdId, toPlaceId);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;
            if (await Places.ShelfAsync(scope.Db, reservation.SiteId, toPlaceId, cancel) is not { } to) return Error.Invalid("move_to", "Place");
            var hold = (await LockOpenAsync(scope, documentId, cancel)).SingleOrDefault(h => h.Id == holdId);
            if (hold is null) return Error.Conflict("hold_empty");
            if (hold.LocationId == to) return Error.Invalid("move_same", "Place");
            if ((await Counts.HiddenAsync(scope, reservation.SiteId, cancel)).Contains(hold.SkuId)) return Error.Conflict("counting_now", names: await Ledger.CodesAsync(scope, [hold.SkuId], cancel));

            var document = await Ledger.NewDocumentAsync(scope, DocumentKind.Rehold, reservation.SiteId, Ledger.Today(scope), cancel, hold.LocationId, to);
            (document.ParentId, document.Party) = (documentId, reservation.Party);
            var unit = await scope.Db.Packs.Where(p => p.SkuId == hold.SkuId && p.IsBase).Select(p => p.Id).SingleAsync(cancel);
            var line = Ledger.NewLine(scope, document, 1, hold.SkuId, unit, 1, hold.LocationId, hold.Remaining, holdId);
            line.ToLocationId = to;
            scope.Db.DocumentLines.Add(line);
            var kept = NewHold(documentId, line, hold.ExpiresAt);
            kept.LocationId = to;
            scope.Db.Holds.Add(kept);
            var posting = await Ledger.PostAsync(scope, document, commandKey, [.. WorkRules.Changes(DocumentKind.Rehold, line)], null, cancel);
            if (!posting.Ok) return posting.Error is { Code: "not_enough" or "only_reserved_left" } full ? full with { Code = "not_free_there", Field = "Place" } : posting.Error!;
            Ledger.Remember(scope, commandKey, fingerprint, document.Id);
            scope.Audit("hold.moved", reservation.Number, ("by", document.Number));
            return document.Id;
        }, cancel);

    public Task<Visit<bool>> ExtendAsync(Caller caller, Guid tenantId, Guid documentId, DateOnly? until, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, ToSee with { Permission = Permissions.Reserve }, async scope =>
        {
            var hold = await LockAsync(scope, documentId, cancel);
            if (hold is null) return Error.NotFound;
            if (!scope.Can(Permissions.Reserve, hold.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Reserve);
            var today = Ledger.Today(scope);
            if (until is not { } day || day < today || day > today.AddDays(365)) return Error.Invalid("hold_date", "Until");
            var open = await LockOpenAsync(scope, documentId, cancel);
            if (open.Count == 0) return Error.Conflict("hold_empty");
            var from = LastDay(scope, open.Max(h => h.ExpiresAt));
            open.ForEach(h => h.ExpiresAt = Ledger.EndOf(scope, day));
            if (from != day) scope.Audit("hold.extended", hold.Number, ("until", $"{from:yyyy-MM-dd} > {day:yyyy-MM-dd}"));
            return true;
        }, cancel);

    /// <summary>Gives back what nobody collected in time. The clock calls this, not a person, and the history says so.</summary>
    public async Task ReleaseExpiredAsync(CancellationToken cancel = default)
    {
        foreach (var tenantId in await gate.WithExpiredHoldsAsync(cancel)) await ReleaseExpiredAsync(tenantId, cancel);
    }

    internal Task<Outcome<int>> ReleaseExpiredAsync(Guid tenantId, CancellationToken cancel = default) =>
        gate.AutomaticallyAsync<int>(tenantId, async scope =>
        {
            // Goods whose stock is disputed do not move, also not back to the shelf. The others are not kept waiting for them.
            var disputed = await Checkups.DisputedAsync(scope.Db, cancel);
            var late = await scope.Db.Holds.Where(h => h.Remaining > 0 && h.ExpiresAt <= scope.Now && !disputed.Contains(h.SkuId)).Select(h => h.DocumentId).Distinct().OrderBy(d => d).Take(200).ToListAsync(cancel);
            foreach (var documentId in late)
            {
                if (await LockAsync(scope, documentId, cancel) is not { } hold) continue;
                // Read again under the lock. A hand-over or a new date may have been saved a moment ago.
                var open = (await LockOpenAsync(scope, documentId, cancel)).Where(h => h.ExpiresAt <= scope.Now && !disputed.Contains(h.SkuId)).ToList();
                if (open.Count == 0) continue;
                var released = await GiveBackAsync(scope, hold, [.. open.Select(h => (h, h.Remaining))], Expired, Guid.NewGuid(), cancel);
                if (!released.Ok) return released.Error!;
                scope.Audit("hold.expired", hold.Number, ("by", released.Value.Number));
                await scope.Db.SaveChangesAsync(cancel);
            }
            return late.Count;
        }, cancel);

    internal static Hold NewHold(Guid reservationId, DocumentLine line, DateTimeOffset expiresAt) =>
        new() { TenantId = line.TenantId, Id = line.Id, DocumentId = reservationId, SkuId = line.SkuId, LocationId = line.LocationId, Quantity = line.Quantity!.Value, ExpiresAt = expiresAt };

    internal static async Task<IReadOnlyList<ReservationRow>> OpenAsync(TenantScope scope, IQueryable<Hold> holds, CancellationToken cancel)
    {
        var rows = await holds.AsNoTracking().Where(h => h.Remaining > 0).OrderBy(h => h.ExpiresAt).ThenBy(h => h.DocumentId).Take(300)
            .Select(h => new { h.DocumentId, h.Document.Number, Site = h.Document.Site.Code, h.Document.Party, h.ExpiresAt, h.SkuId, h.Remaining }).ToListAsync(cancel);
        var skus = rows.Select(r => r.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(scope.Db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        return [.. rows.GroupBy(r => (r.DocumentId, r.Number, r.Site, r.Party)).Select(g => new ReservationRow(g.Key.DocumentId, g.Key.Number, g.Key.Site, g.Key.Party, LastDay(scope, g.Max(r => r.ExpiresAt)), g.Max(r => r.ExpiresAt) <= scope.Now,
            [.. g.GroupBy(r => r.SkuId).Select(s => new HeldItem(items[s.Key], s.Sum(r => r.Remaining)))]))];
    }

    internal static async Task<IReadOnlyList<RelatedDocument>> RelatedAsync(TenantDb db, Guid parentId, CancellationToken cancel) =>
        await db.Documents.AsNoTracking().Where(d => d.ParentId == parentId && d.State != DocumentState.Void).OrderBy(d => d.CreatedAt)
            .Select(d => new RelatedDocument(new(d.Id, d.Kind, d.Number), d.State, db.Postings.Any(p => db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == d.Id)), d.CreatedAt, d.CreatedBy.DisplayName, d.Reason, d.SiteId, true)).ToListAsync(cancel);

    /// <summary>A manager may release too, because someone must be able to settle a promise that the shelf cannot keep.</summary>
    private static bool MayRelease(TenantScope scope, Guid siteId) => scope.Can(Permissions.Reserve, siteId) || scope.Can(Permissions.ApproveAdjustment, siteId);

    private static DateOnly LastDay(TenantScope scope, DateTimeOffset end) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(end.AddTicks(-1), Ledger.Zone(scope)).DateTime);

    private static async Task<Outcome<Document>> GiveBackAsync(TenantScope scope, Document hold, IReadOnlyList<(Hold Hold, decimal Amount)> amounts, string reason, Guid commandKey, CancellationToken cancel)
    {
        var document = await Ledger.NewDocumentAsync(scope, DocumentKind.Unhold, hold.SiteId, Ledger.Today(scope), cancel, amounts[0].Hold.LocationId);
        (document.ParentId, document.Party, document.Reason) = (hold.Id, hold.Party, reason);
        var skus = amounts.Select(a => a.Hold.SkuId).ToList();
        var units = await scope.Db.Packs.AsNoTracking().Where(p => p.IsBase && skus.Contains(p.SkuId)).ToDictionaryAsync(p => p.SkuId, p => p.Id, cancel);
        var changes = amounts.Select((a, i) => new StockChange(Ledger.NewLine(scope, document, i + 1, a.Hold.SkuId, units[a.Hold.SkuId], 1, a.Hold.LocationId, a.Amount, a.Hold.Id), 0, -a.Amount, a.Hold.Id)).ToList();
        scope.Db.DocumentLines.AddRange(changes.Select(c => c.Line));
        var posting = await Ledger.PostAsync(scope, document, commandKey, changes, null, cancel);
        return posting.Ok ? document : posting.Error!;
    }

    private static async Task<List<Hold>> LockOpenAsync(TenantScope scope, Guid documentId, CancellationToken cancel)
    {
        var positions = await scope.Db.Holds.AsNoTracking().Where(h => h.DocumentId == documentId && h.Remaining > 0).Select(h => new { h.SkuId, h.LocationId }).ToListAsync(cancel);
        await Ledger.LockAsync(scope, positions.Select(p => (p.SkuId, p.LocationId)), cancel);
        return await scope.Db.Holds.Where(h => h.DocumentId == documentId && h.Remaining > 0).OrderBy(h => h.Id).ToListAsync(cancel);
    }

    private static async Task<Document?> LockAsync(TenantScope scope, Guid documentId, CancellationToken cancel)
    {
        var document = await scope.Db.Documents.FromSql($"SELECT * FROM adastok.documents WHERE tenant_id = {scope.TenantId} AND id = {documentId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(cancel);
        return document is { Kind: DocumentKind.Hold, State: DocumentState.Posted } && (scope.Member.Automatic || scope.Can(Permissions.ReadStock, document.SiteId)) ? document : null;
    }

    private static Task<bool> IsCodeAsync(TenantDb db, string text, CancellationToken cancel) => StockWork.IsCodeAsync(db, text, cancel);
}
