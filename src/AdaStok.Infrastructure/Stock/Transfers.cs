using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

public sealed record TransferRow(Guid Id, string Number, SiteView From, SiteView To, DateOnly Due, bool Late, IReadOnlyList<HeldItem> OnTheWay);
public sealed record MoveList(IReadOnlyList<TransferRow> Arriving, IReadOnlyList<TransferRow> Sent, IReadOnlyList<SiteView> Destinations, WorkList Work);

/// <summary>Every piece that was sent is in exactly one of the other columns, so they always add up to Sent.</summary>
public sealed record TransferLine(ItemRow Item, decimal Sent, decimal Arrived, decimal Damaged, decimal CameBack, decimal Lost, decimal OnTheWay);
public sealed record TransferView(Guid Id, string Number, SiteView From, SiteView To, DateOnly Due, bool Late, string SentBy, DateTimeOffset SentAt, string? Note, IReadOnlyList<TransferLine> Lines,
    IReadOnlyList<RelatedDocument> Events, IReadOnlyList<PlaceView> Shelves, bool MayReceive, bool MayTakeBack, bool MayWriteOff, bool OwnWork, bool MayCancel);

/// <summary>
/// Goods on their way between sites. The sender's confirmation takes them off the shelf, and only the receiver's own
/// count puts them on another one. What did not arrive stays visible until it does, comes back or is written off.
/// </summary>
public sealed class Transfers(TenantGate gate, StockWork work)
{
    private static readonly Needs ToSee = new(Permissions.ReadStock, Module: Modules.Transfers);

    /// <summary>One page for moves inside a site and transfers between sites. Transfers are left out when the business does not use them.</summary>
    public async Task<Visit<MoveList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default)
    {
        var drafts = await work.ListAsync(caller, tenantId, DocumentKind.Move, cancel, DocumentKind.Transfer, DocumentKind.Arrival);
        if (!drafts.Result.Ok) return new(drafts.Shell, drafts.Result.Error!);
        return await gate.RunAsync<MoveList>(caller, tenantId, new(Permissions.Move), async scope =>
        {
            if (!scope.Settings.Modules.Contains(Modules.Transfers)) return new MoveList([], [], [], drafts.Result.Value);
            var mine = drafts.Result.Value.Sites.Select(s => s.Id).ToHashSet();
            var open = await OpenAsync(scope, null, cancel);
            // The sender sees the name of the other site, nothing about its stock.
            var everywhere = await scope.Db.Sites.AsNoTracking().Where(s => s.Active).OrderBy(s => s.Code).Select(s => new SiteView(s.Id, s.Code, s.Name, s.Active)).ToListAsync(cancel);
            return new MoveList([.. open.Where(t => mine.Contains(t.To.Id))], [.. open.Where(t => mine.Contains(t.From.Id))], everywhere, drafts.Result.Value);
        }, cancel);
    }

    public Task<Visit<TransferView>> GetAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<TransferView>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            var transfer = await db.Documents.AsNoTracking().Include(d => d.Site).Include(d => d.ToSite).Include(d => d.CreatedBy).SingleOrDefaultAsync(d => d.Id == documentId && d.Kind == DocumentKind.Transfer && d.State == DocumentState.Posted, cancel);
            if (transfer is null || !MaySee(scope, transfer)) return Error.NotFound;
            var (from, to) = (transfer.SiteId, transfer.ToSiteId!.Value);
            var gone = await Sources.Standing(db).Where(l => l.DocumentId == documentId || l.Document.ParentId == documentId)
                .Select(l => new { l.SkuId, Quantity = l.Quantity ?? 0, l.Document.Kind, l.Document.SiteId, l.Condition, l.DocumentId }).ToListAsync(cancel);
            var left = (await Sources.OnTheWayAsync(db, transfer.ToPlaceId!.Value, cancel)).ToDictionary(s => s.SkuId, s => s.Left);
            // A cancelled transfer has no standing lines of its own, but the page still says what it was about.
            var asked = await db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).Select(l => l.SkuId).ToListAsync(cancel);
            var skus = asked.Distinct().ToList();
            var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            decimal Sum(Guid sku, Func<DocumentKind, Guid, Condition, bool> which) => gone.Where(g => g.SkuId == sku && which(g.Kind, g.SiteId, g.Condition)).Sum(g => g.Quantity);
            var lines = skus.Select(s => new TransferLine(items[s], Sum(s, (k, _, _) => k == DocumentKind.Transfer), Sum(s, (k, at, c) => k == DocumentKind.Arrival && at == to && c == Condition.Good),
                Sum(s, (k, at, c) => k == DocumentKind.Arrival && at == to && c == Condition.Damaged), Sum(s, (k, at, _) => k == DocumentKind.Arrival && at == from), Sum(s, (k, _, _) => k == DocumentKind.WriteOff), left.GetValueOrDefault(s))).ToList();
            var open = left.Count > 0;
            var posted = await db.Postings.AsNoTracking().Where(p => p.DocumentId == documentId).Select(p => new { p.PostedAt, p.Actor.DisplayName }).SingleAsync(cancel);
            var hands = await HandsAsync(db, documentId, cancel);
            var own = hands.Contains(scope.Member.Id);
            var events = (await Reservations.RelatedAsync(db, documentId, cancel)).Select(e => e with { MayOpen = scope.Can(Permissions.ReadStock, e.SiteId) }).ToList();
            return new TransferView(transfer.Id, transfer.Number, View(transfer.Site), View(transfer.ToSite!), transfer.DueOn!.Value, open && transfer.DueOn < Ledger.Today(scope), posted.DisplayName, posted.PostedAt, transfer.Note, lines, events,
                [.. (await Places.OfAsync(db, [from, to], cancel)).Where(p => p.Kind == LocationKind.Sellable && scope.Can(Permissions.Move, p.SiteId))],
                open && scope.Can(Permissions.Move, to), open && scope.Can(Permissions.Move, from), open && scope.Can(Permissions.ApproveAdjustment, from) && !(own && scope.Settings.SeparateReviewer), own,
                lines.Any(l => l.Sent > 0) && !gone.Any(g => g.Kind != DocumentKind.Transfer) && scope.Can(Permissions.ApproveAdjustment, from));
        }, cancel);

    /// <summary>
    /// Opens a draft with everything that is still on the way and no amounts, because the person at the door has to
    /// count. The sending site uses the same draft when goods come back.
    /// </summary>
    public Task<Visit<Guid>> ReceiveAsync(Caller caller, Guid tenantId, Guid documentId, Guid siteId, Guid? placeId, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee with { Permission = Permissions.Move }, async scope =>
        {
            var transfer = await LockAsync(scope, documentId, cancel);
            if (transfer is null || siteId != transfer.SiteId && siteId != transfer.ToSiteId) return Error.NotFound;
            if (!scope.Can(Permissions.Move, siteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Move);
            if (await scope.Db.Documents.Where(d => d.ParentId == documentId && d.Kind == DocumentKind.Arrival && d.SiteId == siteId && d.State == DocumentState.Draft).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(cancel) is { } unfinished) return unfinished;
            var left = await Sources.OnTheWayAsync(scope.Db, transfer.ToPlaceId!.Value, cancel);
            if (left.Count == 0) return Error.Conflict("transfer_done");
            if (await Places.ShelfAsync(scope.Db, siteId, placeId, cancel) is not { } shelf) return Error.Invalid("move_to", "Place");
            var draft = await Ledger.NewDocumentAsync(scope, DocumentKind.Arrival, siteId, Ledger.Today(scope), cancel, transfer.ToPlaceId, shelf);
            draft.ParentId = documentId;
            var number = 0;
            foreach (var sent in (await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel)).Where(l => left.Any(s => s.SkuId == l.SkuId)))
            {
                var line = Ledger.NewLine(scope, draft, ++number, sent.SkuId, sent.PackId, sent.Factor, transfer.ToPlaceId.Value, null);
                line.ToLocationId = shelf;
                scope.Db.DocumentLines.Add(line);
            }
            return draft.Id;
        }, cancel);

    /// <summary>
    /// Ends the search for goods that never arrived. It needs someone who may approve corrections, and where a second
    /// person is required, nobody who sent or received any of them.
    /// </summary>
    public Task<Visit<Guid>> WriteOffAsync(Caller caller, Guid tenantId, Guid documentId, string? reason, Guid commandKey, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee, async scope =>
        {
            var transfer = await LockAsync(scope, documentId, cancel);
            if (transfer is null) return Error.NotFound;
            if (!scope.Can(Permissions.ApproveAdjustment, transfer.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ApproveAdjustment);
            var why = Variants.Clean(reason);
            var fingerprint = Ledger.Fingerprint("transfer-loss", documentId, why);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "LossReason");
            var own = (await HandsAsync(scope.Db, documentId, cancel)).Contains(scope.Member.Id);
            if (own && scope.Settings.SeparateReviewer) return Error.Conflict("other_person_decides");
            var left = await Sources.OnTheWayAsync(scope.Db, transfer.ToPlaceId!.Value, cancel);
            if (left.Count == 0) return Error.Conflict("transfer_done");
            var document = await Ledger.NewDocumentAsync(scope, DocumentKind.WriteOff, transfer.SiteId, Ledger.Today(scope), cancel, transfer.ToPlaceId);
            (document.ParentId, document.Reason) = (documentId, why);
            var skus = left.Select(l => l.SkuId).ToList();
            var units = await scope.Db.Packs.AsNoTracking().Where(p => p.IsBase && skus.Contains(p.SkuId)).ToDictionaryAsync(p => p.SkuId, p => p.Id, cancel);
            var lines = left.Select((l, i) => Ledger.NewLine(scope, document, i + 1, l.SkuId, units[l.SkuId], 1, l.LocationId, l.Left)).ToList();
            scope.Db.DocumentLines.AddRange(lines);
            var posting = await Ledger.PostAsync(scope, document, commandKey, [.. lines.SelectMany(l => WorkRules.Changes(DocumentKind.WriteOff, l))], null, cancel);
            if (!posting.Ok) return posting.Error!;
            Ledger.Remember(scope, commandKey, fingerprint, document.Id);
            scope.Audit("transfer.lost", transfer.Number, ("by", document.Number), ("note", why), ("review", own ? "direct" : "independent"));
            return document.Id;
        }, cancel);

    /// <summary>Transfers with goods still on the way, the earliest expected first.</summary>
    internal static async Task<IReadOnlyList<TransferRow>> OpenAsync(TenantScope scope, Guid? skuId, CancellationToken cancel)
    {
        var db = scope.Db;
        var rows = await db.Balances.AsNoTracking().Where(b => b.Location.Kind == LocationKind.Transit && b.OnHand > 0 && (skuId == null || b.SkuId == skuId))
            .Join(db.Documents.Where(d => d.Kind == DocumentKind.Transfer), b => b.LocationId, d => d.ToPlaceId, (b, d) => new { d.Id, d.Number, d.DueOn, From = new SiteView(d.Site.Id, d.Site.Code, d.Site.Name, d.Site.Active), To = new SiteView(d.ToSite!.Id, d.ToSite.Code, d.ToSite.Name, d.ToSite.Active), b.SkuId, b.OnHand })
            .OrderBy(r => r.DueOn).ThenBy(r => r.Number).Take(500).ToListAsync(cancel);
        var skus = rows.Select(r => r.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var today = Ledger.Today(scope);
        return [.. rows.GroupBy(r => (r.Id, r.Number, r.From, r.To, Due: r.DueOn!.Value)).Select(g => new TransferRow(g.Key.Id, g.Key.Number, g.Key.From, g.Key.To, g.Key.Due, g.Key.Due < today, [.. g.Select(r => new HeldItem(items[r.SkuId], r.OnHand))]))];
    }

    /// <summary>Everyone who sent or received part of this transfer.</summary>
    private static Task<HashSet<Guid>> HandsAsync(TenantDb db, Guid documentId, CancellationToken cancel) =>
        db.Postings.Where(p => p.DocumentId == documentId || p.Document.ParentId == documentId && p.Document.Kind == DocumentKind.Arrival).Select(p => p.ActorId).ToHashSetAsync(cancel);

    internal static bool MaySee(TenantScope scope, Document transfer) => scope.Can(Permissions.ReadStock, transfer.SiteId) || transfer.ToSiteId is { } to && scope.Can(Permissions.ReadStock, to);
    private static SiteView View(Site site) => new(site.Id, site.Code, site.Name, site.Active);

    private static async Task<Document?> LockAsync(TenantScope scope, Guid documentId, CancellationToken cancel)
    {
        var document = await scope.Db.Documents.FromSql($"SELECT * FROM adastok.documents WHERE tenant_id = {scope.TenantId} AND id = {documentId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(cancel);
        return document is { Kind: DocumentKind.Transfer, State: DocumentState.Posted } && MaySee(scope, document) ? document : null;
    }
}
