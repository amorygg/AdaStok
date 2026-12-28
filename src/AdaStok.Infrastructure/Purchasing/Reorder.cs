using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Purchasing;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Purchasing;

public sealed record RuleView(decimal Minimum, decimal Target, Guid PackId, Guid? SupplierId);
public sealed record SpareStock(SiteView Site, decimal Spare, bool MayMove);

/// <summary>What someone already did about the shortage.</summary>
public sealed record DecisionView(AlertDecision Kind, string? Number, Guid? Id, string? Reason, string By, DateTimeOffset At);

/// <summary>
/// Inbound counts only what was confirmed and is due in time. NotCounted lists late or later deliveries, so nobody
/// wonders why they are missing. Suggestion is empty while there is enough.
/// </summary>
public sealed record ReorderRow(Guid RuleId, ItemRow Item, SiteView Site, decimal Available, IReadOnlyList<Incoming> Inbound, IReadOnlyList<Incoming> NotCounted, decimal Projected, decimal Minimum, decimal Target, PackView Pack,
    string? Supplier, DateOnly Horizon, Suggestion? Suggestion, IReadOnlyList<SpareStock> Elsewhere, DateTimeOffset? Since, DecisionView? Decision, bool MayOrder);
public sealed record ReorderList(IReadOnlyList<ReorderRow> Rows, int Hidden);

/// <summary>
/// Suggests what to buy or move, and never does it alone. Every suggestion shows the numbers behind it, and becomes a
/// draft that a person checks and sends.
/// </summary>
public sealed class Reorder(TenantGate gate, StockWork work)
{
    /// <summary>Used until the supplier's own delivery time is known.</summary>
    public const int UsualLeadDays = 7;
    private static readonly Needs ToPlan = new(Permissions.ManagePurchasing, Module: Modules.Reorder);

    public Task<Visit<ReorderList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<ReorderList>(caller, tenantId, ToPlan, async scope =>
        {
            var (rows, hidden) = await RowsAsync(scope, null, cancel);
            return new ReorderList([.. rows.OrderBy(r => r.Suggestion is null).ThenBy(r => r.Decision is not null).ThenBy(r => r.Item.Code, StringComparer.Ordinal).ThenBy(r => r.Site.Code, StringComparer.Ordinal)], hidden);
        }, cancel);

    /// <summary>Sets or changes the limits of one item at one site. An empty minimum and target switch them off.</summary>
    public Task<Visit<bool>> SetRuleAsync(Caller caller, Guid tenantId, Guid skuId, Guid siteId, string? minimum, string? target, Guid packId, Guid? supplierId, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, ToPlan with { Reach = Reach.Site, SiteId = siteId }, async scope =>
        {
            var db = scope.Db;
            var sku = await db.Skus.AsNoTracking().SingleOrDefaultAsync(s => s.Id == skuId, cancel);
            if (sku is null) return Error.NotFound;
            var rule = await db.ReorderRules.SingleOrDefaultAsync(r => r.SkuId == skuId && r.SiteId == siteId, cancel);
            if (string.IsNullOrWhiteSpace(minimum) && string.IsNullOrWhiteSpace(target))
            {
                if (rule is { Active: true })
                {
                    rule.Active = false;
                    scope.Audit("reorder.off", sku.Code);
                }
                return true;
            }
            if (Numbers.Parse(minimum, scope.Settings.Locale) is not { } low) return Error.Invalid("number_format", "Minimum") with { Names = [scope.Settings.Locale] };
            if (Numbers.Parse(target, scope.Settings.Locale) is not { } full) return Error.Invalid("number_format", "Target") with { Names = [scope.Settings.Locale] };
            if (!Units.Fits(low, sku.Scale)) return Error.Invalid("line_fraction", "Minimum");
            if (!Units.Fits(full, sku.Scale)) return Error.Invalid("line_fraction", "Target");
            if (full >= Units.Limit) return Error.Invalid("quantity_range", "Target");
            if (full == 0 || full < low) return Error.Invalid("reorder_target", "Target");
            if (!await db.Packs.AnyAsync(p => p.Id == packId && p.SkuId == skuId && p.RetiredAt == null, cancel)) return Error.Invalid("unit_unknown", "Pack");
            if (supplierId is not null && !await db.Suppliers.AnyAsync(s => s.Id == supplierId, cancel)) return Error.Invalid("supplier_required", "Supplier");
            if (rule is null) db.ReorderRules.Add(rule = new ReorderRule { TenantId = tenantId, Id = Guid.CreateVersion7(), SkuId = skuId, SiteId = siteId });
            (rule.Minimum, rule.Target, rule.PackId, rule.SupplierId, rule.Active) = (low, full, packId, supplierId, true);
            scope.Audit("reorder.set", sku.Code, ("limits", $"{Items.Exact(low)} > {Items.Exact(full)}"));
            return true;
        }, cancel);

    /// <summary>
    /// Puts the suggestion on a draft order for its supplier. Pressing it twice, or two buyers at once, leads to the
    /// same order with the item on it once.
    /// </summary>
    public Task<Visit<Guid>> OrderAsync(Caller caller, Guid tenantId, Guid ruleId, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToPlan, async scope =>
        {
            var (row, rule, alert, problem) = await OpenAlertAsync(scope, ruleId, cancel);
            if (problem is not null) return problem;
            if (!scope.Settings.Modules.Contains(Modules.Purchasing)) return new Error(ErrorKind.Forbidden, "module_off", Modules.Purchasing);
            if (!scope.Can(Permissions.ManagePurchasing, rule!.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ManagePurchasing);
            if (rule.SupplierId is not { } supplier) return Error.Conflict("reorder_supplier");
            if (row!.Decision is { Kind: AlertDecision.Order, Id: { } answered }) return answered;
            var draft = await scope.Db.PurchaseOrders.FromSql($"SELECT * FROM adastok.purchase_orders WHERE tenant_id = {tenantId} AND supplier_id = {supplier} AND site_id = {rule.SiteId} AND state = 'draft' AND sent_at IS NULL ORDER BY id LIMIT 1 FOR UPDATE").SingleOrDefaultAsync(cancel);
            draft ??= await Orders.NewAsync(scope, supplier, rule.SiteId, row.Horizon, null, cancel);
            if (!draft.Editors.Contains(scope.Member.Id)) draft.Editors = [.. draft.Editors, scope.Member.Id];
            var put = await Orders.PutAsync(scope, draft, row.Pack.Id, row.Suggestion!.Packs, cancel);
            if (!put.Ok) return put.Error!;
            draft.Version++;
            Decide(scope, alert!, AlertDecision.Order, order: draft.Id);
            scope.Audit("reorder.ordered", $"{row.Item.Code} {row.Site.Code}", ("by", draft.Number));
            return draft.Id;
        }, cancel);

    /// <summary>Opens a transfer from a site that has more than it needs. It moves what is missing, or as much as can be spared.</summary>
    public async Task<Visit<Guid>> MoveAsync(Caller caller, Guid tenantId, Guid ruleId, Guid fromSiteId, CancellationToken cancel = default)
    {
        var plan = await gate.RunAsync<(StartWork Form, Guid Pack, string Amount, Guid? Existing)>(caller, tenantId, ToPlan, async scope =>
        {
            var (row, rule, _, problem) = await OpenAlertAsync(scope, ruleId, cancel);
            if (problem is not null) return problem;
            if (row!.Decision is { Kind: AlertDecision.Transfer, Id: { } answered }) return (new StartWork(DocumentKind.Transfer, fromSiteId, null), default, "", answered);
            if (row.Elsewhere.SingleOrDefault(e => e.Site.Id == fromSiteId) is not { MayMove: true } from) return Error.Conflict("reorder_no_spare");
            var unit = await scope.Db.Packs.Where(p => p.SkuId == rule!.SkuId && p.IsBase).Select(p => p.Id).SingleAsync(cancel);
            var today = Ledger.Today(scope);
            return (new StartWork(DocumentKind.Transfer, fromSiteId, today, ToSiteId: rule!.SiteId, DueOn: today.AddDays(1)), unit, Numbers.Format(Math.Min(from.Spare, row.Target - row.Projected), scope.Settings.Locale), null);
        }, cancel);
        if (!plan.Result.Ok) return new(plan.Shell, plan.Result.Error!);
        if (plan.Result.Value.Existing is { } same) return new(plan.Shell, same);

        // The draft goes through the ordinary transfer steps, with their own checks of rights and stock.
        var draft = await work.StartAsync(caller, tenantId, plan.Result.Value.Form, cancel);
        if (!draft.Result.Ok) return new(draft.Shell, draft.Result.Error!);
        var id = draft.Result.Value.DocumentId;
        var line = await work.AddPackAsync(caller, tenantId, id, plan.Result.Value.Pack, cancel: cancel);
        if (!line.Result.Ok) return new(line.Shell, line.Result.Error!);
        await work.SetQuantitiesAsync(caller, tenantId, id, new Dictionary<Guid, string> { [line.Result.Value.LineId!.Value] = plan.Result.Value.Amount }, cancel);
        return await gate.RunAsync<Guid>(caller, tenantId, ToPlan, async scope =>
        {
            var (row, _, alert, problem) = await OpenAlertAsync(scope, ruleId, cancel);
            if (problem is not null) return id;
            Decide(scope, alert!, AlertDecision.Transfer, transfer: id);
            scope.Audit("reorder.moved", $"{row!.Item.Code} {row.Site.Code}", ("by", await scope.Db.Documents.Where(d => d.Id == id).Select(d => d.Number).SingleAsync(cancel)));
            return id;
        }, cancel);
    }

    public Task<Visit<bool>> WaitAsync(Caller caller, Guid tenantId, Guid ruleId, string? reason, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, ToPlan, async scope =>
        {
            var (row, _, alert, problem) = await OpenAlertAsync(scope, ruleId, cancel);
            if (problem is not null) return problem;
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("note_required", "WaitReason");
            Decide(scope, alert!, AlertDecision.Wait, reason: why);
            scope.Audit("reorder.wait", $"{row!.Item.Code} {row.Site.Code}", ("note", why));
            return true;
        }, cancel);

    /// <summary>Sites with items that are low and that nobody has decided about, for the list on Today.</summary>
    internal static async Task<IReadOnlyList<(SiteView Site, int Items)>> OpenSitesAsync(TenantScope scope, CancellationToken cancel) =>
        [.. (await RowsAsync(scope, null, cancel)).Rows.Where(r => r.Suggestion is not null && r.Decision is null).GroupBy(r => r.Site).Select(g => (g.Key, g.Count()))];

    private static void Decide(TenantScope scope, StockAlert alert, AlertDecision decision, Guid? order = null, Guid? transfer = null, string? reason = null) =>
        (alert.Decision, alert.OrderId, alert.TransferId, alert.Reason, alert.DecidedById, alert.DecidedAt) = (decision, order, transfer, reason, scope.Member.Id, scope.Now);

    /// <summary>The row and its open alert, locked, so two decisions about one shortage take turns.</summary>
    private static async Task<(ReorderRow? Row, ReorderRule? Rule, StockAlert? Alert, Error? Problem)> OpenAlertAsync(TenantScope scope, Guid ruleId, CancellationToken cancel)
    {
        var rule = await scope.Db.ReorderRules.FromSql($"SELECT * FROM adastok.reorder_rules WHERE tenant_id = {scope.TenantId} AND id = {ruleId} FOR UPDATE").SingleOrDefaultAsync(cancel);
        if (rule is null || !scope.Can(Permissions.ManagePurchasing, rule.SiteId)) return (null, null, null, Error.NotFound);
        var row = (await RowsAsync(scope, ruleId, cancel)).Rows.SingleOrDefault();
        if (row?.Suggestion is null) return (null, null, null, Error.Conflict("reorder_enough"));
        await scope.Db.SaveChangesAsync(cancel);
        return (row, rule, await scope.Db.StockAlerts.SingleAsync(a => a.SkuId == rule.SkuId && a.SiteId == rule.SiteId && a.ClearedAt == null, cancel), null);
    }

    /// <summary>
    /// Works every limit out from the current stock, reservations and confirmed deliveries, and brings the alerts in line
    /// with it. Because nothing is pushed to anyone, it is enough to do this whenever someone looks.
    /// </summary>
    private static async Task<(IReadOnlyList<ReorderRow> Rows, int Hidden)> RowsAsync(TenantScope scope, Guid? ruleId, CancellationToken cancel)
    {
        var db = scope.Db;
        var sites = await StockViews.SitesAsync(scope, Permissions.ManagePurchasing, cancel);
        var readable = await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel);
        var ids = sites.Select(s => s.Id).ToList();
        var rules = await db.ReorderRules.AsNoTracking().Include(r => r.Supplier).Where(r => r.Active && r.Sku.Active && ids.Contains(r.SiteId) && (ruleId == null || r.Id == ruleId)).ToListAsync(cancel);
        if (rules.Count == 0) return ([], 0);
        var skus = rules.Select(r => r.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var packs = await Items.PacksAsync(db, skus, cancel);
        var orders = scope.Settings.Modules.Contains(Modules.Purchasing) ? await Orders.OpenAsync(scope, null, cancel) : [];
        var transfers = scope.Settings.Modules.Contains(Modules.Transfers) ? await Transfers.OpenAsync(scope, null, cancel) : [];
        var stock = new Dictionary<Guid, Dictionary<Guid, Figures>>();
        foreach (var site in readable.UnionBy(sites, s => s.Id)) stock[site.Id] = await StockViews.AmountsAsync(scope, skus, site.Id, null, cancel);
        var targets = await db.ReorderRules.AsNoTracking().Where(r => r.Active && skus.Contains(r.SkuId)).ToDictionaryAsync(r => (r.SkuId, r.SiteId), r => r.Target, cancel);
        var alerts = await db.StockAlerts.Where(a => a.ClearedAt == null && ids.Contains(a.SiteId) && skus.Contains(a.SkuId)).ToDictionaryAsync(a => (a.SkuId, a.SiteId), cancel);
        var decisions = await DecisionsAsync(db, alerts.Values, cancel);
        var blind = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var site in readable) blind[site.Id] = await Counts.HiddenAsync(scope, site.Id, cancel);

        var today = Ledger.Today(scope);
        var (rows, hidden) = (new List<ReorderRow>(), 0);
        foreach (var rule in rules)
        {
            var site = sites.Single(s => s.Id == rule.SiteId);
            var horizon = today.AddDays(rule.Supplier?.LeadDays ?? UsualLeadDays);
            List<Incoming> coming =
            [
                .. orders.Where(o => o.Site.Id == site.Id).SelectMany(o => o.Lines.Where(l => l.SkuId == rule.SkuId).Select(l => new Incoming(o.Supplier, o.Id, o.Number, o.Due, o.Late, l.Left, IsOrder: true))),
                .. transfers.Where(t => t.To.Id == site.Id).SelectMany(t => t.OnTheWay.Where(i => i.Item.Id == rule.SkuId).Select(i => new Incoming(t.From.Name, t.Id, t.Number, t.Due, t.Late, i.Remaining))),
            ];
            // A late promise has already been broken once, so it does not count until someone confirms a new day.
            var counted = coming.Where(c => !c.Late && c.Due <= horizon).ToList();
            var available = stock[site.Id].GetValueOrDefault(rule.SkuId).Available;
            var projected = available + counted.Sum(c => c.Quantity);
            // A pack that is no longer bought would be refused on the order, so the counting unit stands in for it.
            var pack = packs[rule.SkuId].SingleOrDefault(p => p.Id == rule.PackId && p.RetiredAt is null) ?? packs[rule.SkuId].Single(p => p.IsBase);
            var suggestion = ReorderMath.Suggest(projected, rule.Minimum, rule.Target, pack.Factor);

            var alert = alerts.GetValueOrDefault((rule.SkuId, rule.SiteId));
            if (suggestion is null && alert is not null) alert.ClearedAt = scope.Now;
            else if (suggestion is not null && alert is null) db.StockAlerts.Add(alert = new StockAlert { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), SkuId = rule.SkuId, SiteId = rule.SiteId, Projected = projected, OpenedAt = scope.Now });
            else if (suggestion is not null && alert!.Projected != projected) alert.Projected = projected;

            if (blind.GetValueOrDefault(site.Id)?.Contains(rule.SkuId) == true) { hidden++; continue; }
            var spare = readable.Where(s => s.Id != site.Id && !blind[s.Id].Contains(rule.SkuId)).Select(s => new SpareStock(s, stock[s.Id].GetValueOrDefault(rule.SkuId).Available - targets.GetValueOrDefault((rule.SkuId, s.Id)), scope.Can(Permissions.Move, s.Id) && scope.Settings.Modules.Contains(Modules.Transfers)))
                .Where(e => e.Spare > 0).OrderByDescending(e => e.Spare).ToList();
            rows.Add(new(rule.Id, items[rule.SkuId], site, available, counted, [.. coming.Except(counted)], projected, rule.Minimum, rule.Target, pack, rule.Supplier?.Name, horizon, suggestion, suggestion is null ? [] : spare,
                suggestion is null ? null : alert!.OpenedAt, suggestion is null || alert is null ? null : decisions.GetValueOrDefault(alert.Id), scope.Settings.Modules.Contains(Modules.Purchasing)));
        }
        return (rows, hidden);
    }

    /// <summary>A decision counts while its order or transfer is still on its way to becoming a delivery. A cancelled one asks again.</summary>
    private static async Task<Dictionary<Guid, DecisionView>> DecisionsAsync(TenantDb db, IEnumerable<StockAlert> alerts, CancellationToken cancel)
    {
        var decided = alerts.Where(a => a.Decision is not null).ToList();
        if (decided.Count == 0) return [];
        var (orderIds, transferIds, people) = (decided.Select(a => a.OrderId).OfType<Guid>().ToList(), decided.Select(a => a.TransferId).OfType<Guid>().ToList(), decided.Select(a => a.DecidedById!.Value).Distinct().ToList());
        var orders = await db.PurchaseOrders.AsNoTracking().Where(o => orderIds.Contains(o.Id) && (o.State == OrderState.Draft || o.State == OrderState.Waiting || o.State == OrderState.Approved)
            && db.PurchaseLines.Any(l => l.OrderId == o.Id && !l.Removed && db.StockAlerts.Any(a => a.OrderId == o.Id && a.SkuId == l.SkuId))).ToDictionaryAsync(o => o.Id, o => o.Number, cancel);
        var transfers = await db.Documents.AsNoTracking().Where(d => transferIds.Contains(d.Id) && d.State == DocumentState.Draft).ToDictionaryAsync(d => d.Id, d => d.Number, cancel);
        var names = await db.Memberships.AsNoTracking().Where(m => people.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.DisplayName, cancel);
        var result = new Dictionary<Guid, DecisionView>();
        foreach (var a in decided)
        {
            var (id, number) = a.Decision switch
            {
                AlertDecision.Order => (a.OrderId, orders.GetValueOrDefault(a.OrderId!.Value)),
                AlertDecision.Transfer => (a.TransferId, transfers.GetValueOrDefault(a.TransferId!.Value)),
                _ => ((Guid?)null, null),
            };
            if (a.Decision != AlertDecision.Wait && number is null) continue;
            result[a.Id] = new(a.Decision!.Value, number, id, a.Reason, names[a.DecidedById!.Value], a.DecidedAt!.Value);
        }
        return result;
    }
}
