using AdaStok.Core.Access;
using AdaStok.Core.Purchasing;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Tests;

public sealed class ReorderTests(TestDatabase db)
{
    [Theory]
    [InlineData(22, 25, 60, 12, 4, 70, 10)]
    [InlineData(24, 25, 60, 12, 3, 60, 0)]
    [InlineData(0, 1, 1, 1, 1, 1, 0)]
    public void Whole_packs_reach_the_target_and_the_extra_is_shown(int projected, int minimum, int target, int pack, int packs, int result, int extra) =>
        Assert.Equal(new Suggestion(packs, packs * pack, result, extra), ReorderMath.Suggest(projected, minimum, target, pack));

    [Theory]
    [InlineData(25, 25, 60)]
    [InlineData(100, 25, 60)]
    [InlineData(0, 0, 5)]
    public void Nothing_is_suggested_while_the_minimum_is_reached(int projected, int minimum, int target) => Assert.Null(ReorderMath.Suggest(projected, minimum, target, 12));

    [Fact]
    public async Task Seventeen_available_and_five_confirmed_make_four_boxes()
    {
        var shop = await ShopAsync(20);
        await shop.TurnOnAsync(Modules.Reservations);
        var hold = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, DueOn: Shop.Today.AddDays(5)), null, ("AA-01", 1, "3"));
        Assert.Null((await shop.ConfirmAsync(hold)).Error);
        var supplier = await RuleAsync(shop, "25", "60");
        await SentAsync(shop, "5", Shop.Today.AddDays(2));
        var row = await RowAsync(shop);
        Assert.Equal((17m, 22m, new Suggestion(4, 48, 70, 10), "Toko Sumber"), (row.Available, row.Projected, row.Suggestion, row.Supplier));
        Assert.Equal("PO-0001", Assert.Single(row.Inbound).Number);
        Assert.Contains((await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Work, w => w is { Kind: WorkKind.LowStock, Detail: "1" });

        // Pressed twice and by two buyers at once, it is on one draft order once.
        var gita = await db.JoinAsync(shop.Owner, shop.Id, "Gita", Roles.Buyer);
        var orders = await Task.WhenAll(new[] { shop.Owner, gita, shop.Owner }.Select(p => db.Reorder.OrderAsync(p.Caller, shop.Id, row.RuleId)));
        var order = Assert.Single(orders.Select(o => o.Result.Value).Distinct());
        var view = (await db.Orders.GetAsync(shop.Owner.Caller, shop.Id, order)).Result.Value;
        Assert.Equal((OrderState.Draft, 4m, 48m, supplier), (view.State, Assert.Single(view.Lines).Entered, view.Lines[0].Quantity, view.SupplierId));
        // A draft promises nothing yet, so the shortage stays, with its answer beside it.
        var decided = await RowAsync(shop);
        Assert.Equal((22m, AlertDecision.Order, "PO-0002"), (decided.Projected, decided.Decision!.Kind, decided.Decision.Number));
        Assert.DoesNotContain((await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Work, w => w.Kind == WorkKind.LowStock);

        await OkAsync(db.Orders.SendAsync(shop.Owner.Caller, shop.Id, order, view.Version));
        var sent = await RowAsync(shop);
        Assert.Equal((70m, null, null), (sent.Projected, sent.Suggestion, sent.Since));
        Expect.Fails(await db.Reorder.OrderAsync(shop.Owner.Caller, shop.Id, row.RuleId), "reorder_enough");
    }

    [Fact]
    public async Task Late_and_distant_deliveries_do_not_count_until_they_are_confirmed_again()
    {
        var shop = await ShopAsync(5);
        await RuleAsync(shop, "25", "60", leadDays: "3");
        var (soon, far) = (await SentAsync(shop, "30", Shop.Today.AddDays(1)), await SentAsync(shop, "40", Shop.Today.AddDays(9)));
        Assert.Equal((35m, null), (await RowAsync(shop)) is var r ? (r.Projected, r.Suggestion) : default);
        using (db.Clock.AheadBy(TimeSpan.FromDays(2)))
        {
            var row = await RowAsync(shop);
            Assert.Equal((5m, 5m), (row.Projected, row.Suggestion!.Packs));
            Assert.Equal([("PO-0001", true), ("PO-0002", false)], row.NotCounted.Select(n => (n.Number, n.Late)).Order());
            await OkAsync(db.Orders.RescheduleAsync(shop.Owner.Caller, shop.Id, soon, Shop.Today.AddDays(4)));
            Assert.Equal(35m, (await RowAsync(shop)).Projected);
        }
        Assert.NotEqual(soon, far);
    }

    [Fact]
    public async Task Three_shelves_lead_to_one_suggestion_and_goods_that_cannot_be_sold_do_not_count()
    {
        var shop = await ShopAsync(24);
        var places = new List<Guid>();
        foreach (var code in new[] { "RAK-2", "RAK-3" }) places.Add((await db.Places.AddAsync(shop.Owner.Caller, shop.Id, shop.Site, code, code)).Result.Value);
        foreach (var place in places) Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, ToPlaceId: place), null, ("AA-01", 1, "8")))).Error);
        Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, Note: "Rusak", Aside: true), null, ("AA-01", 1, "2")))).Error);
        await RuleAsync(shop, "25", "60");
        var row = await RowAsync(shop);
        Assert.Equal((22m, 4m), (row.Available, row.Suggestion!.Packs));
    }

    [Fact]
    public async Task One_alert_stays_open_closes_by_itself_and_a_new_shortage_opens_a_new_one()
    {
        var shop = await ShopAsync(10);
        await RuleAsync(shop, "25", "60");
        var first = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RowAsync(shop)));
        // The one who opened it still holds the exact time. The database keeps microseconds.
        Assert.Single(first.Select(r => r.Since!.Value.ToUnixTimeMilliseconds()).Distinct());
        await shop.IssueAsync(null, ("AA-01", 1, "4"));
        Expect.Fails(await db.Reorder.WaitAsync(shop.Owner.Caller, shop.Id, first[0].RuleId, " "), "note_required");
        await OkAsync(db.Reorder.WaitAsync(shop.Owner.Caller, shop.Id, first[0].RuleId, "Musim sepi"));
        var waiting = await RowAsync(shop);
        Assert.Equal((first[0].Since!.Value.ToUnixTimeMilliseconds(), "Musim sepi", 6m), (waiting.Since!.Value.ToUnixTimeMilliseconds(), waiting.Decision!.Reason, waiting.Projected));

        await ReceiveAsync(shop, "50");
        Assert.Null((await RowAsync(shop)).Since);
        await shop.IssueAsync(null, ("AA-01", 1, "40"));
        var again = await RowAsync(shop);
        Assert.Null(again.Decision);
        Assert.True(again.Since > waiting.Since);
        Assert.Equal((2, 1), (await db.Gate.RunAsync<(int, int)>(shop.Owner.Caller, shop.Id, Needs.Membership, async scope => (await scope.Db.StockAlerts.CountAsync(), await scope.Db.StockAlerts.CountAsync(a => a.ClearedAt == null)))).Result.Value);
    }

    [Fact]
    public async Task Surplus_at_another_site_is_offered_before_buying()
    {
        var shop = await ShopAsync(100);
        await shop.TurnOnAsync(Modules.Transfers);
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        await RuleAsync(shop, "20", "70");
        await RuleAsync(shop, "25", "60", at: bandung);
        var row = (await RowsAsync(shop)).Single(r => r.Site.Id == bandung);
        // Jakarta keeps its own target of seventy.
        Assert.Equal(("JKT", 30m, true), Assert.Single(row.Elsewhere) is var e ? (e.Site.Code, e.Spare, e.MayMove) : default);
        var moves = new[] { await db.Reorder.MoveAsync(shop.Owner.Caller, shop.Id, row.RuleId, shop.Site), await db.Reorder.MoveAsync(shop.Owner.Caller, shop.Id, row.RuleId, shop.Site) };
        var draft = Assert.Single(moves.Select(m => m.Result.Value).Distinct());
        Assert.Equal((DocumentKind.Transfer, 30m), (await shop.DraftViewAsync(draft)) is var d ? (d.Kind, d.Lines[0].Quantity) : default);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        // The truck counts once, and thirty is enough for now.
        Assert.Equal((30m, null), (await RowsAsync(shop)).Single(r => r.Site.Id == bandung) is var after ? (after.Projected, after.Suggestion) : default);
        Assert.Equal(70m, (await RowsAsync(shop)).Single(r => r.Site.Id == shop.Site).Projected);
        Expect.Fails(await db.Reorder.MoveAsync(shop.Owner.Caller, shop.Id, row.RuleId, shop.Site), "reorder_enough");
    }

    [Fact]
    public async Task A_shop_without_purchase_orders_still_gets_the_suggestion()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, 5)]);
        await OkAsync(db.Reorder.SetRuleAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync("AA-01"), shop.Site, "25", "60", await shop.PackAsync("AA-01", 12), null));
        var row = await RowAsync(shop);
        Assert.Equal((5m, false, null), (row.Suggestion!.Packs, row.MayOrder, row.Supplier));
        Expect.Fails(await db.Reorder.OrderAsync(shop.Owner.Caller, shop.Id, row.RuleId), "module_off");
        await shop.TurnOnAsync(Modules.Purchasing);
        Expect.Fails(await db.Reorder.OrderAsync(shop.Owner.Caller, shop.Id, row.RuleId), "reorder_supplier");
    }

    [Fact]
    public async Task Limits_are_checked_and_can_be_switched_off_and_stay_hidden_from_a_blind_counter()
    {
        var shop = await ShopAsync(5);
        var (sku, box) = (await shop.SkuAsync("AA-01"), await shop.PackAsync("AA-01", 12));
        Task<Visit<bool>> Set(string low, string full, Guid? pack = null, Person? by = null) => db.Reorder.SetRuleAsync((by ?? shop.Owner).Caller, shop.Id, sku, shop.Site, low, full, pack ?? box, null);
        Expect.Fails(await Set("25", "20"), "reorder_target");
        Expect.Fails(await Set("0,5", "20"), "line_fraction");
        Expect.Fails(await Set("x", "20"), "number_format");
        Expect.Fails(await Set("5", "20", await shop.PackAsync("USB-01")), "unit_unknown");
        Expect.Fails(await Set("5", "20", by: await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk)), "permission_needed");
        await OkAsync(Set("25", "60"));
        Assert.Equal((25m, 60m), (await shop.StockAsync("AA-01")).Rule is { } rule ? (rule.Minimum, rule.Target) : default);

        // The box is no longer bought, so the suggestion falls back to pieces instead of an order that would be refused.
        await OkAsync(db.Items.RetirePackAsync(shop.Owner.Caller, shop.Id, sku, box));
        Assert.Equal((true, 55m), (await RowAsync(shop)) is var r ? (r.Pack.IsBase, r.Suggestion!.Packs) : default);

        var count = (await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, null, CountWhat.InStock, null, Strict: true))).Result.Value;
        Assert.Equal((0, 1), (await db.Reorder.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value is var hidden ? (hidden.Rows.Count, hidden.Hidden) : default);
        await OkAsync(db.Counts.DiscardAsync(shop.Owner.Caller, shop.Id, count));
        await OkAsync(db.Reorder.SetRuleAsync(shop.Owner.Caller, shop.Id, sku, shop.Site, "", "", box, null));
        Assert.Empty(await RowsAsync(shop));
    }

    private async Task<Shop> ShopAsync(decimal opening)
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, opening), ("USB-01", null, 0, opening)]);
        await shop.TurnOnAsync(Modules.Purchasing);
        return shop;
    }

    private async Task<Guid> RuleAsync(Shop shop, string minimum, string target, string? leadDays = null, Guid? at = null)
    {
        var known = (await db.Suppliers.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.SingleOrDefault(s => s.Name == "Toko Sumber")?.Id;
        var supplier = (await db.Suppliers.SaveAsync(shop.Owner.Caller, shop.Id, known, "Toko Sumber", null, leadDays)).Result.Value;
        await OkAsync(db.Reorder.SetRuleAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync("AA-01"), at ?? shop.Site, minimum, target, await shop.PackAsync("AA-01", 12), supplier));
        return supplier;
    }

    private async Task<Guid> SentAsync(Shop shop, string pieces, DateOnly due)
    {
        var order = (await db.Orders.StartAsync(shop.Owner.Caller, shop.Id, new("Toko Sumber", shop.Site, due, null))).Result.Value;
        var line = (await db.Orders.AddPackAsync(shop.Owner.Caller, shop.Id, order, await shop.PackAsync("AA-01"))).Result.Value.LineId!.Value;
        await OkAsync(db.Orders.SetLinesAsync(shop.Owner.Caller, shop.Id, order, new Dictionary<Guid, string> { [line] = pieces }, new Dictionary<Guid, string>()));
        await OkAsync(db.Orders.SendAsync(shop.Owner.Caller, shop.Id, order, (await db.Orders.GetAsync(shop.Owner.Caller, shop.Id, order)).Result.Value.Version));
        return order;
    }

    private static async Task ReceiveAsync(Shop shop, string pieces) => Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko Lain", $"S-{Guid.NewGuid():N}"), null, ("AA-01", 1, pieces)))).Error);
    private async Task<IReadOnlyList<ReorderRow>> RowsAsync(Shop shop) => (await db.Reorder.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows;
    private async Task<ReorderRow> RowAsync(Shop shop) => Assert.Single(await RowsAsync(shop));
    private static async Task OkAsync<T>(Task<Visit<T>> change) => Assert.Null((await change).Result.Error);
}
