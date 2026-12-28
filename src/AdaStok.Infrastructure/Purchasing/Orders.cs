using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Purchasing;

public sealed record StartOrder(string? Supplier, Guid SiteId, DateOnly? ExpectedOn, string? Note);
public sealed record OrderRow(Guid Id, string Number, string Supplier, SiteView Site, OrderState State, DateOnly ExpectedOn, bool Late, int Items, bool Complete, bool Started);
public sealed record OrderList(IReadOnlyList<OrderRow> Open, IReadOnlyList<OrderRow> Closed, IReadOnlyList<SiteView> Sites, IReadOnlyList<string> Suppliers, bool MayBuy, DateOnly Today);

/// <summary>
/// All amounts are in the counting unit. Checking is here but not accepted yet, so it is neither due nor sellable.
/// Quantity = Accepted + Checking + ClosedShort + Due, always.
/// </summary>
public sealed record OrderLineView(Guid Id, ItemRow Item, PackView Pack, decimal? Entered, decimal? Quantity, decimal? Price, decimal Accepted, decimal Checking, decimal Refused, decimal ClosedShort, decimal Due);

/// <summary>Prices and Total are empty for anyone who may not see costs.</summary>
public sealed record OrderView(Guid Id, string Number, OrderState State, bool Complete, bool Late, Guid SupplierId, string Supplier, string? Contact, SiteView Site, DateOnly ExpectedOn, string? Note, string CreatedBy, DateTimeOffset CreatedAt,
    string? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? SentAt, string? Reason, int Version, string Currency, IReadOnlyList<OrderLineView> Lines, IReadOnlyList<RelatedDocument> Deliveries, decimal? Total,
    bool SeesCost, bool MayEdit, bool NeedsApproval, bool MayApprove, bool OwnWork, bool MayReceive, DateOnly Today);

internal sealed record OpenOrder(Guid Id, string Number, Guid SupplierId, string Supplier, SiteView Site, DateOnly Due, bool Late, IReadOnlyList<(Guid SkuId, decimal Left)> Lines);

/// <summary>
/// Purchase orders. They promise goods but never change stock. What was accepted, is being checked or is still due is
/// always worked out from the deliveries and the decisions about them.
/// </summary>
public sealed class Orders(TenantGate gate)
{
    private const int MostLines = 200;
    private static readonly Needs ToSee = new(Permissions.ReadStock, Module: Modules.Purchasing);
    private static readonly Needs ToBuy = new(Permissions.ManagePurchasing, Module: Modules.Purchasing);

    public Task<Visit<OrderList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<OrderList>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            var sites = (await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel)).Where(s => MaySee(scope, s.Id)).ToList();
            if (sites.Count == 0) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ManagePurchasing);
            var ids = sites.Select(s => s.Id).ToList();
            var orders = await db.PurchaseOrders.AsNoTracking().Include(o => o.Supplier).Include(o => o.Site).Where(o => ids.Contains(o.SiteId)).OrderByDescending(o => o.CreatedAt).Take(200).ToListAsync(cancel);
            var progress = await ProgressAsync(db, [.. orders.Select(o => o.Id)], cancel);
            var lines = (await db.PurchaseLines.AsNoTracking().Where(l => orders.Select(o => o.Id).Contains(l.OrderId) && !l.Removed).ToListAsync(cancel)).ToLookup(l => l.OrderId);
            var today = Ledger.Today(scope);
            OrderRow Row(PurchaseOrder o)
            {
                var due = lines[o.Id].Sum(l => progress.GetValueOrDefault(l.Id).DueOf(l));
                return new(o.Id, o.Number, o.Supplier.Name, View(o.Site), o.State, o.ExpectedOn, o.State == OrderState.Sent && due > 0 && o.ExpectedOn < today, lines[o.Id].Count(), o.State == OrderState.Sent && due == 0, lines[o.Id].Any(l => progress.GetValueOrDefault(l.Id).Accepted > 0));
            }
            var rows = orders.Select(Row).ToList();
            var suppliers = await db.Suppliers.AsNoTracking().OrderBy(s => s.NameKey).Select(s => s.Name).Take(200).ToListAsync(cancel);
            var buying = sites.Where(s => scope.Can(Permissions.ManagePurchasing, s.Id)).ToList();
            return new OrderList([.. rows.Where(r => r.State != OrderState.Cancelled && !r.Complete).OrderBy(r => r.ExpectedOn)], [.. rows.Where(r => r.State == OrderState.Cancelled || r.Complete).Take(20)], buying, suppliers, buying.Count > 0, today);
        }, cancel);

    public Task<Visit<OrderView>> GetAsync(Caller caller, Guid tenantId, Guid orderId, CancellationToken cancel = default) =>
        gate.RunAsync<OrderView>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            var order = await db.PurchaseOrders.AsNoTracking().Include(o => o.Supplier).Include(o => o.Site).Include(o => o.CreatedBy).Include(o => o.ApprovedBy).SingleOrDefaultAsync(o => o.Id == orderId, cancel);
            if (order is null || !MaySee(scope, order.SiteId)) return Error.NotFound;
            var progress = await ProgressAsync(db, [orderId], cancel);
            var lines = await db.PurchaseLines.AsNoTracking().Where(l => l.OrderId == orderId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            var skus = lines.Select(l => l.SkuId).ToList();
            var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            var packs = await Items.PacksAsync(db, skus, cancel);
            var cost = scope.Can(Permissions.ReadCost, order.SiteId);
            var views = lines.Select(l => (Line: l, Got: progress.GetValueOrDefault(l.Id))).Select(x => new OrderLineView(x.Line.Id, items[x.Line.SkuId], packs[x.Line.SkuId].Single(p => p.Id == x.Line.PackId), x.Line.Entered, x.Line.Quantity, cost ? x.Line.Price : null,
                x.Got.Accepted, x.Got.Checking, x.Got.Refused, x.Line.ClosedShort, x.Got.DueOf(x.Line))).ToList();
            var (sent, due) = (order.State == OrderState.Sent, views.Sum(l => l.Due));
            var own = order.Editors.Contains(scope.Member.Id);
            var deliveries = (await db.Documents.AsNoTracking().Where(d => d.OrderId == orderId && d.State != DocumentState.Void).OrderBy(d => d.CreatedAt)
                .Select(d => new RelatedDocument(new(d.Id, d.Kind, d.Number), d.State, db.Postings.Any(p => db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == d.Id)), d.CreatedAt, d.CreatedBy.DisplayName, d.SlipNo, d.SiteId, true)).ToListAsync(cancel));
            return new OrderView(order.Id, order.Number, order.State, sent && due == 0, sent && due > 0 && order.ExpectedOn < Ledger.Today(scope), order.SupplierId, order.Supplier.Name, order.Supplier.Contact, View(order.Site), order.ExpectedOn, order.Note, order.CreatedBy.DisplayName, order.CreatedAt,
                order.ApprovedBy?.DisplayName, order.ApprovedAt, order.SentAt, order.Reason, order.Version, scope.Settings.Currency, views, deliveries, cost && lines.Count > 0 && lines.All(l => l.Price is not null && l.Entered is not null) ? lines.Sum(l => l.Price * l.Entered) : null,
                cost, scope.Can(Permissions.ManagePurchasing, order.SiteId), scope.Settings.SeparateReviewer, order.State == OrderState.Waiting && scope.Can(Permissions.ApproveAdjustment, order.SiteId) && !(own && scope.Settings.SeparateReviewer), own,
                sent && due > 0 && scope.Can(Permissions.Receive, order.SiteId), Ledger.Today(scope));
        }, cancel);

    public Task<Visit<Guid>> StartAsync(Caller caller, Guid tenantId, StartOrder form, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToBuy with { Reach = Reach.Site, SiteId = form.SiteId }, async scope =>
        {
            var (name, note, today) = (Variants.Clean(form.Supplier), Variants.Clean(form.Note), Ledger.Today(scope));
            if (name.Length is 0 or > 100) return Error.Invalid("supplier_required", "Supplier");
            if (note.Length > 300) return Error.Invalid("note_long", "Note");
            if (form.ExpectedOn is not { } day || day < today || day > today.AddDays(365)) return Error.Invalid("order_date", "ExpectedOn");
            var supplier = await Suppliers.FindOrAddAsync(scope, name, cancel);
            return (await NewAsync(scope, supplier.Id, form.SiteId, day, note.Length > 0 ? note : null, cancel)).Id;
        }, cancel);

    /// <summary>Finds what a code means and puts it on the order. Several packs stop for a choice, as when receiving.</summary>
    public Task<Visit<ScanResult>> ScanAsync(Caller caller, Guid tenantId, Guid orderId, string? text, CancellationToken cancel = default) =>
        EditAsync<ScanResult>(caller, tenantId, orderId, async (scope, order) =>
        {
            text = text?.Trim() ?? "";
            if (text.Length == 0) return new ScanResult(ScanOutcome.Unknown, null, "", [], []);
            var exact = await Items.ResolveAsync(scope.Db, text, cancel);
            if (exact is [{ Pack.IsBase: true } named] && !named.Pack.Codes.Any(c => c.Code == text))
            {
                var packs = (await Items.PacksAsync(scope.Db, [named.Item.Id], cancel))[named.Item.Id].Where(p => p.RetiredAt is null).ToList();
                if (packs.Count > 1) return new ScanResult(ScanOutcome.Choose, null, text, [.. packs.Select(p => new Match(named.Item, p))], []);
            }
            if (exact is [var only]) return await PutAsync(scope, order, only.Pack.Id, null, cancel);
            if (exact.Count > 1) return new ScanResult(ScanOutcome.Choose, null, text, exact, []);
            var rows = await Items.RowsAsync(Items.Search(scope.Db, text).Where(s => s.Active).OrderBy(s => s.CodeKey).Take(8), cancel);
            var all = await Items.PacksAsync(scope.Db, [.. rows.Select(r => r.Id)], cancel);
            return new ScanResult(ScanOutcome.Unknown, null, text, [], [.. rows.SelectMany(r => all[r.Id].Where(p => p.RetiredAt is null).Select(p => new Match(r, p)))]);
        }, cancel);

    public Task<Visit<ScanResult>> AddPackAsync(Caller caller, Guid tenantId, Guid orderId, Guid packId, CancellationToken cancel = default) =>
        EditAsync<ScanResult>(caller, tenantId, orderId, (scope, order) => PutAsync(scope, order, packId, null, cancel), cancel);

    /// <summary>Saves all typed amounts and prices, or none of them.</summary>
    public Task<Visit<bool>> SetLinesAsync(Caller caller, Guid tenantId, Guid orderId, IReadOnlyDictionary<Guid, string> amounts, IReadOnlyDictionary<Guid, string> prices, Guid? remove = null, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, orderId, async (scope, order) =>
        {
            var lines = await scope.Db.PurchaseLines.Include(l => l.Sku).Include(l => l.Pack).Where(l => l.OrderId == orderId && !l.Removed).ToListAsync(cancel);
            var progress = await ProgressAsync(scope.Db, [orderId], cancel);
            foreach (var line in lines)
            {
                if (line.Id == remove)
                {
                    if (progress.GetValueOrDefault(line.Id).Here > 0) return Error.Conflict("below_received", names: [line.Sku.Code]);
                    line.Removed = true;
                    continue;
                }
                if (amounts.TryGetValue(line.Id, out var typed))
                {
                    var text = typed.Trim();
                    if (text.Length == 0) (line.Entered, line.Quantity) = (null, null);
                    else
                    {
                        if (await StockWork.IsCodeAsync(scope.Db, text, cancel)) return Error.Invalid("quantity_is_code", $"q-{line.Id}") with { Names = [text] };
                        if (Numbers.Parse(text, scope.Settings.Locale) is not { } entered) return Error.Invalid("number_format", $"q-{line.Id}") with { Names = [scope.Settings.Locale] };
                        var converted = PackMath.ToBase(entered, line.Factor, line.Pack.EntryScale, line.Sku.Scale);
                        if (!converted.Ok) return Error.Invalid(converted.Error!.Code == "quantity_fraction" ? "line_fraction" : "quantity_range", $"q-{line.Id}");
                        (line.Entered, line.Quantity) = (entered, converted.Value);
                    }
                    if ((line.Quantity ?? 0) < progress.GetValueOrDefault(line.Id).Here + line.ClosedShort) return Error.Conflict("below_received", $"q-{line.Id}", [line.Sku.Code]);
                }
                if (scope.Can(Permissions.ReadCost, order.SiteId) && prices.TryGetValue(line.Id, out var price))
                {
                    if (price.Trim().Length == 0) { line.Price = null; continue; }
                    if (Numbers.Parse(price, scope.Settings.Locale) is not { } money) return Error.Invalid("number_format", $"p-{line.Id}") with { Names = [scope.Settings.Locale] };
                    if (!Units.Fits(money, 4) || money >= Units.Limit) return Error.Invalid("price_range", $"p-{line.Id}");
                    line.Price = money;
                }
            }
            return true;
        }, cancel);

    /// <summary>Hands the order to someone else for approval. Used only where the business requires a second person.</summary>
    public Task<Visit<bool>> SubmitAsync(Caller caller, Guid tenantId, Guid orderId, int version, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ManagePurchasing, async (scope, order) =>
        {
            if (order.State != OrderState.Draft || order.Version != version) return Error.Conflict("order_changed");
            if (await CheckAsync(scope, order, cancel) is { } problem) return problem;
            (order.State, order.Reason) = (OrderState.Waiting, null);
            scope.Audit("order.submitted", order.Number);
            return true;
        }, cancel);

    /// <summary>The version must be the one that was read, and nobody approves what they wrote themselves.</summary>
    public Task<Visit<bool>> ApproveAsync(Caller caller, Guid tenantId, Guid orderId, int version, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ApproveAdjustment, (scope, order) =>
        {
            if (order.State != OrderState.Waiting || order.Version != version) return Result(Error.Conflict("order_changed"));
            if (scope.Settings.SeparateReviewer && order.Editors.Contains(scope.Member.Id)) return Result(Error.Conflict("other_person_decides"));
            (order.State, order.ApprovedById, order.ApprovedAt, order.Editors) = (OrderState.Approved, scope.Member.Id, scope.Now, []);
            scope.Audit("order.approved", order.Number, ("version", $"{version}"));
            return Result(true);
        }, cancel);

    public Task<Visit<bool>> RejectAsync(Caller caller, Guid tenantId, Guid orderId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ApproveAdjustment, (scope, order) =>
        {
            if (order.State != OrderState.Waiting) return Result(Error.Conflict("order_changed"));
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Result(Error.Invalid("note_required", "RejectReason"));
            (order.State, order.Reason) = (OrderState.Draft, why);
            scope.Audit("order.rejected", order.Number, ("note", why));
            return Result(true);
        }, cancel);

    /// <summary>Records that the supplier has the order. From now on deliveries can be booked on it.</summary>
    public Task<Visit<bool>> SendAsync(Caller caller, Guid tenantId, Guid orderId, int version, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ManagePurchasing, async (scope, order) =>
        {
            if (order.Version != version) return Error.Conflict("order_changed");
            if (order.State != OrderState.Approved && (order.State != OrderState.Draft || scope.Settings.SeparateReviewer)) return Error.Conflict(order.State == OrderState.Draft ? "order_needs_approval" : "order_changed");
            if (await CheckAsync(scope, order, cancel) is { } problem) return problem;
            (order.State, order.SentAt, order.Reason) = (OrderState.Sent, scope.Now, null);
            scope.Audit("order.sent", order.Number);
            return true;
        }, cancel);

    /// <summary>Opens the order for changes. Deliveries stop until it is approved and sent again, and earlier ones still count.</summary>
    public Task<Visit<bool>> ReviseAsync(Caller caller, Guid tenantId, Guid orderId, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ManagePurchasing, (scope, order) =>
        {
            if (order.State is OrderState.Draft) return Result(true);
            if (order.State is OrderState.Cancelled) return Result(Error.Conflict("order_changed"));
            (order.State, order.ApprovedById, order.ApprovedAt, order.Editors) = (OrderState.Draft, null, null, [.. order.Editors.Append(scope.Member.Id).Distinct()]);
            scope.Audit("order.revised", order.Number);
            return Result(true);
        }, cancel);

    /// <summary>The supplier named another day. That changes no goods, so it needs no approval.</summary>
    public Task<Visit<bool>> RescheduleAsync(Caller caller, Guid tenantId, Guid orderId, DateOnly? expectedOn, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ManagePurchasing, (scope, order) =>
        {
            var today = Ledger.Today(scope);
            if (order.State == OrderState.Cancelled) return Result(Error.Conflict("order_changed"));
            if (expectedOn is not { } day || day < today || day > today.AddDays(365)) return Result(Error.Invalid("order_date", "ExpectedOn"));
            if (day != order.ExpectedOn) scope.Audit("order.rescheduled", order.Number, ("until", $"{order.ExpectedOn:yyyy-MM-dd} > {day:yyyy-MM-dd}"));
            order.ExpectedOn = day;
            return Result(true);
        }, cancel);

    public Task<Visit<bool>> CancelAsync(Caller caller, Guid tenantId, Guid orderId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ManagePurchasing, async (scope, order) =>
        {
            if (order.State == OrderState.Cancelled) return true;
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("note_required", "OrderReason");
            var used = await scope.Db.Documents.Where(d => d.OrderId == orderId && (d.State == DocumentState.Draft || Sources.Standing(scope.Db).Any(l => l.DocumentId == d.Id))).OrderBy(d => d.Number).Select(d => d.Number).Take(5).ToListAsync(cancel);
            if (used.Count > 0) return Error.Conflict("order_has_deliveries", names: used);
            (order.State, order.Reason) = (OrderState.Cancelled, why);
            scope.Audit("order.cancelled", order.Number, ("note", why));
            return true;
        }, cancel);

    /// <summary>
    /// Stops waiting for some of an item. Only what is still due can be closed, so a piece can be closed short or
    /// replaced by the supplier, never both.
    /// </summary>
    public Task<Visit<bool>> CloseShortAsync(Caller caller, Guid tenantId, Guid orderId, Guid lineId, string? amount, string? reason, Guid commandKey, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, orderId, Permissions.ManagePurchasing, async (scope, order) =>
        {
            var why = Variants.Clean(reason);
            var fingerprint = Ledger.Fingerprint("close-short", lineId, amount?.Trim(), why);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is not null) return true;
            if (order.State != OrderState.Sent) return Error.Conflict("order_not_sent", names: [order.Number]);
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "ShortReason");
            var line = await scope.Db.PurchaseLines.Include(l => l.Sku).SingleOrDefaultAsync(l => l.Id == lineId && l.OrderId == orderId && !l.Removed, cancel);
            if (line is null) return Error.NotFound;
            if (Numbers.Parse(amount, scope.Settings.Locale) is not { } units || units == 0) return Error.Invalid("number_format", "Short") with { Names = [scope.Settings.Locale] };
            if (!Units.Fits(units, line.Sku.Scale)) return Error.Invalid("line_fraction", "Short");
            if (units > (await ProgressAsync(scope.Db, [orderId], cancel)).GetValueOrDefault(line.Id).DueOf(line)) return Error.Conflict("more_than_left", "Short", [line.Sku.Code]);
            line.ClosedShort += units;
            Ledger.Remember(scope, commandKey, fingerprint, lineId);
            scope.Audit("order.closed_short", order.Number, ("item", line.Sku.Code), ("amount", Items.Exact(units)), ("note", why));
            return true;
        }, cancel);

    // ---- used by receiving, reordering and the stock pages

    internal static Task<PurchaseOrder?> LockAsync(TenantScope scope, Guid orderId, CancellationToken cancel) =>
        scope.Db.PurchaseOrders.FromSql($"SELECT * FROM adastok.purchase_orders WHERE tenant_id = {scope.TenantId} AND id = {orderId} FOR UPDATE").SingleOrDefaultAsync(cancel);

    /// <summary>Every item of the order with what may still be booked on it, which is zero for a finished item.</summary>
    internal static async Task<IReadOnlyList<SourceLine>> DueAsync(TenantDb db, Guid orderId, Guid placeId, CancellationToken cancel)
    {
        var progress = await ProgressAsync(db, [orderId], cancel);
        return [.. (await db.PurchaseLines.AsNoTracking().Where(l => l.OrderId == orderId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel)).Select(l => new SourceLine(l.SkuId, progress.GetValueOrDefault(l.Id).DueOf(l), placeId, OrderLineId: l.Id))];
    }

    /// <summary>Sent orders that still expect something, the earliest first.</summary>
    internal static async Task<IReadOnlyList<OpenOrder>> OpenAsync(TenantScope scope, Guid? skuId, CancellationToken cancel)
    {
        var db = scope.Db;
        var lines = await db.PurchaseLines.AsNoTracking().Include(l => l.Order.Supplier).Include(l => l.Order.Site).Where(l => l.Order.State == OrderState.Sent && !l.Removed && (skuId == null || l.SkuId == skuId)).OrderBy(l => l.Order.ExpectedOn).ThenBy(l => l.Order.Number).ToListAsync(cancel);
        var progress = await ProgressAsync(db, [.. lines.Select(l => l.OrderId).Distinct()], cancel);
        var today = Ledger.Today(scope);
        return [.. lines.Select(l => (Line: l, Left: progress.GetValueOrDefault(l.Id).DueOf(l))).Where(l => l.Left > 0).GroupBy(l => l.Line.OrderId).Select(g => g.First().Line.Order is var o
            ? new OpenOrder(o.Id, o.Number, o.SupplierId, o.Supplier.Name, View(o.Site), o.ExpectedOn, o.ExpectedOn < today, [.. g.Select(l => (l.Line.SkuId, l.Left))]) : null!)];
    }

    internal static async Task<PurchaseOrder> NewAsync(TenantScope scope, Guid supplierId, Guid siteId, DateOnly expectedOn, string? note, CancellationToken cancel)
    {
        var order = new PurchaseOrder
        {
            TenantId = scope.TenantId, Id = Guid.CreateVersion7(), Number = await Ledger.NextOrderNumberAsync(scope, cancel), SupplierId = supplierId, SiteId = siteId, ExpectedOn = expectedOn, Note = note,
            CreatedById = scope.Member.Id, CreatedAt = scope.Now, Editors = [scope.Member.Id],
        };
        scope.Db.PurchaseOrders.Add(order);
        scope.Audit("order.started", order.Number);
        return order;
    }

    internal static async Task<Outcome<ScanResult>> PutAsync(TenantScope scope, PurchaseOrder order, Guid packId, decimal? entered, CancellationToken cancel)
    {
        var pack = await scope.Db.Packs.AsNoTracking().Include(p => p.Sku).SingleOrDefaultAsync(p => p.Id == packId, cancel);
        if (pack is null) return Error.NotFound;
        if (!pack.Sku.Active) return Error.Conflict("item_not_received", names: [pack.Sku.Code]);
        if (pack.RetiredAt is not null) return Error.Conflict("pack_not_bought", names: [$"{pack.Sku.Code} {pack.Label}"]);
        var lines = await scope.Db.PurchaseLines.Where(l => l.OrderId == order.Id).ToListAsync(cancel);
        if (lines.SingleOrDefault(l => l.SkuId == pack.SkuId && !l.Removed) is { } there)
        {
            if (entered is not null) (there.Entered, there.Quantity) = there.PackId == packId ? ((there.Entered ?? 0) + entered, ((there.Entered ?? 0) + entered) * there.Factor) : (there.Entered, there.Quantity);
            return new ScanResult(ScanOutcome.AlreadyThere, there.Id, "", [], []);
        }
        if (lines.Count >= MostLines) return Error.Conflict("work_full");
        // The last agreed price saves typing. The buyer still sees it on the order and can change it.
        var price = await scope.Db.PurchaseLines.Where(l => l.PackId == packId && l.Price != null && l.Order.SupplierId == order.SupplierId && l.OrderId != order.Id).OrderByDescending(l => l.Order.CreatedAt).Select(l => l.Price).FirstOrDefaultAsync(cancel);
        var line = new PurchaseLine { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), OrderId = order.Id, LineNo = lines.Select(l => l.LineNo).DefaultIfEmpty(0).Max() + 1, SkuId = pack.SkuId, PackId = packId, Factor = pack.Factor, Entered = entered, Quantity = entered * pack.Factor, Price = price };
        scope.Db.PurchaseLines.Add(line);
        return new ScanResult(ScanOutcome.Added, line.Id, "", [], []);
    }

    /// <summary>What became of the goods of each order line, from every document that still stands.</summary>
    internal readonly record struct Progress(decimal Accepted, decimal Checking, decimal Refused)
    {
        public decimal Here => Accepted + Checking;
        public decimal DueOf(PurchaseLine line) => Math.Max(0, (line.Quantity ?? 0) - Here - line.ClosedShort);
    }

    internal static async Task<Dictionary<Guid, Progress>> ProgressAsync(TenantDb db, IReadOnlyCollection<Guid> orderIds, CancellationToken cancel)
    {
        if (orderIds.Count == 0) return [];
        var sums = await Sources.Standing(db).Where(l => l.OrderLineId != null && db.PurchaseLines.Any(p => p.Id == l.OrderLineId && orderIds.Contains(p.OrderId)))
            .GroupBy(l => new { l.OrderLineId, l.Document.Kind, l.Condition }).Select(g => new { Line = g.Key.OrderLineId!.Value, g.Key.Kind, g.Key.Condition, Sum = g.Sum(l => l.Quantity ?? 0) }).ToListAsync(cancel);
        return sums.GroupBy(s => s.Line).ToDictionary(g => g.Key, g =>
        {
            decimal Of(DocumentKind kind, Condition condition = Condition.Good) => g.Where(s => s.Kind == kind && s.Condition == condition).Sum(s => s.Sum);
            var aside = Of(DocumentKind.Move);
            return new Progress(Of(DocumentKind.Receipt) + Of(DocumentKind.Restock) - aside,
                Of(DocumentKind.Receipt, Condition.Damaged) + aside - Of(DocumentKind.Restock) - Of(DocumentKind.SupplierReturn) - Of(DocumentKind.WriteOff), Of(DocumentKind.Receipt, Condition.Refused));
        });
    }

    internal static bool MaySee(TenantScope scope, Guid siteId) =>
        scope.Can(Permissions.ManagePurchasing, siteId) || scope.Can(Permissions.Receive, siteId) || scope.Can(Permissions.ApproveAdjustment, siteId);

    private static async Task<Error?> CheckAsync(TenantScope scope, PurchaseOrder order, CancellationToken cancel)
    {
        var lines = await scope.Db.PurchaseLines.AsNoTracking().Where(l => l.OrderId == order.Id && !l.Removed).ToListAsync(cancel);
        if (lines.Count == 0) return Error.Conflict("order_empty");
        return lines.Any(l => l.Quantity is null or 0) ? Error.Conflict("order_blank") : null;
    }

    private Task<Visit<T>> EditAsync<T>(Caller caller, Guid tenantId, Guid orderId, Func<TenantScope, PurchaseOrder, Task<Outcome<T>>> work, CancellationToken cancel) =>
        ChangeAsync<T>(caller, tenantId, orderId, Permissions.ManagePurchasing, async (scope, order) =>
        {
            if (order.State != OrderState.Draft) return Error.Conflict("order_changed");
            if (!order.Editors.Contains(scope.Member.Id)) order.Editors = [.. order.Editors, scope.Member.Id];
            return await work(scope, order);
        }, cancel);

    private Task<Visit<T>> ChangeAsync<T>(Caller caller, Guid tenantId, Guid orderId, string permission, Func<TenantScope, PurchaseOrder, Task<Outcome<T>>> work, CancellationToken cancel) =>
        gate.RunAsync<T>(caller, tenantId, ToSee, async scope =>
        {
            var order = await LockAsync(scope, orderId, cancel);
            if (order is null || !MaySee(scope, order.SiteId)) return Error.NotFound;
            if (!scope.Can(permission, order.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", permission);
            var outcome = await work(scope, order);
            if (outcome.Ok) order.Version++;
            return outcome;
        }, cancel);

    private static Task<Outcome<bool>> Result(Outcome<bool> outcome) => Task.FromResult(outcome);
    private static SiteView View(Site site) => new(site.Id, site.Code, site.Name, site.Active);
}
