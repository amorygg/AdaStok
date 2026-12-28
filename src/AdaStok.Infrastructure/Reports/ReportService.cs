using System.Globalization;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Reports;

/// <summary>What a person asked for. Days are business days, and both ends are included.</summary>
public sealed record ReportFilter(Guid? SiteId = null, DateOnly? From = null, DateOnly? To = null, string? Find = null, int? Days = null, Guid? ItemId = null, string? After = null);

/// <summary>What a report really covers after the request was checked. It is printed on the page and in the file.</summary>
public sealed record ReportCover(string Business, SiteView Site, IReadOnlyList<SiteView> Sites, DateOnly From, DateOnly To, string? Find, int Days, ItemRow? Item, DateTimeOffset MadeAt, string MadeBy, string TimeZone, bool MayDownload);

/// <summary>Hidden counts the items left out because the reader is counting them blind right now.</summary>
public sealed record ReportPage<T>(ReportCover Cover, IReadOnlyList<T> Rows, string? NextAfter, int Hidden);

public sealed record PlaceRow(ItemRow Item, PlaceView Place, decimal OnHand, decimal Reserved, decimal Available, IReadOnlyList<ExtraValue> Extras);

/// <summary>Start + Received + Out + Returned + Moved + Corrected = End, always. A cancellation counts where the cancelled document counted.</summary>
public sealed record StatementRow(ItemRow Item, decimal Start, decimal Received, decimal Out, decimal Returned, decimal Moved, decimal Corrected, decimal End);
public sealed record ChangeRow(long Id, DateTimeOffset At, DateOnly Day, DocumentLink Document, string? Reason, string? Party, ItemRow Item, PlaceView Place, decimal Change, decimal After, string By);
public sealed record SlowRow(ItemRow Item, decimal OnHand, DateOnly? LastSale, int? DaysSinceSale, DateOnly? LastArrival, int? DaysSinceArrival);

/// <summary>One line of a delivery. Due is what the order still expects of this item now, and empty without an order.</summary>
public sealed record DeliveryRow(DocumentLink Document, DateOnly Day, string? Supplier, string? SlipNo, string? Order, Guid? OrderId, ItemRow Item, string Pack, bool IsBase, decimal Entered, decimal Factor, decimal Accepted, decimal SetAside, decimal Refused, decimal? Due, string By, bool Cancelled);

/// <summary>Found is who counted, set aside or first saved. Decided is who approved. The same person means nobody else looked.</summary>
public sealed record CorrectionRow(long Id, DateTimeOffset At, DocumentLink Document, ItemRow Item, decimal Change, string? Reason, string Found, string Decided, DocumentLink? About);

internal sealed record Batch<T>(IReadOnlyList<T> Rows, string? Next);

/// <summary>One report. The page and the download read it through the same function, so they cannot disagree.</summary>
public sealed class Report<T>
{
    internal Report(string key, Func<TenantScope, ReportCover, IReadOnlySet<Guid>, string?, int, CancellationToken, Task<Batch<T>>> read) => (Key, Read) = (key, read);
    public string Key { get; }
    internal Func<TenantScope, ReportCover, IReadOnlySet<Guid>, string?, int, CancellationToken, Task<Batch<T>>> Read { get; }
}

/// <summary>How a report looks as a file. The titles come from the page, in the reader's language.</summary>
public sealed record SheetColumn<T>(string Title, Func<T, object?> Value, int Width = 14);
public sealed record SheetLayout<T>(string Name, IReadOnlyList<SheetColumn<T>> Columns, string AboutName, Func<int, int, IReadOnlyList<(string Name, object? Value)>> About);

/// <summary>Answers why stock is what it is, on a page and as a file.</summary>
public sealed class ReportService(TenantGate gate)
{
    public const int PageSize = 50;
    private const int FileBatch = 1000;
    private static readonly Needs ToRead = new(Permissions.ReadStock);
    public static readonly IReadOnlyList<int> IdleChoices = [30, 60, 90, 180];

    public static readonly Report<PlaceRow> Stock = new("stock", StockAsync);
    public static readonly Report<StatementRow> Statement = new("statement", StatementAsync);
    public static readonly Report<ChangeRow> Changes = new("changes", ChangesAsync);
    public static readonly Report<SlowRow> Slow = new("slow", SlowAsync);
    public static readonly Report<DeliveryRow> Deliveries = new("deliveries", DeliveriesAsync);
    public static readonly Report<CorrectionRow> Corrections = new("corrections", CorrectionsAsync);

    public Task<Visit<ReportPage<T>>> PageAsync<T>(Caller caller, Guid tenantId, Report<T> report, ReportFilter filter, CancellationToken cancel = default) =>
        gate.RunAsync<ReportPage<T>>(caller, tenantId, ToRead, async scope =>
        {
            if (await CoverAsync(scope, filter, cancel) is not { } cover) return Error.NotFound;
            var hidden = await Counts.HiddenAsync(scope, cover.Site.Id, cancel);
            var batch = await report.Read(scope, cover, hidden, filter.After, PageSize, cancel);
            return new ReportPage<T>(cover, batch.Rows, batch.Next, hidden.Count);
        }, cancel);

    /// <summary>
    /// Builds the whole report as a file, with the same filters, sites and hidden items as the page. All of it is read as
    /// of one moment while others keep posting. The transaction ends before the file is sent, so a slow connection holds nothing.
    /// </summary>
    public async Task<Visit<Stream>> DownloadAsync<T>(Caller caller, Guid tenantId, Report<T> report, ReportFilter filter, Func<ReportCover, IReadOnlyList<ExtraField>, SheetLayout<T>> describe, CancellationToken cancel = default)
    {
        Workbook? book = null;
        using var turn = await HeavyWork.TakeTurnAsync(cancel);
        try
        {
            var visit = await gate.RunAsync<Stream>(caller, tenantId, ToRead with { Snapshot = true }, async scope =>
            {
                if (await CoverAsync(scope, filter, cancel) is not { } cover) return Error.NotFound;
                if (await gate.RefuseAsync(scope, Permissions.RunExport, cover.Site.Id, caller, cancel) is { } refused) return refused;
                var hidden = await Counts.HiddenAsync(scope, cover.Site.Id, cancel);
                var layout = describe(cover, await Fields.ActiveAsync(scope.Db, cancel));
                book?.Dispose();
                book = new Workbook(Ledger.Zone(scope));
                book.Begin(layout.Name, [.. layout.Columns.Select(c => (c.Title, c.Width))]);
                var (after, rows) = ((string?)null, 0);
                do
                {
                    var batch = await report.Read(scope, cover, hidden, after, FileBatch, cancel);
                    foreach (var row in batch.Rows) book.Row(layout.Columns.Select(c => c.Value(row)));
                    (after, rows) = (batch.Next, rows + batch.Rows.Count);
                    scope.Db.ChangeTracker.Clear();
                } while (after is not null);
                book.Begin(layout.AboutName, [("", 26), ("", 60)]);
                foreach (var (name, value) in layout.About(rows, hidden.Count)) book.Row([name, value]);
                scope.Audit("report.downloaded", report.Key, [("site", cover.Site.Code), ("period", $"{cover.From:yyyy-MM-dd} > {cover.To:yyyy-MM-dd}"), .. cover.Find is null ? [] : new[] { ("find", cover.Find) }, .. cover.Item is null ? [] : new[] { ("item", cover.Item.Code) }, ("rows", $"{rows}")]);
                return Outcome.Of(book.Finish());
            }, cancel);
            if (visit.Result.Ok) book = null;
            return visit;
        }
        finally { book?.Dispose(); }
    }

    /// <summary>A mistyped period is put right instead of refused, and the page always says which days it shows.</summary>
    private static async Task<ReportCover?> CoverAsync(TenantScope scope, ReportFilter filter, CancellationToken cancel)
    {
        if (await StockViews.ChooseSiteAsync(scope, filter.SiteId, Permissions.ReadStock, cancel) is not { } site) return null;
        var today = Ledger.Today(scope);
        var to = filter.To is { } typedTo && typedTo < today ? typedTo : today;
        var from = filter.From ?? new DateOnly(to.Year, to.Month, 1);
        if (from > to) (from, to) = (to, from > today ? today : from);
        var item = filter.ItemId is { } id ? (await Items.RowsAsync(scope.Db.Skus.Where(s => s.Id == id), cancel)).SingleOrDefault() : null;
        if (filter.ItemId is not null && item is null) return null;
        var find = string.IsNullOrWhiteSpace(filter.Find) ? null : filter.Find.Trim();
        return new(scope.Business.DisplayName, site, await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel), from, to, find, IdleChoices.Contains(filter.Days ?? 0) ? filter.Days!.Value : IdleChoices[0], item,
            scope.Now, scope.Member.DisplayName, scope.Settings.TimeZone, scope.Can(Permissions.RunExport, site.Id));
    }

    /// <summary>
    /// The items of one batch in code order, and the code to continue after. It walks along the codes a step at a time and
    /// asks which of those items belong on the report. Asked as one question, the database sorts the whole catalog for
    /// every batch whenever it misjudges how many items there are.
    /// </summary>
    private static async Task<(IReadOnlyList<ItemRow> Items, List<Guid> Ids, string? Next)> ItemsAsync(TenantDb db, IQueryable<Sku> query, Func<IReadOnlyCollection<Guid>, IQueryable<Guid>> belong, string? after, int take, CancellationToken cancel)
    {
        const int step = 500;
        var (found, from, more) = (new List<(Guid Id, string Key)>(), after, true);
        while (more && found.Count <= take)
        {
            var seen = await query.Where(s => from == null || string.Compare(s.CodeKey, from) > 0).OrderBy(s => s.CodeKey).Select(s => new { s.Id, s.CodeKey }).Take(step).ToListAsync(cancel);
            var ids = seen.Select(s => s.Id).ToList();
            var wanted = seen.Count == 0 ? [] : await belong(ids).ToHashSetAsync(cancel);
            found.AddRange(seen.Where(s => wanted.Contains(s.Id)).Select(s => (s.Id, s.CodeKey)));
            more = seen.Count == step;
            if (more) from = seen[^1].CodeKey;
        }
        var page = found.Take(take).Select(f => f.Id).ToList();
        var rows = await Items.RowsAsync(db.Skus.Where(s => page.Contains(s.Id)).OrderBy(s => s.CodeKey), cancel);
        return (rows, page, found.Count > take ? found[take - 1].Key : null);
    }

    private static IQueryable<Sku> Asked(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden)
    {
        var query = cover.Find is null ? scope.Db.Skus : Items.Search(scope.Db, cover.Find);
        if (cover.Item is { } item) query = query.Where(s => s.Id == item.Id);
        return hidden.Count == 0 ? query : query.Where(s => !hidden.Contains(s.Id));
    }

    private static async Task<Batch<PlaceRow>> StockAsync(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, string? after, int take, CancellationToken cancel)
    {
        var (db, site) = (scope.Db, cover.Site.Id);
        var (items, ids, next) = await ItemsAsync(db, Asked(scope, cover, hidden), some => db.Balances.Where(b => some.Contains(b.SkuId) && b.OnHand > 0 && b.Location.SiteId == site && b.Location.Kind != LocationKind.Transit).Select(b => b.SkuId), after, take, cancel);
        var rows = (await db.Balances.AsNoTracking().Where(b => ids.Contains(b.SkuId) && b.OnHand > 0 && b.Location.SiteId == site && b.Location.Kind != LocationKind.Transit)
            .Select(b => new { b.SkuId, b.OnHand, b.Reserved, Place = new PlaceView(b.LocationId, b.Location.SiteId, b.Location.Code, b.Location.Name, b.Location.Kind, b.Location.IsMain, b.Location.Active), Stopped = db.Freezes.Any(f => f.EndedAt == null && f.SkuId == b.SkuId && f.LocationId == b.LocationId) }).ToListAsync(cancel)).ToLookup(b => b.SkuId);
        var fields = await Fields.ActiveAsync(db, cancel);
        var extras = fields.Count == 0 ? [] : await db.Skus.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.Extras }).ToDictionaryAsync(s => s.Id, s => s.Extras, cancel);
        return new([.. items.SelectMany(i => rows[i.Id].OrderBy(r => r.Place.Kind == LocationKind.Quarantine).ThenByDescending(r => r.Place.IsMain).ThenBy(r => r.Place.Code, StringComparer.Ordinal)
            .Select(r => new PlaceRow(i, r.Place, r.OnHand, r.Reserved, r.Place.Kind == LocationKind.Sellable && !r.Stopped ? r.OnHand - r.Reserved : 0, fields.Count == 0 ? [] : Fields.Values(fields, extras[i.Id]))))], next);
    }

    private static async Task<Batch<StatementRow>> StatementAsync(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, string? after, int take, CancellationToken cancel)
    {
        var (db, site, start, end) = (scope.Db, cover.Site.Id, Ledger.EndOf(scope, cover.From.AddDays(-1)), Ledger.EndOf(scope, cover.To));
        // Goods that are gone now still belong on the statement when they moved since the period began.
        var (items, ids, next) = await ItemsAsync(db, Asked(scope, cover, hidden), some => db.Balances.Where(b => some.Contains(b.SkuId) && b.Location.SiteId == site && b.Location.Kind != LocationKind.Transit
            && (b.OnHand > 0 || db.Movements.Any(m => m.SkuId == b.SkuId && m.LocationId == b.LocationId && m.Posting.PostedAt >= start))).Select(b => b.SkuId), after, take, cancel);
        var sums = (await (from m in db.Movements.AsNoTracking()
                           join o in db.Postings on m.Posting.ReversesId equals (Guid?)o.Id into undone
                           from o in undone.DefaultIfEmpty()
                           where ids.Contains(m.SkuId) && m.Location.SiteId == site && m.Location.Kind != LocationKind.Transit && m.Posting.PostedAt < end && m.Delta != 0
                           group m.Delta by new { m.SkuId, Kind = o == null ? m.Posting.Document.Kind : o.Document.Kind, Before = m.Posting.PostedAt < start } into g
                           select new { g.Key.SkuId, g.Key.Kind, g.Key.Before, Sum = g.Sum() }).ToListAsync(cancel)).ToLookup(s => s.SkuId);
        return new([.. items.Select(i =>
        {
            decimal Of(params DocumentKind[] kinds) => sums[i.Id].Where(s => !s.Before && kinds.Contains(s.Kind)).Sum(s => s.Sum);
            var row = new StatementRow(i, sums[i.Id].Where(s => s.Before).Sum(s => s.Sum), Of(DocumentKind.Opening, DocumentKind.Receipt), Of(DocumentKind.Issue, DocumentKind.SupplierReturn), Of(DocumentKind.Return),
                Of(DocumentKind.Move, DocumentKind.Transfer, DocumentKind.Arrival, DocumentKind.Restock), Of(DocumentKind.Adjustment, DocumentKind.WriteOff), sums[i.Id].Sum(s => s.Sum));
            return row.Start + row.Received + row.Out + row.Returned + row.Moved + row.Corrected == row.End ? row
                : throw new InvalidOperationException($"The statement of {i.Code} does not add up. A kind of document is missing from it.");
        }).Where(r => r.End != 0 || sums[r.Item.Id].Any(s => !s.Before))], next);
    }

    private static async Task<Batch<ChangeRow>> ChangesAsync(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, string? after, int take, CancellationToken cancel)
    {
        var (db, site, start, end) = (scope.Db, cover.Site.Id, Ledger.EndOf(scope, cover.From.AddDays(-1)), Ledger.EndOf(scope, cover.To));
        var query = db.Movements.AsNoTracking().Where(m => m.Delta != 0 && m.Location.SiteId == site && m.Location.Kind != LocationKind.Transit && m.Posting.PostedAt >= start && m.Posting.PostedAt < end);
        return await MovementsAsync(scope, cover, hidden, query, after, take, cancel, rows => rows.Select(m => new
        {
            m.Id, m.Posting.PostedAt, m.Posting.Document.OccurredOn, Document = new DocumentLink(m.Posting.DocumentId, m.Posting.Document.Kind, m.Posting.Document.Number), m.Posting.Document.Reason, m.Posting.Document.Party, m.SkuId,
            Place = new PlaceView(m.LocationId, m.Location.SiteId, m.Location.Code, m.Location.Name, m.Location.Kind, m.Location.IsMain, m.Location.Active), m.Delta, m.BalanceAfter, By = m.Posting.Actor.DisplayName,
        }), m => (m.PostedAt, m.Id), m => m.SkuId, (m, item) => new ChangeRow(m.Id, m.PostedAt, m.OccurredOn, m.Document, m.Reason, m.Party, item, m.Place, m.Delta, m.BalanceAfter, m.By));
    }

    /// <summary>Time since the last sale and time since the last arrival are two different answers, so they are two columns.</summary>
    private static async Task<Batch<SlowRow>> SlowAsync(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, string? after, int take, CancellationToken cancel)
    {
        var (db, site, today) = (scope.Db, cover.Site.Id, Ledger.Today(scope));
        var limit = today.AddDays(-cover.Days);
        var sold = Sources.Standing(db).Where(l => l.Document.SiteId == site && l.Document.Kind == DocumentKind.Issue && l.Document.Reason == "sale" && l.Quantity > 0);
        var recent = sold.Where(l => l.Document.OccurredOn > limit);
        var (items, ids, next) = await ItemsAsync(db, Asked(scope, cover, hidden), some => db.Balances.Where(b => some.Contains(b.SkuId) && b.OnHand > 0 && b.Location.SiteId == site && b.Location.Kind == LocationKind.Sellable
            && !recent.Where(l => some.Contains(l.SkuId)).Any(l => l.SkuId == b.SkuId)).Select(b => b.SkuId), after, take, cancel);
        var stock = await db.Balances.AsNoTracking().Where(b => ids.Contains(b.SkuId) && b.Location.SiteId == site && b.Location.Kind == LocationKind.Sellable).GroupBy(b => b.SkuId).Select(g => new { g.Key, Sum = g.Sum(b => b.OnHand) }).ToDictionaryAsync(g => g.Key, g => g.Sum, cancel);
        var arrivals = Sources.Standing(db).Where(l => l.Quantity > 0 && l.Condition == Condition.Good && l.Document.SiteId == site && (l.Document.Kind == DocumentKind.Receipt || l.Document.Kind == DocumentKind.Opening || l.Document.Kind == DocumentKind.Arrival));
        // Asked for one item at a time inside one query, so the database starts from the item and not from every document.
        var last = await db.Skus.Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, Sale = sold.Where(l => l.SkuId == s.Id).Max(l => (DateOnly?)l.Document.OccurredOn), Arrival = arrivals.Where(l => l.SkuId == s.Id).Max(l => (DateOnly?)l.Document.OccurredOn) }).ToDictionaryAsync(s => s.Id, cancel);
        int? Since(DateOnly? day) => day is { } d ? today.DayNumber - d.DayNumber : null;
        return new([.. items.Select(i =>
        {
            var (sale, arrival) = (last[i.Id].Sale, last[i.Id].Arrival);
            return new SlowRow(i, stock[i.Id], sale, Since(sale), arrival, Since(arrival));
        })], next);
    }

    private static async Task<Batch<DeliveryRow>> DeliveriesAsync(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, string? after, int take, CancellationToken cancel)
    {
        var (db, site, start, end) = (scope.Db, cover.Site.Id, Ledger.EndOf(scope, cover.From.AddDays(-1)), Ledger.EndOf(scope, cover.To));
        var query = db.Postings.AsNoTracking().Where(p => p.ReversesId == null && p.Document.Kind == DocumentKind.Receipt && p.Document.SiteId == site && p.PostedAt >= start && p.PostedAt < end);
        if (cover.Find is not null)
        {
            var skus = Items.Search(db, cover.Find).Select(s => s.Id);
            var like = $"%{cover.Find.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            query = query.Where(p => EF.Functions.ILike(p.Document.Supplier!.Name, like) || EF.Functions.ILike(p.Document.SlipNo!, like) || EF.Functions.ILike(p.Document.Number, like) || db.DocumentLines.Any(l => l.DocumentId == p.DocumentId && !l.Removed && skus.Contains(l.SkuId)));
        }
        Guid? last = Guid.TryParse(after, out var id) ? id : null;
        // Whole deliveries stay together, so a batch counts deliveries and not lines.
        var many = Math.Max(1, take / 5);
        var found = await query.Where(p => last == null || p.Id.CompareTo(last.Value) > 0).OrderBy(p => p.Id).Take(many + 1)
            .Select(p => new { p.Id, p.DocumentId, p.Document.Number, p.Document.OccurredOn, Supplier = p.Document.Supplier!.Name, p.Document.SlipNo, p.Document.OrderId, By = p.Actor.DisplayName, Cancelled = db.Postings.Any(r => r.ReversesId == p.Id) }).ToListAsync(cancel);
        var page = found.Take(many).ToList();
        var documents = page.Select(p => p.DocumentId).ToList();
        var lines = await db.DocumentLines.AsNoTracking().Include(l => l.Pack).Where(l => documents.Contains(l.DocumentId) && !l.Removed && l.Quantity > 0).OrderBy(l => l.LineNo).ToListAsync(cancel);
        var skuIds = lines.Select(l => l.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => skuIds.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var orderIds = page.Select(p => p.OrderId).OfType<Guid>().Distinct().ToList();
        var numbers = await db.PurchaseOrders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => (o.Number, o.State), cancel);
        var progress = await Orders.ProgressAsync(db, orderIds, cancel);
        var expected = await db.PurchaseLines.AsNoTracking().Where(l => orderIds.Contains(l.OrderId) && !l.Removed).ToDictionaryAsync(l => l.Id, cancel);
        var byDocument = lines.Where(l => !hidden.Contains(l.SkuId)).ToLookup(l => l.DocumentId);
        return new([.. page.SelectMany(p => byDocument[p.DocumentId].Select(l => new DeliveryRow(new(p.DocumentId, DocumentKind.Receipt, p.Number), p.OccurredOn, p.Supplier, p.SlipNo, p.OrderId is { } o ? numbers[o].Number : null, p.OrderId,
            items[l.SkuId], l.Pack.Label, l.Pack.IsBase, l.Entered!.Value, l.Factor, l.Condition == Condition.Good ? l.Quantity!.Value : 0, l.Condition == Condition.Damaged ? l.Quantity!.Value : 0, l.Condition == Condition.Refused ? l.Quantity!.Value : 0,
            p.OrderId is { } on && numbers[on].State == OrderState.Sent && l.OrderLineId is { } line && expected.TryGetValue(line, out var ordered) ? progress.GetValueOrDefault(line).DueOf(ordered) : null, p.By, p.Cancelled)))],
            found.Count > many ? page[^1].Id.ToString() : null);
    }

    private static Task<Batch<CorrectionRow>> CorrectionsAsync(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, string? after, int take, CancellationToken cancel)
    {
        var (db, site, start, end) = (scope.Db, cover.Site.Id, Ledger.EndOf(scope, cover.From.AddDays(-1)), Ledger.EndOf(scope, cover.To));
        // A cancelled move changes two places. The leg that people can see is enough.
        var query = db.Movements.AsNoTracking().Where(m => m.Delta != 0 && m.Location.SiteId == site && m.Posting.PostedAt >= start && m.Posting.PostedAt < end
            && (m.Posting.Document.Kind == DocumentKind.Adjustment || m.Posting.Document.Kind == DocumentKind.WriteOff || m.Posting.Document.Kind == DocumentKind.Reversal && m.Location.Kind != LocationKind.Transit));
        return MovementsAsync(scope, cover, hidden, query, after, take, cancel, rows => rows.Select(m => new
        {
            m.Id, m.Posting.PostedAt, Document = new DocumentLink(m.Posting.DocumentId, m.Posting.Document.Kind, m.Posting.Document.Number), m.SkuId, m.Delta, m.Posting.Document.Reason, Decided = m.Posting.Actor.DisplayName,
            Counter = db.CountLines.Where(c => c.CountId == m.Posting.Document.CountId && c.SkuId == m.SkuId && c.LocationId == m.LocationId).Select(c => c.CountedBy!.DisplayName).FirstOrDefault(),
            Undone = db.Postings.Where(p => p.Id == m.Posting.ReversesId).Select(p => new { p.DocumentId, p.Document.Kind, p.Document.Number, By = p.Actor.DisplayName }).FirstOrDefault(),
            Parent = db.Documents.Where(d => d.Id == m.Posting.Document.ParentId).Select(d => new { d.Id, d.Kind, d.Number, By = d.CreatedBy.DisplayName }).FirstOrDefault(),
        }), m => (m.PostedAt, m.Id), m => m.SkuId, (m, item) => new CorrectionRow(m.Id, m.PostedAt, m.Document, item, m.Delta, m.Reason, m.Counter ?? m.Undone?.By ?? m.Parent?.By ?? m.Decided, m.Decided,
            m.Undone is { } u ? new(u.DocumentId, u.Kind, u.Number) : m.Parent is { } p ? new(p.Id, p.Kind, p.Number) : null));
    }

    /// <summary>Movements in the order they were saved, a batch at a time.</summary>
    private static async Task<Batch<TRow>> MovementsAsync<TRaw, TRow>(TenantScope scope, ReportCover cover, IReadOnlySet<Guid> hidden, IQueryable<Movement> query, string? after, int take, CancellationToken cancel,
        Func<IQueryable<Movement>, IQueryable<TRaw>> select, Func<TRaw, (DateTimeOffset At, long Id)> place, Func<TRaw, Guid> sku, Func<TRaw, ItemRow, TRow> row)
    {
        if (cover.Item is { } only) query = query.Where(m => m.SkuId == only.Id);
        if (hidden.Count > 0) query = query.Where(m => !hidden.Contains(m.SkuId));
        if (after?.Split('_') is [var ticks, var number] && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var time) && time <= DateTime.MaxValue.Ticks && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var last = new DateTimeOffset(time, TimeSpan.Zero);
            query = query.Where(m => m.Posting.PostedAt >= last && (m.Posting.PostedAt > last || m.Id > id));
        }
        if (cover.Item is null && cover.Find is not null) query = await OnlyAskedAsync(scope.Db, query, cover.Find, take, cancel);
        var rows = await select(query.OrderBy(m => m.Posting.PostedAt).ThenBy(m => m.Id).Take(take + 1)).ToListAsync(cancel);
        var page = rows.Take(take).ToList();
        var skus = page.Select(sku).Distinct().ToList();
        var items = (await Items.RowsAsync(scope.Db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        return new([.. page.Select(r => row(r, items[sku(r)]))], rows.Count > take && place(page[^1]) is var end ? string.Create(CultureInfo.InvariantCulture, $"{end.At.UtcTicks}_{end.Id}") : null);
    }

    /// <summary>
    /// Limits movements to the items a word finds. For a few items their own movements are looked up. A word that finds
    /// thousands is on almost every document, so there it is faster to follow the time and keep what fits.
    /// </summary>
    private static async Task<IQueryable<Movement>> OnlyAskedAsync(TenantDb db, IQueryable<Movement> query, string find, int take, CancellationToken cancel)
    {
        const int few = 1000, step = 2000;
        var asked = await Items.Search(db, find).Select(s => s.Id).ToHashSetAsync(cancel);
        if (asked.Count <= few) return query.Where(m => asked.Contains(m.SkuId));
        var (found, at, id, more) = (new List<long>(), DateTimeOffset.MinValue, 0L, true);
        while (more && found.Count <= take)
        {
            var (from, after) = (at, id);
            var seen = await query.Where(m => m.Posting.PostedAt >= from && (m.Posting.PostedAt > from || m.Id > after)).OrderBy(m => m.Posting.PostedAt).ThenBy(m => m.Id).Select(m => new { m.Id, m.SkuId, m.Posting.PostedAt }).Take(step).ToListAsync(cancel);
            found.AddRange(seen.Where(m => asked.Contains(m.SkuId)).Select(m => m.Id));
            more = seen.Count == step;
            if (more) (at, id) = (seen[^1].PostedAt, seen[^1].Id);
        }
        return query.Where(m => found.Contains(m.Id));
    }
}
