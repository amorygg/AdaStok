using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

public enum CountWhat { InStock, Category, Pick }
public sealed record StartCount(Guid SiteId, Guid? CounterId, CountWhat What, string? Category, bool Strict, Guid? PlaceId = null);

public sealed record CountRow(Guid Id, string Number, CountState State, string SiteCode, PlaceView Place, string Counter, bool Mine, int Items, DateTimeOffset CreatedAt);
public sealed record CounterChoice(Guid MemberId, string Name, bool Me, IReadOnlyList<Guid> SiteIds);
public sealed record CountList(IReadOnlyList<CountRow> Open, IReadOnlyList<CountRow> Closed, IReadOnlyList<SiteView> Sites, IReadOnlyList<PlaceView> Places, IReadOnlyList<CounterChoice> Counters, IReadOnlyList<string> Categories);

/// <summary>What the counter works with. It has no field for the expected quantity, so no screen or answer can show it.</summary>
public sealed record SheetLine(Guid Id, ItemRow Item, IReadOnlyList<PackView> Packs, IReadOnlyDictionary<string, string> Entries, decimal? Counted, int Attempt, bool AddedByCounter);
public sealed record CountSheet(Guid Id, string Number, CountState State, SiteView Site, PlaceView? Place, string Counter, bool Mine, bool MayTakeOver, bool MayReview, bool MayDiscard, bool Strict, int Version, IReadOnlyList<SheetLine> Lines);

public sealed record AttemptView(int Attempt, decimal Expected, decimal Counted, string CountedBy, DateTimeOffset CountedAt, AttemptOutcome Outcome);
/// <summary>
/// Promised is what customers were promised from this place right now. Changed means stock or reservations moved after
/// the count, so its result no longer fits. AtRisk lists the reservations behind a shortage.
/// </summary>
public sealed record ReviewLine(Guid Id, ItemRow Item, decimal Expected, decimal Counted, decimal Difference, string CountedBy, DateTimeOffset CountedAt, bool AddedByCounter, IReadOnlyList<AttemptView> Earlier, decimal Promised, bool Changed, IReadOnlyList<ReservationRow> AtRisk)
{
    public decimal Short => Math.Max(0, Promised - Counted);
}

public sealed record CountReview(Guid Id, string Number, CountState State, SiteView Site, PlaceView? Place, string Counter, int Version, IReadOnlyList<ReviewLine> Lines, bool MayApprove, bool CountedByMe, string? Reviewer, DateTimeOffset? ClosedAt, string? Reason, DocumentLink? Correction, bool Independent);

/// <summary>
/// Recount is above zero when stock moved and those items went back to the counter. Then nothing was posted.
/// Missing is above zero when items had no number yet. Then the typed numbers were saved but the count was not handed in.
/// </summary>
public sealed record CountResult(CountState State, int Recount, Guid? DocumentId, int Missing = 0);

/// <summary>
/// Physical counts. The counter never sees what AdaStok expects, a count that stock overtook is repeated instead of
/// posted, and the difference is approved by someone who did not count, or openly by the owner alone.
/// </summary>
public sealed class Counts(TenantGate gate)
{
    private const int MostItems = 200;
    private static readonly Needs ToSee = new(Permissions.ReadStock, Module: Modules.Counts);

    public Task<Visit<CountList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<CountList>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            var sites = (await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel)).Where(s => MayWork(scope, s.Id)).ToList();
            if (sites.Count == 0) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.SubmitCount);
            var ids = sites.Select(s => s.Id).ToList();
            var rows = await db.StockCounts.AsNoTracking().Where(c => ids.Contains(c.SiteId)).OrderByDescending(c => c.CreatedAt).Take(60)
                .Select(c => new CountRow(c.Id, c.Number, c.State, c.Site.Code, db.Locations.Where(l => l.Id == c.LocationId).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).First(), c.Counter.DisplayName, c.CounterId == scope.Member.Id, db.CountLines.Count(l => l.CountId == c.Id), c.CreatedAt)).ToListAsync(cancel);
            var grants = (await TenantGate.ActiveGrantsAsync(db, scope.Now, null, cancel)).Where(g => g.Permissions.Contains(Permissions.SubmitCount)).ToList();
            var counters = grants.GroupBy(g => (g.MemberId, g.MemberName)).Select(m => new CounterChoice(m.Key.MemberId, m.Key.MemberName, m.Key.MemberId == scope.Member.Id,
                m.Any(g => g.SiteId is null) ? ids : [.. m.Select(g => g.SiteId!.Value).Intersect(ids)])).Where(c => c.SiteIds.Count > 0).OrderByDescending(c => c.Me).ThenBy(c => c.Name).ToList();
            var categories = await db.Products.Where(p => p.Category != null).Select(p => p.Category!).Distinct().OrderBy(c => c).Take(200).ToListAsync(cancel);
            static bool Open(CountRow r) => r.State is CountState.Counting or CountState.Review;
            return new CountList([.. rows.Where(Open)], [.. rows.Where(r => !Open(r) && r.State != CountState.Discarded).Take(15)], sites, [.. (await Places.OfAsync(db, ids, cancel)).Where(p => p.Kind == LocationKind.Sellable)], counters, categories);
        }, cancel);

    public Task<Visit<Guid>> StartAsync(Caller caller, Guid tenantId, StartCount form, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            if (await StockViews.ChooseSiteAsync(scope, form.SiteId, Permissions.ReadStock, cancel) is null) return Error.Invalid("site_required", "Site");
            if (!MayWork(scope, form.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.SubmitCount);
            var counter = form.CounterId ?? scope.Member.Id;
            var rights = await TenantGate.ActiveGrantsAsync(db, scope.Now, counter, cancel);
            if (!rights.Any(g => g.Permissions.Contains(Permissions.SubmitCount) && (g.SiteId is null || g.SiteId == form.SiteId))) return Error.Invalid("counter_required", "Counter");

            if (await Places.ShelfAsync(db, form.SiteId, form.PlaceId, cancel) is not { } location) return Error.Invalid("site_required", "Site");
            var chosen = form.What switch
            {
                CountWhat.InStock => await db.Balances.Where(b => b.LocationId == location && b.OnHand > 0).Select(b => b.SkuId).OrderBy(s => s).Take(MostItems + 1).ToListAsync(cancel),
                CountWhat.Category => await db.Skus.Where(s => s.Product.Category == form.Category && (s.Active || db.Balances.Any(b => b.SkuId == s.Id && b.LocationId == location && b.OnHand > 0))).Select(s => s.Id).OrderBy(s => s).Take(MostItems + 1).ToListAsync(cancel),
                _ => [],
            };
            if (chosen.Count > MostItems) return Error.Conflict("count_large", "What");
            if (chosen.Count == 0 && form.What != CountWhat.Pick) return Error.Conflict("count_nothing", "What");
            var number = await Ledger.NextCountNumberAsync(scope, cancel);
            var count = new StockCount { TenantId = tenantId, Id = Guid.CreateVersion7(), Number = number, SiteId = form.SiteId, LocationId = location, CreatedById = scope.Member.Id, CounterId = counter, Strict = form.Strict, CreatedAt = scope.Now };
            db.StockCounts.Add(count);
            await AddLinesAsync(scope, count, location, chosen, false, cancel);
            scope.Audit("count.started", number, ("rows", $"{chosen.Count}"), ("counter", rights[0].MemberName));
            return count.Id;
        }, cancel);

    public Task<Visit<CountSheet>> SheetAsync(Caller caller, Guid tenantId, Guid countId, CancellationToken cancel = default) =>
        gate.RunAsync<CountSheet>(caller, tenantId, ToSee, async scope =>
        {
            var count = await scope.Db.StockCounts.AsNoTracking().Include(c => c.Site).Include(c => c.Counter).SingleOrDefaultAsync(c => c.Id == countId, cancel);
            if (count is null || !scope.Can(Permissions.ReadStock, count.SiteId) || !MayWork(scope, count.SiteId)) return Error.NotFound;
            var mine = count.CounterId == scope.Member.Id;
            var lines = await scope.Db.CountLines.AsNoTracking().Where(l => l.CountId == countId).ToListAsync(cancel);
            var ids = lines.Select(l => l.SkuId).ToList();
            var items = (await Items.RowsAsync(scope.Db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            var packs = await Items.PacksAsync(scope.Db, ids, cancel);
            return new CountSheet(count.Id, count.Number, count.State, new(count.SiteId, count.Site.Code, count.Site.Name, count.Site.Active), await PlaceAsync(scope.Db, count, cancel), count.Counter.DisplayName, mine,
                !mine && scope.Can(Permissions.SubmitCount, count.SiteId), scope.Can(Permissions.ApproveAdjustment, count.SiteId),
                count.CreatedById == scope.Member.Id || scope.Can(Permissions.ApproveAdjustment, count.SiteId), count.Strict, count.Version,
                // Only the counter gets the typed amounts. Someone looking on sees which items are done.
                [.. lines.OrderBy(l => l.AddedByCounter).ThenBy(l => items[l.SkuId].Code, StringComparer.Ordinal).Select(l => new SheetLine(l.Id, items[l.SkuId], [.. packs[l.SkuId].Where(p => p.RetiredAt is null || l.Entries.ContainsKey(p.Id.ToString()))],
                    mine ? l.Entries : new Dictionary<string, string>(), mine ? l.Counted : null, l.Attempt, l.AddedByCounter))]);
        }, cancel);

    /// <summary>Finds a scanned item on the sheet, or adds it when the shelf holds something the records did not expect.</summary>
    public Task<Visit<ScanResult>> ScanAsync(Caller caller, Guid tenantId, Guid countId, string? text, CancellationToken cancel = default) =>
        ChangeAsync<ScanResult>(caller, tenantId, countId, CountState.Counting, async (scope, count) =>
        {
            text = text?.Trim() ?? "";
            if (text.Length == 0) return new ScanResult(ScanOutcome.Unknown, null, "", [], []);
            var exact = await Items.ResolveAsync(scope.Db, text, cancel);
            if (exact.Select(m => m.Item.Id).Distinct().ToList() is [var only]) return await PutAsync(scope, count, only, text, cancel);
            if (exact.Count > 1) return new ScanResult(ScanOutcome.Choose, null, text, [.. exact.DistinctBy(m => m.Item.Id)], []);
            var rows = await Items.RowsAsync(Items.Search(scope.Db, text).OrderBy(s => s.CodeKey).Take(8), cancel);
            var packs = await Items.PacksAsync(scope.Db, [.. rows.Select(r => r.Id)], cancel);
            return new ScanResult(ScanOutcome.Unknown, null, text, [], [.. rows.Select(r => new Match(r, packs[r.Id].Single(p => p.IsBase)))]);
        }, cancel);

    public Task<Visit<ScanResult>> AddItemAsync(Caller caller, Guid tenantId, Guid countId, Guid skuId, CancellationToken cancel = default) =>
        ChangeAsync<ScanResult>(caller, tenantId, countId, CountState.Counting, (scope, count) => PutAsync(scope, count, skuId, "", cancel), cancel);

    /// <summary>Saves what was typed. Boxes and loose units of one item are added up. All fields empty means not counted yet.</summary>
    public Task<Visit<bool>> SaveAsync(Caller caller, Guid tenantId, Guid countId, IReadOnlyDictionary<(Guid Line, Guid Pack), string> typed, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, countId, CountState.Counting, async (scope, count) => await SaveAsync(scope, count, typed, cancel) is { } problem ? problem : true, cancel);

    /// <summary>
    /// Saves and hands in the count. Items whose stock moved since counting began go back for a new count, and the
    /// others keep their result. When everything matches the records, the count closes without a correction.
    /// </summary>
    public Task<Visit<CountResult>> SubmitAsync(Caller caller, Guid tenantId, Guid countId, IReadOnlyDictionary<(Guid Line, Guid Pack), string> typed, CancellationToken cancel = default) =>
        ChangeAsync<CountResult>(caller, tenantId, countId, CountState.Counting, async (scope, count) =>
        {
            if (await SaveAsync(scope, count, typed, cancel) is { } problem) return problem;
            var lines = await scope.Db.CountLines.Where(l => l.CountId == countId).ToListAsync(cancel);
            if (lines.Count == 0) return Error.Conflict("count_empty");
            if (lines.Count(l => l.Counted is null) is > 0 and var open) return new CountResult(CountState.Counting, 0, null, open);
            if (await RecountMovedAsync(scope, lines, cancel) is > 0 and var moved) return new CountResult(CountState.Counting, moved, null);
            count.SubmittedAt = scope.Now;
            await StopSalesAsync(scope, count, lines, cancel);
            if (lines.Any(l => l.Counted != l.Expected))
            {
                count.State = CountState.Review;
                scope.Audit("count.submitted", count.Number, ("rows", $"{lines.Count}"));
                return new CountResult(CountState.Review, 0, null);
            }
            Close(scope, count, lines, CountState.Agreed);
            await EndFreezesAsync(scope, count, CountState.Agreed, cancel);
            scope.Audit("count.agreed", count.Number, ("rows", $"{lines.Count}"));
            return new CountResult(CountState.Agreed, 0, null);
        }, cancel);

    public Task<Visit<CountReview>> ReviewAsync(Caller caller, Guid tenantId, Guid countId, CancellationToken cancel = default) =>
        gate.RunAsync<CountReview>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            var count = await db.StockCounts.AsNoTracking().Include(c => c.Site).Include(c => c.Counter).Include(c => c.Reviewer).SingleOrDefaultAsync(c => c.Id == countId, cancel);
            if (count is null || !scope.Can(Permissions.ReadStock, count.SiteId)) return Error.NotFound;
            var approver = scope.Can(Permissions.ApproveAdjustment, count.SiteId);
            // Before the decision only a reviewer sees the difference. Afterwards it is part of the stock history.
            if (count.State is CountState.Counting or CountState.Discarded || count.State == CountState.Review && !approver) return Error.NotFound;
            var lines = await db.CountLines.AsNoTracking().Include(l => l.CountedBy).Where(l => l.CountId == countId).ToListAsync(cancel);
            var lineIds = lines.Select(l => l.Id).ToList();
            var attempts = (await db.CountAttempts.AsNoTracking().Include(a => a.CountedBy).Where(a => lineIds.Contains(a.LineId) && a.Outcome != AttemptOutcome.Accepted).OrderBy(a => a.Attempt).ToListAsync(cancel)).ToLookup(a => a.LineId);
            var ids = lines.Select(l => l.SkuId).ToList();
            var items = (await Items.RowsAsync(db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            var people = await PeopleAsync(scope, lines, cancel);
            var open = count.State == CountState.Review;
            var now = open ? await db.Balances.AsNoTracking().Where(b => b.LocationId == count.LocationId && ids.Contains(b.SkuId)).ToDictionaryAsync(b => b.SkuId, cancel) : [];
            var atRisk = new Dictionary<Guid, IReadOnlyList<ReservationRow>>();
            foreach (var l in lines.Where(l => now.GetValueOrDefault(l.SkuId)?.Reserved > l.Counted))
                atRisk[l.SkuId] = await Reservations.OpenAsync(scope, db.Holds.Where(h => h.SkuId == l.SkuId && h.LocationId == l.LocationId), cancel);
            var correction = await db.Documents.Where(d => d.CountId == countId).Select(d => new DocumentLink(d.Id, d.Kind, d.Number)).SingleOrDefaultAsync(cancel);
            return new CountReview(count.Id, count.Number, count.State, new(count.SiteId, count.Site.Code, count.Site.Name, count.Site.Active), await PlaceAsync(scope.Db, count, cancel), count.Counter.DisplayName, count.Version,
                [.. lines.Select(l => new ReviewLine(l.Id, items[l.SkuId], l.Expected, l.Counted!.Value, l.Counted.Value - l.Expected, l.CountedBy!.DisplayName, l.CountedAt!.Value, l.AddedByCounter,
                    [.. attempts[l.Id].Select(a => new AttemptView(a.Attempt, a.Expected, a.Counted, a.CountedBy.DisplayName, a.CountedAt, a.Outcome))], now.GetValueOrDefault(l.SkuId)?.Reserved ?? 0, open && now.GetValueOrDefault(l.SkuId)?.Version is var version && version != l.SnapshotVersion, atRisk.GetValueOrDefault(l.SkuId) ?? []))
                    .OrderBy(l => l.Difference == 0).ThenBy(l => l.Item.Code, StringComparer.Ordinal)],
                count.State == CountState.Review && approver && MayDecide(scope, people), people.Contains(scope.Member.Id), count.Reviewer?.DisplayName, count.ClosedAt, count.Reason, correction,
                count.ReviewerId is { } reviewer && !people.Contains(reviewer));
        }, cancel);

    /// <summary>
    /// Posts the differences as one correction. It checks again that nobody approves their own count and that no stock
    /// moved since. If some did, those items go back to the counter and nothing is posted.
    /// </summary>
    public Task<Visit<CountResult>> ApproveAsync(Caller caller, Guid tenantId, Guid countId, int version, string? reason, Guid commandKey, CancellationToken cancel = default) =>
        gate.RunAsync<CountResult>(caller, tenantId, ToSee, async scope =>
        {
            var count = await LockCountAsync(scope, countId, cancel);
            if (count is null || !scope.Can(Permissions.ReadStock, count.SiteId)) return Error.NotFound;
            if (!scope.Can(Permissions.ApproveAdjustment, count.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ApproveAdjustment);
            var why = Variants.Clean(reason);
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "Reason");
            var fingerprint = Ledger.Fingerprint("count", countId, version, why);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return new CountResult(CountState.Posted, 0, first);
            if (count.State != CountState.Review) return Error.Conflict("count_closed");
            if (count.Version != version) return Error.Conflict("count_changed");
            var lines = await scope.Db.CountLines.Where(l => l.CountId == countId).ToListAsync(cancel);
            if (!MayDecide(scope, await PeopleAsync(scope, lines, cancel))) return Error.Conflict("other_person_needed");
            count.Version++;
            if (await RecountMovedAsync(scope, lines, cancel) is > 0 and var moved)
            {
                (count.State, count.SubmittedAt) = (CountState.Counting, null);
                scope.Audit("count.moved", count.Number, ("rows", $"{moved}"));
                return new CountResult(CountState.Counting, moved, null);
            }

            var promised = (await Ledger.LockAsync(scope, lines.Select(l => (l.SkuId, l.LocationId)), cancel)).ToDictionary(s => s.SkuId, s => s.Reserved);
            if (lines.Where(l => l.Counted < promised[l.SkuId]).Select(l => l.SkuId).ToList() is { Count: > 0 } @short) return Error.Conflict("promised_more", names: await Ledger.CodesAsync(scope, @short, cancel));

            var document = await Ledger.NewDocumentAsync(scope, DocumentKind.Adjustment, count.SiteId, Ledger.Today(scope), cancel, count.LocationId);
            (document.CountId, document.Reason) = (countId, why);
            var ids = lines.Select(l => l.SkuId).ToList();
            var units = await scope.Db.Packs.AsNoTracking().Where(p => p.IsBase && ids.Contains(p.SkuId)).ToDictionaryAsync(p => p.SkuId, p => p.Id, cancel);
            var changes = lines.Where(l => l.Counted != l.Expected).Select((l, i) => new StockChange(
                Ledger.NewLine(scope, document, i + 1, l.SkuId, units[l.SkuId], 1, l.LocationId, Math.Abs(l.Counted!.Value - l.Expected)), l.Counted.Value - l.Expected)).ToList();
            scope.Db.DocumentLines.AddRange(changes.Select(c => c.Line));
            var posting = await Ledger.PostAsync(scope, document, commandKey, changes, null, cancel, settlesFreeze: true);
            if (!posting.Ok) return posting.Error!;
            await EndFreezesAsync(scope, count, CountState.Posted, cancel);
            (count.ReviewerId, count.Reason) = (scope.Member.Id, why);
            Close(scope, count, lines, CountState.Posted);
            Ledger.Remember(scope, commandKey, fingerprint, document.Id);
            scope.Audit("count.approved", count.Number, ("by", document.Number), ("note", why), ("review", (await PeopleAsync(scope, lines, cancel)).Contains(scope.Member.Id) ? "direct" : "independent"));
            return new CountResult(CountState.Posted, 0, document.Id);
        }, cancel);

    /// <summary>
    /// Sends only the items back whose stock or reservations changed after they were counted. This is the step after a
    /// promise was settled: the shelf is looked at once more before anything is corrected.
    /// </summary>
    public Task<Visit<int>> CountChangedAgainAsync(Caller caller, Guid tenantId, Guid countId, CancellationToken cancel = default) =>
        ChangeAsync<int>(caller, tenantId, countId, CountState.Review, async (scope, count) =>
        {
            if (!scope.Can(Permissions.ApproveAdjustment, count.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ApproveAdjustment);
            var moved = await RecountMovedAsync(scope, await scope.Db.CountLines.Where(l => l.CountId == countId).ToListAsync(cancel), cancel);
            if (moved == 0) return 0;
            (count.State, count.SubmittedAt) = (CountState.Counting, null);
            scope.Audit("count.moved", count.Number, ("rows", $"{moved}"));
            return moved;
        }, cancel, anyone: true);

    /// <summary>Asks for the differing items to be counted once more. The first result stays on record.</summary>
    public Task<Visit<bool>> SendBackAsync(Caller caller, Guid tenantId, Guid countId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, countId, CountState.Review, async (scope, count) =>
        {
            if (!scope.Can(Permissions.ApproveAdjustment, count.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ApproveAdjustment);
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("note_required", "BackReason");
            var lines = await scope.Db.CountLines.Where(l => l.CountId == countId && l.Counted != l.Expected).ToListAsync(cancel);
            await RestartAsync(scope, lines, AttemptOutcome.SentBack, cancel);
            (count.State, count.SubmittedAt) = (CountState.Counting, null);
            scope.Audit("count.sent_back", count.Number, ("rows", $"{lines.Count}"), ("note", why));
            return true;
        }, cancel, anyone: true);

    public Task<Visit<bool>> TakeOverAsync(Caller caller, Guid tenantId, Guid countId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, countId, CountState.Counting, (scope, count) =>
        {
            if (!scope.Can(Permissions.SubmitCount, count.SiteId)) return Task.FromResult<Outcome<bool>>(new Error(ErrorKind.Forbidden, "permission_needed", Permissions.SubmitCount));
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Task.FromResult<Outcome<bool>>(Error.Invalid("note_required", "TakeOverReason"));
            scope.Audit("count.taken_over", count.Number, ("from", count.Counter.DisplayName), ("note", why), ("version", $"{count.Version}"));
            count.CounterId = scope.Member.Id;
            return Task.FromResult<Outcome<bool>>(true);
        }, cancel, anyone: true);

    public Task<Visit<bool>> DiscardAsync(Caller caller, Guid tenantId, Guid countId, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, countId, null, async (scope, count) =>
        {
            var approver = scope.Can(Permissions.ApproveAdjustment, count.SiteId);
            if (count.CreatedById != scope.Member.Id && !approver) return Error.Conflict("count_not_yours");
            // Throwing away an observed shortage starts sales again, so it is not for the person who found it.
            if (!approver && await scope.Db.Freezes.AnyAsync(f => f.CountId == countId && f.EndedAt == null, cancel)) return Error.Conflict("count_stops_sales");
            await EndFreezesAsync(scope, count, CountState.Discarded, cancel);
            (count.State, count.ClosedAt) = (CountState.Discarded, scope.Now);
            scope.Audit("count.discarded", count.Number);
            return true;
        }, cancel, anyone: true);

    /// <summary>
    /// A correction the owner makes alone, for a shop with nobody else to ask. It is recorded as exactly that, and is
    /// refused when the business requires a second person or the stock changed since the page was opened.
    /// </summary>
    public Task<Visit<Guid>> CorrectAsync(Caller caller, Guid tenantId, Guid skuId, Guid siteId, string? counted, string? reason, long version, Guid commandKey, Guid? placeId = null, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, new(Permissions.ApproveAdjustment, Reach.Site, siteId), async scope =>
        {
            if (!MayCorrect(scope)) return Error.Conflict("other_person_needed");
            var why = Variants.Clean(reason);
            var fingerprint = Ledger.Fingerprint("correct", skuId, siteId, placeId, counted?.Trim(), why, version);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "Reason");
            var pack = await scope.Db.Packs.AsNoTracking().Include(p => p.Sku).SingleOrDefaultAsync(p => p.SkuId == skuId && p.IsBase, cancel);
            if (pack is null) return Error.NotFound;
            if (await StockWork.IsCodeAsync(scope.Db, counted?.Trim() ?? "", cancel)) return Error.Invalid("quantity_is_code", "Counted") with { Names = [counted!.Trim()] };
            if (Numbers.Parse(counted, scope.Settings.Locale) is not { } amount) return Error.Invalid("number_format", "Counted") with { Names = [scope.Settings.Locale] };
            if (PackMath.ToBase(amount, 1, pack.EntryScale, pack.Sku.Scale) is { Ok: false } bad) return Error.Invalid(bad.Error!.Code == "quantity_fraction" ? "line_fraction" : "quantity_range", "Counted");
            if (await Places.ShelfAsync(scope.Db, siteId, placeId, cancel) is not { } location) return Error.NotFound;
            var now = (await Ledger.LockAsync(scope, [(skuId, location)], cancel)).Single();
            if (now.Version != version) return Error.Conflict("stock_moved", "Counted");
            if (amount < now.Reserved) return Error.Conflict("correct_below_promised", "Counted", [Numbers.Format(now.Reserved, scope.Settings.Locale)]);
            if (now.OnHand == amount) return Error.Conflict("no_difference", "Counted");
            var document = await Ledger.NewDocumentAsync(scope, DocumentKind.Adjustment, siteId, Ledger.Today(scope), cancel, location);
            document.Reason = why;
            var line = Ledger.NewLine(scope, document, 1, skuId, pack.Id, 1, location, Math.Abs(amount - now.OnHand));
            scope.Db.DocumentLines.Add(line);
            var posting = await Ledger.PostAsync(scope, document, commandKey, [new(line, amount - now.OnHand)], null, cancel);
            if (!posting.Ok) return posting.Error!;
            Ledger.Remember(scope, commandKey, fingerprint, document.Id);
            scope.Audit("stock.corrected", document.Number, ("note", why), ("review", "direct"));
            return document.Id;
        }, cancel);

    internal static bool MayCorrect(TenantScope scope) => !scope.Settings.SeparateReviewer && scope.Grants.Any(g => g.RoleKey == Roles.Owner);

    /// <summary>Items this person is counting blind at a site right now. Nothing may tell them the recorded amount.</summary>
    internal static async Task<HashSet<Guid>> HiddenAsync(TenantScope scope, Guid? siteId, CancellationToken cancel) =>
        await scope.Db.CountLines.Where(l => scope.Db.StockCounts.Any(c => c.Id == l.CountId && c.Strict && c.State == CountState.Counting && c.CounterId == scope.Member.Id && (siteId == null || c.SiteId == siteId)))
            .Select(l => l.SkuId).ToHashSetAsync(cancel);

    /// <summary>Named only when the site has more than one shelf. Otherwise the site says enough.</summary>
    private static async Task<PlaceView?> PlaceAsync(TenantDb db, StockCount count, CancellationToken cancel) =>
        (await Places.OfAsync(db, [count.SiteId], cancel)).Where(p => p.Kind == LocationKind.Sellable).ToList() is { Count: > 1 } several ? several.SingleOrDefault(p => p.Id == count.LocationId) : null;

    private static bool MayWork(TenantScope scope, Guid siteId) => scope.Can(Permissions.SubmitCount, siteId) || scope.Can(Permissions.ApproveAdjustment, siteId);

    /// <summary>Someone who counted may decide only as the owner of a business that does not require a second person.</summary>
    private static bool MayDecide(TenantScope scope, HashSet<Guid> people) => !people.Contains(scope.Member.Id) || MayCorrect(scope);

    /// <summary>Everyone whose observations are part of this count, including the ones that had to be repeated.</summary>
    private static async Task<HashSet<Guid>> PeopleAsync(TenantScope scope, IReadOnlyList<CountLine> lines, CancellationToken cancel)
    {
        var ids = lines.Select(l => l.Id).ToList();
        var people = await scope.Db.CountAttempts.Where(a => ids.Contains(a.LineId)).Select(a => a.CountedById).ToHashSetAsync(cancel);
        people.UnionWith(lines.Select(l => l.CountedById).OfType<Guid>());
        return people;
    }

    private static async Task<Error?> SaveAsync(TenantScope scope, StockCount count, IReadOnlyDictionary<(Guid Line, Guid Pack), string> typed, CancellationToken cancel)
    {
        var lines = await scope.Db.CountLines.Include(l => l.Sku).Where(l => l.CountId == count.Id).ToListAsync(cancel);
        var skuIds = lines.Select(l => l.SkuId).ToList();
        var packs = (await scope.Db.Packs.AsNoTracking().Where(p => skuIds.Contains(p.SkuId)).ToListAsync(cancel)).ToDictionary(p => p.Id);
        foreach (var fields in typed.GroupBy(t => t.Key.Line))
        {
            if (lines.SingleOrDefault(l => l.Id == fields.Key) is not { } line) continue;
            var entries = new Dictionary<string, string>();
            decimal? total = null;
            foreach (var ((_, packId), raw) in fields)
            {
                var text = raw.Trim();
                if (text.Length == 0) continue;
                var field = $"{line.Id}-{packId}";
                if (!packs.TryGetValue(packId, out var pack) || pack.SkuId != line.SkuId) return Error.NotFound;
                if (await StockWork.IsCodeAsync(scope.Db, text, cancel)) return Error.Invalid("quantity_is_code", field) with { Names = [text] };
                if (Numbers.Parse(text, scope.Settings.Locale) is not { } amount) return Error.Invalid("number_format", field) with { Names = [scope.Settings.Locale] };
                var converted = PackMath.ToBase(amount, pack.Factor, pack.EntryScale, line.Sku.Scale);
                if (!converted.Ok) return Error.Invalid(converted.Error!.Code == "quantity_fraction" ? "line_fraction" : "quantity_range", field);
                entries[packId.ToString()] = Numbers.Format(amount, scope.Settings.Locale);
                total = (total ?? 0) + converted.Value;
            }
            if (total == line.Counted && entries.Count == line.Entries.Count && entries.All(e => line.Entries.GetValueOrDefault(e.Key) == e.Value)) continue;
            (line.Entries, line.Counted) = (entries, total);
            line.CountedById = total is null ? null : scope.Member.Id;
            line.CountedAt = total is null ? null : scope.Now;
        }
        return null;
    }

    /// <summary>Records what was seen and stops sales wherever fewer pieces lie than were promised. A second look keeps the first record.</summary>
    private static async Task StopSalesAsync(TenantScope scope, StockCount count, IReadOnlyList<CountLine> lines, CancellationToken cancel)
    {
        var states = (await Ledger.LockAsync(scope, lines.Select(l => (l.SkuId, l.LocationId)), cancel)).ToDictionary(s => s.SkuId);
        foreach (var line in lines.Where(l => l.Counted < states[l.SkuId].Reserved))
        {
            if (await scope.Db.Freezes.AnyAsync(f => f.SkuId == line.SkuId && f.LocationId == line.LocationId && f.EndedAt == null, cancel)) continue;
            scope.Db.Freezes.Add(new Freeze { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), SkuId = line.SkuId, LocationId = line.LocationId, CountId = count.Id, Observed = line.Counted!.Value, Promised = states[line.SkuId].Reserved, StartedById = scope.Member.Id, StartedAt = scope.Now });
            scope.Audit("count.shortage", count.Number, ("item", (await Ledger.CodesAsync(scope, [line.SkuId], cancel))[0]), ("found", Items.Exact(line.Counted.Value)), ("promised", Items.Exact(states[line.SkuId].Reserved)));
        }
    }

    private static async Task EndFreezesAsync(TenantScope scope, StockCount count, CountState how, CancellationToken cancel)
    {
        foreach (var freeze in await scope.Db.Freezes.Where(f => f.CountId == count.Id && f.EndedAt == null).ToListAsync(cancel))
            (freeze.EndedAt, freeze.EndedById, freeze.Resolution) = (scope.Now, scope.Member.Id, how);
    }

    private static async Task<int> RecountMovedAsync(TenantScope scope, IReadOnlyList<CountLine> lines, CancellationToken cancel)
    {
        var states = (await Ledger.LockAsync(scope, lines.Select(l => (l.SkuId, l.LocationId)), cancel)).ToDictionary(s => s.SkuId);
        var moved = lines.Where(l => states[l.SkuId].Version != l.SnapshotVersion).ToList();
        await RestartAsync(scope, moved, AttemptOutcome.StockMoved, cancel);
        return moved.Count;
    }

    private static async Task RestartAsync(TenantScope scope, IReadOnlyList<CountLine> lines, AttemptOutcome why, CancellationToken cancel)
    {
        var states = (await Ledger.LockAsync(scope, lines.Select(l => (l.SkuId, l.LocationId)), cancel)).ToDictionary(s => s.SkuId);
        foreach (var line in lines)
        {
            Keep(scope, line, why);
            (line.Attempt, line.Expected, line.SnapshotVersion) = (line.Attempt + 1, states[line.SkuId].OnHand, states[line.SkuId].Version);
            (line.Counted, line.Entries, line.CountedById, line.CountedAt) = (null, [], null, null);
        }
    }

    private static void Keep(TenantScope scope, CountLine line, AttemptOutcome outcome) => scope.Db.CountAttempts.Add(new CountAttempt
    {
        TenantId = scope.TenantId, LineId = line.Id, Attempt = line.Attempt, Expected = line.Expected, Counted = line.Counted!.Value, CountedById = line.CountedById!.Value, CountedAt = line.CountedAt!.Value, Outcome = outcome,
    });

    private static void Close(TenantScope scope, StockCount count, IReadOnlyList<CountLine> lines, CountState state)
    {
        foreach (var line in lines) Keep(scope, line, AttemptOutcome.Accepted);
        (count.State, count.ClosedAt) = (state, scope.Now);
    }

    private static async Task<Outcome<ScanResult>> PutAsync(TenantScope scope, StockCount count, Guid skuId, string text, CancellationToken cancel)
    {
        if (await scope.Db.CountLines.Where(l => l.CountId == count.Id && l.SkuId == skuId).Select(l => (Guid?)l.Id).SingleOrDefaultAsync(cancel) is { } there) return new ScanResult(ScanOutcome.AlreadyThere, there, text, [], []);
        if (!await scope.Db.Skus.AnyAsync(s => s.Id == skuId, cancel)) return Error.NotFound;
        if (await scope.Db.CountLines.CountAsync(l => l.CountId == count.Id, cancel) >= MostItems) return Error.Conflict("count_large");
        var added = await AddLinesAsync(scope, count, count.LocationId, [skuId], true, cancel);
        return new ScanResult(ScanOutcome.Added, added[0].Id, text, [], []);
    }

    private static async Task<List<CountLine>> AddLinesAsync(TenantScope scope, StockCount count, Guid location, IReadOnlyCollection<Guid> skuIds, bool byCounter, CancellationToken cancel)
    {
        if (skuIds.Count == 0) return [];
        var lines = (await Ledger.LockAsync(scope, skuIds.Select(s => (s, location)), cancel)).Select(s => new CountLine
        {
            TenantId = scope.TenantId, Id = Guid.CreateVersion7(), CountId = count.Id, SkuId = s.SkuId, LocationId = location, Expected = s.OnHand, SnapshotVersion = s.Version, AddedByCounter = byCounter,
        }).ToList();
        scope.Db.CountLines.AddRange(lines);
        return lines;
    }

    private Task<Visit<T>> ChangeAsync<T>(Caller caller, Guid tenantId, Guid countId, CountState? during, Func<TenantScope, StockCount, Task<Outcome<T>>> work, CancellationToken cancel, bool anyone = false) =>
        gate.RunAsync<T>(caller, tenantId, ToSee, async scope =>
        {
            var count = await LockCountAsync(scope, countId, cancel);
            if (count is null || !scope.Can(Permissions.ReadStock, count.SiteId) || !MayWork(scope, count.SiteId)) return Error.NotFound;
            if (during is null ? count.State is not (CountState.Counting or CountState.Review) : count.State != during) return Error.Conflict("count_closed");
            if (!anyone && count.CounterId != scope.Member.Id) return Error.Conflict("work_held", names: [count.Counter.DisplayName]);
            if (!anyone && !scope.Can(Permissions.SubmitCount, count.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.SubmitCount);
            var outcome = await work(scope, count);
            if (outcome.Ok) count.Version++;
            return outcome;
        }, cancel);

    private static Task<StockCount?> LockCountAsync(TenantScope scope, Guid countId, CancellationToken cancel) =>
        scope.Db.StockCounts.FromSql($"SELECT * FROM adastok.stock_counts WHERE tenant_id = {scope.TenantId} AND id = {countId} FOR UPDATE").Include(c => c.Counter).SingleOrDefaultAsync(cancel);
}
