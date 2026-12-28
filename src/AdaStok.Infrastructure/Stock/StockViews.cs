using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Infrastructure.Catalog;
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
public sealed record StockItem(ItemRow Item, IReadOnlyList<PackView> Packs, SiteView Site, Figures? Stock, long Version, IReadOnlyList<SiteStock> Sites, IReadOnlyList<MovementRow> Movements, long? NextBefore, bool MayCorrect,
    IReadOnlyList<ReservationRow> Reservations);

public sealed record DocumentLineView(int LineNo, ItemRow Item, PackView Pack, decimal? Entered, decimal Factor, decimal? Quantity, decimal? Change, decimal? After, decimal Reserved);
public sealed record DocumentLink(Guid Id, DocumentKind Kind, string Number);
public sealed record DocumentView(Guid Id, DocumentKind Kind, string Number, DocumentState State, SiteView Site, string CreatedBy, DateTimeOffset CreatedAt, DateOnly OccurredOn, string? Reason, string? Note,
    string? Supplier, string? SlipNo, string? SeparateReason, string? PostedBy, DateTimeOffset? PostedAt, IReadOnlyList<DocumentLineView> Lines,
    string? Party, DocumentLink? Parent, DocumentLink? CancelledBy, DocumentLink? Cancels, DocumentLink? Replaces, DocumentLink? ReplacedBy, bool MayCancel, bool MayReplace, Guid? CountId);

public sealed record LedgerProblem(string Kind, string Item, DocumentLink? Document);
public sealed record LedgerCheck(int Positions, IReadOnlyList<LedgerProblem> Differences);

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

    public Task<Visit<StockItem>> ItemAsync(Caller caller, Guid tenantId, Guid skuId, Guid? siteId, long? before = null, CancellationToken cancel = default) =>
        gate.RunAsync<StockItem>(caller, tenantId, ToRead, async scope =>
        {
            var db = scope.Db;
            var item = (await Items.RowsAsync(db.Skus.Where(s => s.Id == skuId), cancel)).SingleOrDefault();
            if (item is null || await ChooseSiteAsync(scope, siteId, Permissions.ReadStock, cancel) is not { } site) return Error.NotFound;
            var sites = await SitesAsync(scope, Permissions.ReadStock, cancel);
            var balances = await db.Balances.AsNoTracking().Where(b => b.SkuId == skuId && b.Location.Kind == LocationKind.Sellable).Select(b => new { b.Location.SiteId, b.OnHand, b.Reserved, b.Version }).ToListAsync(cancel);
            var rows = await db.Movements.AsNoTracking().Where(m => m.SkuId == skuId && m.Location.SiteId == site.Id && m.Location.Kind == LocationKind.Sellable && (before == null || m.BalanceVersion < before))
                .OrderByDescending(m => m.BalanceVersion).Take(HistoryPage + 1)
                .Select(m => new MovementRow(m.BalanceVersion, m.Posting.PostedAt, m.Delta, m.BalanceAfter, m.ReservedDelta, m.ReservedAfter, m.Posting.Document.Kind, m.Posting.Document.Number, m.Posting.DocumentId, m.Posting.Document.Reason, m.Posting.Actor.DisplayName))
                .ToListAsync(cancel);
            var here = balances.SingleOrDefault(b => b.SiteId == site.Id);
            var hidden = new HashSet<Guid>();
            foreach (var s in sites) if ((await Counts.HiddenAsync(scope, s.Id, cancel)).Contains(skuId)) hidden.Add(s.Id);
            // The history would give the amount away as surely as the number itself.
            if (hidden.Contains(site.Id)) rows.Clear();
            return new StockItem(item, (await Items.PacksAsync(db, [skuId], cancel))[skuId], site, hidden.Contains(site.Id) ? null : here is null ? default(Figures) : new(here.OnHand, here.Reserved), here?.Version ?? 0,
                [.. sites.Select(s => new SiteStock(s, hidden.Contains(s.Id) ? null : balances.SingleOrDefault(b => b.SiteId == s.Id) is { } there ? new(there.OnHand, there.Reserved) : default(Figures)))],
                [.. rows.Take(HistoryPage)], rows.Count > HistoryPage ? rows[HistoryPage - 1].Version : null,
                !hidden.Contains(site.Id) && Counts.MayCorrect(scope) && scope.Can(Permissions.ApproveAdjustment, site.Id),
                hidden.Contains(site.Id) ? [] : await Reservations.OpenAsync(scope, db.Holds.Where(h => h.SkuId == skuId && h.Location.SiteId == site.Id), cancel));
        }, cancel);

    public Task<Visit<DocumentView>> DocumentAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<DocumentView>(caller, tenantId, ToRead, async scope =>
        {
            var db = scope.Db;
            var document = await db.Documents.AsNoTracking().Include(d => d.Site).Include(d => d.CreatedBy).Include(d => d.Supplier).SingleOrDefaultAsync(d => d.Id == documentId, cancel);
            if (document is null || !scope.Can(Permissions.ReadStock, document.SiteId)) return Error.NotFound;
            var posting = await db.Postings.AsNoTracking().Where(p => p.DocumentId == documentId).Select(p => new { p.Id, p.PostedAt, p.ReversesId, Actor = p.Actor.DisplayName }).SingleOrDefaultAsync(cancel);
            Task<DocumentLink?> Link(IQueryable<Document> which) => which.Select(d => new DocumentLink(d.Id, d.Kind, d.Number)).SingleOrDefaultAsync(cancel);
            var cancelledBy = posting is null ? null : await Link(db.Postings.Where(p => p.ReversesId == posting.Id).Select(p => p.Document));
            var replacedBy = await Link(db.Documents.Where(d => d.ReplacesId == documentId && d.State != DocumentState.Void));
            var canBeUndone = document is { State: DocumentState.Posted, Kind: DocumentKind.Receipt or DocumentKind.Issue };
            return new DocumentView(document.Id, document.Kind, document.Number, document.State, new(document.SiteId, document.Site.Code, document.Site.Name, document.Site.Active), document.CreatedBy.DisplayName, document.CreatedAt,
                document.OccurredOn, document.Reason, document.Note, document.Supplier?.Name, document.SlipNo, document.SeparateReason, posting?.Actor, posting?.PostedAt, await LinesAsync(db, documentId, await Counts.HiddenAsync(scope, document.SiteId, cancel), cancel),
                document.Party, document.ParentId is { } parent ? await Link(db.Documents.Where(d => d.Id == parent)) : null, cancelledBy, posting?.ReversesId is { } undone ? await Link(db.Postings.Where(p => p.Id == undone).Select(p => p.Document)) : null,
                document.ReplacesId is { } replaced ? await Link(db.Documents.Where(d => d.Id == replaced)) : null, replacedBy,
                canBeUndone && cancelledBy is null && scope.Can(Permissions.ApproveAdjustment, document.SiteId),
                canBeUndone && document.ParentId is null && cancelledBy is not null && replacedBy is null && scope.Can(StockWork.PermissionFor(document.Kind), document.SiteId), document.CountId);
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
            return new LedgerCheck(await scope.Db.Balances.CountAsync(cancel), [.. wrong.Select(w => new LedgerProblem(w.Kind, w.Item, w.Document)).Distinct().OrderBy(p => p.Item, StringComparer.Ordinal).ThenBy(p => p.Document?.Number, StringComparer.Ordinal).Take(50)]);
        }, cancel);

    internal static async Task<IReadOnlyList<DocumentLineView>> LinesAsync(TenantDb db, Guid documentId, IReadOnlySet<Guid> hidden, CancellationToken cancel)
    {
        var lines = await db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).Take(500).ToListAsync(cancel);
        var ids = lines.Select(l => l.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var packs = await Items.PacksAsync(db, ids, cancel);
        var moved = await db.Movements.AsNoTracking().Where(m => m.Posting.DocumentId == documentId).ToDictionaryAsync(m => m.LineId, cancel);
        return [.. lines.Select(l => new DocumentLineView(l.LineNo, items[l.SkuId], packs[l.SkuId].Single(p => p.Id == l.PackId), l.Entered, l.Factor, l.Quantity, moved.GetValueOrDefault(l.Id)?.Delta, hidden.Contains(l.SkuId) ? null : moved.GetValueOrDefault(l.Id)?.BalanceAfter, moved.GetValueOrDefault(l.Id)?.ReservedDelta ?? 0))];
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
        if (asOf is null)
            return await db.Balances.AsNoTracking().Where(b => skuIds.Contains(b.SkuId) && b.Location.SiteId == siteId && b.Location.Kind == LocationKind.Sellable).ToDictionaryAsync(b => b.SkuId, b => new Figures(b.OnHand, b.Reserved), cancel);
        var cutoff = Ledger.EndOf(scope, asOf.Value);
        var last = await db.Movements.AsNoTracking().Where(m => skuIds.Contains(m.SkuId) && m.Location.SiteId == siteId && m.Location.Kind == LocationKind.Sellable && m.Posting.PostedAt < cutoff)
            .GroupBy(m => m.SkuId).Select(g => g.OrderByDescending(m => m.BalanceVersion).Select(m => new { m.SkuId, m.BalanceAfter, m.ReservedAfter }).First()).ToListAsync(cancel);
        return last.ToDictionary(m => m.SkuId, m => new Figures(m.BalanceAfter, m.ReservedAfter));
    }
}
