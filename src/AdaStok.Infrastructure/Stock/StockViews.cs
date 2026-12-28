using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>Stock is empty while this person counts the item blind.</summary>
public sealed record StockRow(ItemRow Item, Figures? Stock);

/// <summary>AsOf is set when the quantities are those at the end of an earlier day.</summary>
public sealed record StockList(SiteView Site, IReadOnlyList<StockRow> Rows, string? Text, string? NextAfter, DateOnly? AsOf, Guid? Document, IReadOnlyList<Match> Exact);

/// <summary>Reserved is the change in what is promised to customers. The goods themselves may stay where they are.</summary>
public sealed record MovementRow(long Version, DateTimeOffset At, decimal Change, decimal After, decimal Reserved, decimal ReservedAfter, DocumentKind Kind, string Number, Guid DocumentId, string? Reason, string Actor);
public sealed record SiteStock(SiteView Site, Figures? Stock);
/// <summary>Goods expected here. They are a promise from someone else and never count as stock.</summary>
public sealed record Incoming(string From, Guid Id, string Number, DateOnly Due, bool Late, decimal Quantity, bool IsOrder = false);

/// <summary>Version is the one of this place, for a correction that must not overwrite a newer change.</summary>
public sealed record PlaceStock(PlaceView Place, Figures? Stock, long Version);

/// <summary>Stock adds up the whole site. The movements belong to one place, because only there do they lead to one balance.</summary>
public sealed record StockItem(ItemRow Item, IReadOnlyList<PackView> Packs, SiteView Site, Figures? Stock, IReadOnlyList<PlaceStock> Places, PlaceStock Place, IReadOnlyList<SiteStock> Sites, IReadOnlyList<MovementRow> Movements, long? NextBefore, bool MayCorrect,
    IReadOnlyList<ReservationRow> Reservations, IReadOnlyList<Incoming> Incoming, IReadOnlyList<Shortage> Shortages, RuleView? Rule, IReadOnlyList<SupplierView>? Suppliers, IReadOnlyList<ExtraValue> Extras);

/// <summary>A count that found less than was promised, with the numbers it saw.</summary>
public sealed record Shortage(Guid CountId, string Count, decimal Observed, decimal Promised);

public sealed record DocumentLineView(int LineNo, ItemRow Item, PackView Pack, decimal? Entered, decimal Factor, decimal? Quantity, Condition Condition, decimal? Change, decimal? After, decimal Reserved);
public sealed record DocumentLink(Guid Id, DocumentKind Kind, string Number);
public sealed record DocumentView(Guid Id, DocumentKind Kind, string Number, DocumentState State, SiteView Site, PlaceView? Place, PlaceView? To, string CreatedBy, DateTimeOffset CreatedAt, DateOnly OccurredOn, string? Reason, string? Note,
    string? Supplier, string? SlipNo, string? SeparateReason, string? PostedBy, DateTimeOffset? PostedAt, IReadOnlyList<DocumentLineView> Lines,
    string? Party, DocumentLink? Parent, (Guid Id, string Number)? Order, DocumentLink? CancelledBy, DocumentLink? Cancels, DocumentLink? Replaces, DocumentLink? ReplacedBy, bool MayCancel, bool MayReplace, bool MaySetAside, bool MayReturn, bool MayExchange, (Guid Id, string Number)? Exchange, IReadOnlyList<RelatedDocument> Later, Guid? CountId);

public sealed record LedgerProblem(string Kind, string Item, DocumentLink? Document);
/// <summary>LastNight is the last check that was recorded. Stopped items cannot move until a new one is recorded without them.</summary>
public sealed record LedgerCheck(int Positions, IReadOnlyList<LedgerProblem> Differences, DateTimeOffset? Recorded = null, IReadOnlyList<string>? Stopped = null);

/// <summary>Reads stock and explains it. Quantities always come with the site they belong to.</summary>
public sealed class StockViews(TenantGate gate)
{
    public const int PageSize = 50;
    public const int HistoryPage = 25;
    private static readonly Needs ToRead = new(Permissions.ReadStock);

    public Task<Visit<StockList>> ListAsync(Caller caller, Guid tenantId, Guid? siteId, string? text, string? after, DateOnly? asOf, CancellationToken cancel = default) =>
        gate.RunAsync<StockList>(caller, tenantId, ToRead, async scope =>
        {
            var db = scope.Db;
            if (await ChooseSiteAsync(scope, siteId, Permissions.ReadStock, cancel) is not { } site) return Error.NotFound;
            text = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            if (text is not null && Ledger.LooksLikeNumber(text))
            {
                var number = text.ToUpperInvariant();
                var found = await db.Documents.AsNoTracking().Where(d => d.Number == number).Select(d => new { d.Id, d.SiteId }).SingleOrDefaultAsync(cancel);
                if (found is not null && scope.Can(Permissions.ReadStock, found.SiteId)) return new StockList(site, [], text, null, null, found.Id, []);
            }
            var exact = text is null ? [] : await Items.ResolveAsync(db, text, cancel);
            if (exact.Count > 0) return new StockList(site, [], text, null, null, null, exact);

            var query = text is null ? db.Skus.Where(s => s.Active || db.Balances.Any(b => b.SkuId == s.Id && b.OnHand > 0)) : Items.Search(db, text);
            var items = await Items.RowsAsync(query.Where(s => after == null || string.Compare(s.CodeKey, after) > 0).OrderBy(s => s.CodeKey).Take(PageSize + 1), cancel);
            var page = items.Take(PageSize).ToList();
            var today = Ledger.Today(scope);
            if (asOf >= today) asOf = null;
            var amounts = await AmountsAsync(scope, [.. page.Select(i => i.Id)], site.Id, asOf, cancel);
            var hidden = await Counts.HiddenAsync(scope, site.Id, cancel);
            return new StockList(site, [.. page.Select(i => new StockRow(i, hidden.Contains(i.Id) ? null : amounts.GetValueOrDefault(i.Id)))], text, items.Count > PageSize ? page[^1].Code.ToUpperInvariant() : null, asOf, null, []);
        }, cancel);

    public Task<Visit<StockItem>> ItemAsync(Caller caller, Guid tenantId, Guid skuId, Guid? siteId, long? before = null, Guid? placeId = null, CancellationToken cancel = default) =>
        gate.RunAsync<StockItem>(caller, tenantId, ToRead, async scope =>
        {
            var db = scope.Db;
            var item = (await Items.RowsAsync(db.Skus.Where(s => s.Id == skuId), cancel)).SingleOrDefault();
            if (item is null || await ChooseSiteAsync(scope, siteId, Permissions.ReadStock, cancel) is not { } site) return Error.NotFound;
            var sites = await SitesAsync(scope, Permissions.ReadStock, cancel);
            var balances = await db.Balances.AsNoTracking().Where(b => b.SkuId == skuId && b.Location.Kind != LocationKind.Transit).Select(b => new { b.Location.SiteId, b.LocationId, b.Location.Kind, b.OnHand, b.Reserved, b.Version, Stopped = db.Freezes.Any(f => f.EndedAt == null && f.SkuId == b.SkuId && f.LocationId == b.LocationId) }).ToListAsync(cancel);
            var shelves = await db.Locations.AsNoTracking().Where(l => l.SiteId == site.Id && l.Kind != LocationKind.Transit).OrderBy(l => l.Kind == LocationKind.Quarantine).ThenByDescending(l => l.IsMain).ThenBy(l => l.Code)
                .Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).ToListAsync(cancel);
            var chosen = shelves.SingleOrDefault(p => placeId == null ? p.IsMain : p.Id == placeId);
            if (chosen is null) return Error.NotFound;
            var rows = await db.Movements.AsNoTracking().Where(m => m.SkuId == skuId && m.LocationId == chosen.Id && (before == null || m.BalanceVersion < before))
                .OrderByDescending(m => m.BalanceVersion).Take(HistoryPage + 1)
                .Select(m => new MovementRow(m.BalanceVersion, m.Posting.PostedAt, m.Delta, m.BalanceAfter, m.ReservedDelta, m.ReservedAfter, m.Posting.Document.Kind, m.Posting.Document.Number, m.Posting.DocumentId, m.Posting.Document.Reason, m.Posting.Actor.DisplayName))
                .ToListAsync(cancel);
            var hidden = new HashSet<Guid>();
            foreach (var s in sites) if ((await Counts.HiddenAsync(scope, s.Id, cancel)).Contains(skuId)) hidden.Add(s.Id);
            // The history would give the amount away as surely as the number itself.
            if (hidden.Contains(site.Id)) rows.Clear();
            var plans = scope.Settings.Modules.Contains(Modules.Reorder) && scope.Can(Permissions.ManagePurchasing, site.Id);
            Figures? At(Guid at) => hidden.Contains(at) ? null : new(balances.Where(b => b.SiteId == at && b.Kind == LocationKind.Sellable).Sum(b => b.OnHand), balances.Where(b => b.SiteId == at).Sum(b => b.Reserved), balances.Where(b => b.SiteId == at && b.Kind == LocationKind.Quarantine).Sum(b => b.OnHand), balances.Where(b => b.SiteId == at && b.Stopped).Sum(b => b.OnHand - b.Reserved));
            PlaceStock In(PlaceView place) => balances.SingleOrDefault(b => b.LocationId == place.Id) is { } b ? new(place, hidden.Contains(site.Id) ? null : new(b.OnHand, b.Reserved, Stopped: b.Stopped ? b.OnHand - b.Reserved : 0), b.Version) : new(place, hidden.Contains(site.Id) ? null : default(Figures), 0);
            return new StockItem(item, (await Items.PacksAsync(db, [skuId], cancel))[skuId], site, At(site.Id), [.. shelves.Select(In).Where(p => p.Place.Active || p.Stock is not { OnHand: 0 })], In(chosen),
                [.. sites.Select(s => new SiteStock(s, At(s.Id)))],
                [.. rows.Take(HistoryPage)], rows.Count > HistoryPage ? rows[HistoryPage - 1].Version : null,
                chosen.Kind == LocationKind.Sellable && !hidden.Contains(site.Id) && Counts.MayCorrect(scope) && scope.Can(Permissions.ApproveAdjustment, site.Id),
                hidden.Contains(site.Id) ? [] : await Reservations.OpenAsync(scope, db.Holds.Where(h => h.SkuId == skuId && h.Location.SiteId == site.Id), cancel),
                [.. (await Transfers.OpenAsync(scope, skuId, cancel)).Where(t => t.To.Id == site.Id).Select(t => new Incoming(t.From.Name, t.Id, t.Number, t.Due, t.Late, t.OnTheWay.Sum(i => i.Remaining))),
                    .. (await Orders.OpenAsync(scope, skuId, cancel)).Where(o => o.Site.Id == site.Id).Select(o => new Incoming(o.Supplier, o.Id, o.Number, o.Due, o.Late, o.Lines.Sum(l => l.Left), IsOrder: true))],
                hidden.Contains(site.Id) ? [] : await db.Freezes.AsNoTracking().Where(f => f.EndedAt == null && f.SkuId == skuId && f.Location.SiteId == site.Id).Select(f => new Shortage(f.CountId, f.Count.Number, f.Observed, f.Promised)).ToListAsync(cancel),
                plans ? await db.ReorderRules.AsNoTracking().Where(r => r.SkuId == skuId && r.SiteId == site.Id && r.Active).Select(r => new RuleView(r.Minimum, r.Target, r.PackId, r.SupplierId)).SingleOrDefaultAsync(cancel) : null,
                plans ? await db.Suppliers.AsNoTracking().OrderBy(s => s.NameKey).Take(500).Select(s => new SupplierView(s.Id, s.Name, s.Contact, s.LeadDays)).ToListAsync(cancel) : null,
                Fields.Values(await Fields.ActiveAsync(db, cancel), await db.Skus.Where(s => s.Id == skuId).Select(s => s.Extras).SingleAsync(cancel)));
        }, cancel);

    public Task<Visit<DocumentView>> DocumentAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<DocumentView>(caller, tenantId, ToRead, async scope =>
        {
            var db = scope.Db;
            var document = await db.Documents.AsNoTracking().Include(d => d.Site).Include(d => d.CreatedBy).Include(d => d.Supplier).SingleOrDefaultAsync(d => d.Id == documentId, cancel);
            if (document is null || !scope.Can(Permissions.ReadStock, document.SiteId) && !(document.Kind == DocumentKind.Transfer && document.State == DocumentState.Posted && Transfers.MaySee(scope, document))) return Error.NotFound;
            // The receiving site may read what was sent to it, but not how much the sender has left.
            var outside = !scope.Can(Permissions.ReadStock, document.SiteId);
            var posting = await db.Postings.AsNoTracking().Where(p => p.DocumentId == documentId).Select(p => new { p.Id, p.PostedAt, p.ReversesId, Actor = p.Actor.DisplayName }).SingleOrDefaultAsync(cancel);
            Task<DocumentLink?> Link(IQueryable<Document> which) => which.Select(d => new DocumentLink(d.Id, d.Kind, d.Number)).SingleOrDefaultAsync(cancel);
            var cancelledBy = posting is null ? null : await Link(db.Postings.Where(p => p.ReversesId == posting.Id).Select(p => p.Document));
            var replacedBy = await Link(db.Documents.Where(d => d.ReplacesId == documentId && d.State != DocumentState.Void));
            var saved = document.State == DocumentState.Posted;
            var returns = scope.Settings.Modules.Contains(Modules.Returns) && scope.Can(Permissions.StartReturn, document.SiteId);
            var canBeUndone = saved && WorkRules.Reversible.Contains(document.Kind);
            var places = await db.Locations.AsNoTracking().Where(l => l.Id == document.PlaceId || l.Id == document.ToPlaceId).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).ToListAsync(cancel);
            var several = await db.Locations.CountAsync(l => l.SiteId == document.SiteId && l.Kind == LocationKind.Sellable, cancel) > 1;
            return new DocumentView(document.Id, document.Kind, document.Number, document.State, new(document.SiteId, document.Site.Code, document.Site.Name, document.Site.Active),
                several || document.ToPlaceId is not null ? places.SingleOrDefault(p => p.Id == document.PlaceId) : null, places.SingleOrDefault(p => p.Id == document.ToPlaceId), document.CreatedBy.DisplayName, document.CreatedAt,
                document.OccurredOn, document.Reason, document.Note, document.Supplier?.Name, document.SlipNo, document.SeparateReason, posting?.Actor, posting?.PostedAt, [.. (await LinesAsync(db, documentId, await Counts.HiddenAsync(scope, document.SiteId, cancel), cancel)).Select(l => outside ? l with { After = null } : l)],
                document.Party, document.ParentId is { } parent ? await Link(db.Documents.Where(d => d.Id == parent)) : null, document.OrderId is { } on ? (on, await db.PurchaseOrders.Where(o => o.Id == on).Select(o => o.Number).SingleAsync(cancel)) : null, cancelledBy, posting?.ReversesId is { } undone ? await Link(db.Postings.Where(p => p.Id == undone).Select(p => p.Document)) : null,
                document.ReplacesId is { } replaced ? await Link(db.Documents.Where(d => d.Id == replaced)) : null, replacedBy,
                canBeUndone && cancelledBy is null && scope.Can(Permissions.ApproveAdjustment, document.SiteId),
                canBeUndone && WorkRules.Drafts.Contains(document.Kind) && document.ParentId is null && cancelledBy is not null && replacedBy is null && scope.Can(WorkRules.Permission(document.Kind), document.SiteId),
                saved && document.Kind == DocumentKind.Receipt && cancelledBy is null && scope.Can(Permissions.Move, document.SiteId),
                saved && document.Kind == DocumentKind.Issue && cancelledBy is null && returns && (await Sources.ReturnableAsync(db, documentId, document.PlaceId!.Value, cancel)).Count > 0, saved && document.Kind == DocumentKind.Return && cancelledBy is null && returns,
                await db.Exchanges.AsNoTracking().Where(e => e.Id == document.ExchangeId || e.ReturnId == documentId && e.ClosedAt == null).OrderByDescending(e => e.CreatedAt).Select(e => new { e.Id, e.Number }).FirstOrDefaultAsync(cancel) is { } exchange ? (exchange.Id, exchange.Number) : null,
                await Reservations.RelatedAsync(db, documentId, cancel), document.CountId);
        }, cancel);

    /// <summary>Rebuilds every balance from its movements and lists the items that do not agree.</summary>
    public Task<Visit<LedgerCheck>> CheckAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<LedgerCheck>(caller, tenantId, Needs.BusinessWide(Permissions.ReadAudit), async scope =>
        {
            var wrong = await scope.Db.LedgerMismatches.OrderBy(m => m.SkuId).Select(m => new
            {
                m.Kind, Item = scope.Db.Skus.Where(s => s.Id == m.SkuId).Select(s => s.Code).First(),
                Document = scope.Db.Documents.Where(d => d.Id == m.DocumentId).Select(d => new DocumentLink(d.Id, d.Kind, d.Number)).FirstOrDefault(),
            }).Take(200).ToListAsync(cancel);
            var disputed = await Checkups.DisputedAsync(scope.Db, cancel);
            return new LedgerCheck(await scope.Db.Balances.CountAsync(cancel), [.. wrong.Select(w => new LedgerProblem(w.Kind, w.Item, w.Document)).Distinct().OrderBy(p => p.Item, StringComparer.Ordinal).ThenBy(p => p.Document?.Number, StringComparer.Ordinal).Take(50)],
                await scope.Db.LedgerCheckups.MaxAsync(c => (DateTimeOffset?)c.CheckedAt, cancel), disputed.Count == 0 ? [] : await Ledger.CodesAsync(scope, disputed, cancel));
        }, cancel);

    internal static async Task<IReadOnlyList<DocumentLineView>> LinesAsync(TenantDb db, Guid documentId, IReadOnlySet<Guid> hidden, CancellationToken cancel)
    {
        var lines = await db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).Take(500).ToListAsync(cancel);
        var ids = lines.Select(l => l.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var packs = await Items.PacksAsync(db, ids, cancel);
        // A move has two legs. The page shows the one people can walk up to: a shelf before the set-aside place, and
        // either of them before the truck. Between two shelves it is the one the goods left.
        var from = lines.ToDictionary(l => l.Id, l => l.LocationId);
        var moved = (await db.Movements.AsNoTracking().Include(m => m.Location).Where(m => m.Posting.DocumentId == documentId).ToListAsync(cancel))
            .GroupBy(m => m.LineId).ToDictionary(g => g.Key, g => g.OrderBy(m => m.Location.Kind).ThenBy(m => m.LocationId != from.GetValueOrDefault(m.LineId)).First());
        return [.. lines.Select(l => new DocumentLineView(l.LineNo, items[l.SkuId], packs[l.SkuId].Single(p => p.Id == l.PackId), l.Entered, l.Factor, l.Quantity, l.Condition, moved.GetValueOrDefault(l.Id)?.Delta, hidden.Contains(l.SkuId) ? null : moved.GetValueOrDefault(l.Id)?.BalanceAfter, moved.GetValueOrDefault(l.Id)?.ReservedDelta ?? 0))];
    }

    internal static async Task<IReadOnlyList<SiteView>> SitesAsync(TenantScope scope, string permission, CancellationToken cancel) =>
        [.. (await scope.Db.Sites.AsNoTracking().Where(s => s.Active).OrderBy(s => s.Code).Select(s => new SiteView(s.Id, s.Code, s.Name, s.Active)).ToListAsync(cancel)).Where(s => scope.Can(permission, s.Id))];

    /// <summary>The named site if this person may use it, or their first one. Nothing when the named site is out of reach.</summary>
    internal static async Task<SiteView?> ChooseSiteAsync(TenantScope scope, Guid? siteId, string permission, CancellationToken cancel)
    {
        var sites = await SitesAsync(scope, permission, cancel);
        return siteId is null ? sites.FirstOrDefault() : sites.FirstOrDefault(s => s.Id == siteId);
    }

    internal static async Task<Dictionary<Guid, Figures>> AmountsAsync(TenantScope scope, IReadOnlyCollection<Guid> skuIds, Guid siteId, DateOnly? asOf, CancellationToken cancel)
    {
        var db = scope.Db;
        static Dictionary<Guid, Figures> Add(IEnumerable<(Guid Sku, LocationKind Kind, decimal OnHand, decimal Reserved, bool Stopped)> rows) => rows.GroupBy(r => r.Sku).ToDictionary(g => g.Key, g =>
            new Figures(g.Where(r => r.Kind == LocationKind.Sellable).Sum(r => r.OnHand), g.Sum(r => r.Reserved), g.Where(r => r.Kind == LocationKind.Quarantine).Sum(r => r.OnHand), g.Where(r => r.Stopped).Sum(r => r.OnHand - r.Reserved)));
        if (asOf is null)
            return Add((await db.Balances.AsNoTracking().Where(b => skuIds.Contains(b.SkuId) && b.Location.SiteId == siteId && b.Location.Kind != LocationKind.Transit).Select(b => new { b.SkuId, b.Location.Kind, b.OnHand, b.Reserved, Stopped = db.Freezes.Any(f => f.EndedAt == null && f.SkuId == b.SkuId && f.LocationId == b.LocationId) }).ToListAsync(cancel)).Select(b => (b.SkuId, b.Kind, b.OnHand, b.Reserved, b.Stopped)));
        var cutoff = Ledger.EndOf(scope, asOf.Value);
        var last = await db.Movements.AsNoTracking().Where(m => skuIds.Contains(m.SkuId) && m.Location.SiteId == siteId && m.Location.Kind != LocationKind.Transit && m.Posting.PostedAt < cutoff)
            .GroupBy(m => new { m.SkuId, m.LocationId }).Select(g => g.OrderByDescending(m => m.BalanceVersion).Select(m => new { m.SkuId, m.Location.Kind, m.BalanceAfter, m.ReservedAfter }).First()).ToListAsync(cancel);
        return Add(last.Select(m => (m.SkuId, m.Kind, m.BalanceAfter, m.ReservedAfter, false)));
    }
}
