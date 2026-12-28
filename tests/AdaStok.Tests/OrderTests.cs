using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

public sealed class OrderTests(TestDatabase db)
{
    [Fact]
    public async Task Eighty_accepted_and_five_being_checked_of_a_hundred_leave_fifteen_due()
    {
        var shop = await ShopAsync();
        var order = await SentAsync(shop, ("AA-01", 1, "100"));
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));
        await ReceiveAsync(shop, order, "S-1", ("AA-01", 1, "80", Condition.Good), ("AA-01", 1, "5", Condition.Damaged), ("AA-01", 1, "3", Condition.Refused));
        Assert.Equal((80m, 5m, 3m, 15m), await LineAsync(shop, order));
        Assert.Equal(new Figures(80, 0, 5), await shop.FiguresAsync("AA-01"));
        Assert.Equal(15m, Assert.Single((await shop.StockAsync("AA-01")).Incoming).Quantity);

        // Three of the five are fine and two go back, so the supplier owes those two again.
        var row = Assert.Single((await db.SetAside.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows);
        await OkAsync(db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, row.LineId, DocumentKind.Restock, "3", "Baik", null, Guid.NewGuid()));
        var back = await db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, row.LineId, DocumentKind.SupplierReturn, "2", "Pecah", null, Guid.NewGuid());
        Assert.Null(back.Result.Error);
        Assert.Equal((83m, 0m, 3m, 17m), await LineAsync(shop, order));

        // Closing two short leaves fifteen. The same two cannot be closed and replaced.
        var line = (await ViewAsync(shop, order)).Lines[0].Id;
        var key = Guid.NewGuid();
        await OkAsync(db.Orders.CloseShortAsync(shop.Owner.Caller, shop.Id, order, line, "2", "Tidak diganti", key));
        await OkAsync(db.Orders.CloseShortAsync(shop.Owner.Caller, shop.Id, order, line, "2", "Tidak diganti", key));
        Assert.Equal(15m, (await LineAsync(shop, order)).Due);
        Expect.Fails(await db.Orders.CloseShortAsync(shop.Owner.Caller, shop.Id, order, line, "16", "x", Guid.NewGuid()), "more_than_left");

        await ReceiveAsync(shop, order, "S-2", ("AA-01", 1, "15", Condition.Good));
        var done = await ViewAsync(shop, order);
        Assert.Equal((true, 98m, 2m, 0m), (done.Complete, done.Lines[0].Accepted, done.Lines[0].ClosedShort, done.Lines[0].Due));
        // Everything came or was closed, so the two pieces that were sent back cannot appear again.
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, back.Result.Value, "x", Guid.NewGuid()), "replacement_came");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task More_than_was_ordered_waits_on_the_draft_until_the_order_is_changed()
    {
        var shop = await ShopAsync();
        var order = await SentAsync(shop, ("AA-01", 12, "2"));
        var draft = await StartAsync(shop, order, "S-1");
        // The draft lists what is due and leaves the amount to the person who counts.
        Assert.Equal(("AA-01", 12m, null, 24m), (await shop.DraftViewAsync(draft)).Lines[0] is var l ? (l.Item.Code, l.Pack.Factor, l.Entered, l.Left) : default);
        await shop.RetypeAsync(draft, null, ("AA-01", "3"));
        Assert.True((await shop.DraftViewAsync(draft)).TooMuch);
        Expect.Fails(await shop.ConfirmAsync(draft), "over_order");
        await shop.RetypeAsync(draft, null, ("AA-01", "2"));
        await shop.FillAsync(draft, null, ("USB-01", 1, "4"));
        Expect.Fails(await shop.ConfirmAsync(draft), "not_on_order");
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));

        await OkAsync(db.Orders.ReviseAsync(shop.Owner.Caller, shop.Id, order));
        Expect.Fails(await shop.ConfirmAsync(draft), "order_not_sent");
        await FillAsync(shop, order, ("USB-01", 1, "4"));
        await SendAsync(shop, order);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        Assert.Equal((24, 4), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("USB-01")));
        Assert.True((await ViewAsync(shop, order)).Complete);
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Slip(shop, order, "S-2")), "order_done");
    }

    [Fact]
    public async Task Two_deliveries_at_once_never_book_more_than_is_due()
    {
        for (var round = 0; round < 4; round++)
        {
            var shop = await ShopAsync();
            var order = await SentAsync(shop, ("AA-01", 1, "10"));
            var drafts = new[] { await StartAsync(shop, order, "S-1"), await StartAsync(shop, order, "S-2") };
            foreach (var draft in drafts) await shop.RetypeAsync(draft, null, ("AA-01", "7"));
            var results = await Task.WhenAll(drafts.Select(d => shop.ConfirmAsync(d)));
            Assert.Equal(["over_order"], results.Where(r => !r.Ok).Select(r => r.Error!.Code));
            Assert.Equal(3m, (await LineAsync(shop, order)).Due);
            Assert.Equal(7, await shop.OnHandAsync("AA-01"));
        }
    }

    [Fact]
    public async Task Cancelling_a_delivery_makes_its_goods_due_again_and_the_slip_can_be_entered_correctly()
    {
        var shop = await ShopAsync();
        var order = await SentAsync(shop, ("AA-01", 12, "10"));
        var wrong = await ReceiveAsync(shop, order, "S-1", ("AA-01", 1, "10", Condition.Good));
        Assert.Equal(110m, (await LineAsync(shop, order)).Due);
        // Retrying the slip leads to the delivery that is already there.
        Assert.Equal(new Started(wrong, DocumentState.Posted, true), (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Slip(shop, order, "s-1"))).Result.Value);
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, wrong, "Dus, bukan buah", Guid.NewGuid()));
        Assert.Equal(120m, (await LineAsync(shop, order)).Due);

        var again = (await db.Work.ReplaceAsync(shop.Owner.Caller, shop.Id, wrong)).Result.Value;
        await shop.RetypeAsync(again, null, ("AA-01", ""));
        await shop.FillAsync(again, null, ("AA-01", 12, "10"));
        Assert.Null((await shop.ConfirmAsync(again)).Error);
        Assert.Equal((120m, true), (await shop.OnHandAsync("AA-01"), (await ViewAsync(shop, order)).Complete));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Damage_found_after_a_delivery_counts_against_the_order_too()
    {
        var shop = await ShopAsync();
        var order = await SentAsync(shop, ("AA-01", 1, "10"));
        var receipt = await ReceiveAsync(shop, order, "S-1", ("AA-01", 1, "10", Condition.Good));
        var aside = (await db.Work.SetAsideFromAsync(shop.Owner.Caller, shop.Id, receipt, "Bocor")).Result.Value;
        await shop.FillAsync(aside, null, ("AA-01", 1, "4"));
        Assert.Null((await shop.ConfirmAsync(aside)).Error);
        Assert.Equal((6m, 4m, 0m, 0m), await LineAsync(shop, order));
        var row = Assert.Single((await db.SetAside.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows);
        await OkAsync(db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, row.LineId, DocumentKind.SupplierReturn, "4", "Bocor", null, Guid.NewGuid()));
        Assert.Equal((6m, 0m, 0m, 4m), await LineAsync(shop, order));
        Assert.False((await ViewAsync(shop, order)).Complete);
    }

    [Fact]
    public async Task An_order_is_approved_as_it_was_read_by_someone_who_did_not_write_it()
    {
        var shop = await ShopAsync();
        var gita = await db.JoinAsync(shop.Owner, shop.Id, "Gita", Roles.Buyer);
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager);
        await shop.SettingsAsync(s => s with { SeparateReviewer = true });
        var order = await DraftAsync(shop, gita, ("AA-01", 12, "5"));
        Expect.Fails(await db.Orders.SendAsync(gita.Caller, shop.Id, order, await VersionAsync(shop, order)), "order_needs_approval");
        // The owner corrects one amount, so the owner wrote part of it as well.
        await OkAsync(db.Orders.SetLinesAsync(shop.Owner.Caller, shop.Id, order, new Dictionary<Guid, string> { [(await ViewAsync(shop, order)).Lines[0].Id] = "6" }, new Dictionary<Guid, string>()));
        await OkAsync(db.Orders.SubmitAsync(gita.Caller, shop.Id, order, await VersionAsync(shop, order)));
        var read = await VersionAsync(shop, order);
        Expect.Fails(await db.Orders.ApproveAsync(gita.Caller, shop.Id, order, read), "permission_needed");
        Expect.Fails(await db.Orders.ApproveAsync(shop.Owner.Caller, shop.Id, order, read), "other_person_decides");
        Assert.Contains((await db.Workspaces.TodayAsync(dewi.Caller, shop.Id, null)).Result.Value.Work, w => w.Kind == WorkKind.ApproveOrder);
        Assert.DoesNotContain((await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Work, w => w.Kind == WorkKind.ApproveOrder);

        // The buyer changes it after the manager opened the page.
        await OkAsync(db.Orders.ReviseAsync(gita.Caller, shop.Id, order));
        await OkAsync(db.Orders.SubmitAsync(gita.Caller, shop.Id, order, await VersionAsync(shop, order)));
        Expect.Fails(await db.Orders.ApproveAsync(dewi.Caller, shop.Id, order, read), "order_changed");
        await OkAsync(db.Orders.RejectAsync(dewi.Caller, shop.Id, order, "Kurangi jadi 4"));
        Assert.Equal("Kurangi jadi 4", (await ViewAsync(shop, order)).Reason);
        await OkAsync(db.Orders.SubmitAsync(gita.Caller, shop.Id, order, await VersionAsync(shop, order)));
        await OkAsync(db.People.SetActiveAsync(shop.Owner.Caller, shop.Id, await db.MemberIdAsync(shop.Owner, shop.Id, gita), true));
        await OkAsync(db.Orders.ApproveAsync(dewi.Caller, shop.Id, order, await VersionAsync(shop, order)));
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Slip(shop, order, "S-1")), "order_not_sent");
        await SendAsync(shop, order, gita);

        // Changing a sent order needs a new approval. After the last one, only the person who changes it is excluded.
        await OkAsync(db.Orders.ReviseAsync(gita.Caller, shop.Id, order));
        Assert.Null((await ViewAsync(shop, order)).ApprovedBy);
        await OkAsync(db.Orders.SubmitAsync(gita.Caller, shop.Id, order, await VersionAsync(shop, order)));
        await OkAsync(db.Orders.ApproveAsync(shop.Owner.Caller, shop.Id, order, await VersionAsync(shop, order)));
    }

    [Fact]
    public async Task Prices_are_shown_only_to_people_who_may_see_costs()
    {
        var shop = await ShopAsync();
        var gita = await db.JoinAsync(shop.Owner, shop.Id, "Gita", Roles.Buyer);
        var citra = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk);
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager);
        var eko = await db.JoinAsync(shop.Owner, shop.Id, "Eko", Roles.Counter);
        var order = await DraftAsync(shop, gita, ("AA-01", 12, "5"), ("USB-01", 1, "2"));
        var lines = (await ViewAsync(shop, order, gita)).Lines;
        await OkAsync(db.Orders.SetLinesAsync(gita.Caller, shop.Id, order, new Dictionary<Guid, string>(), new Dictionary<Guid, string> { [lines[0].Id] = "36.000", [lines[1].Id] = "15.000,5" }));
        var seen = await ViewAsync(shop, order, gita);
        Assert.Equal((36000m, 210001m), (seen.Lines[0].Price, seen.Total));
        await SendAsync(shop, order, gita);
        foreach (var person in new[] { citra, dewi })
        {
            var view = await ViewAsync(shop, order, person);
            Assert.Equal((null, null, false, false), (view.Lines[0].Price, view.Total, view.SeesCost, view.MayEdit));
        }
        Expect.Fails(await db.Orders.GetAsync(eko.Caller, shop.Id, order), "not_found");
        Expect.Fails(await db.Orders.StartAsync(citra.Caller, shop.Id, new("X", shop.Site, Shop.Today, null)), "permission_needed");
        // Neither the delivery nor the history carries a price.
        Assert.DoesNotContain((await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events, e => e.Details.Values.Append(e.Subject).Any(v => v.Contains("36000") || v.Contains("36.000")));

        // The next order from the same supplier starts with the last price.
        var next = await DraftAsync(shop, gita, ("AA-01", 12, "1"));
        Assert.Equal(36000m, (await ViewAsync(shop, next, gita)).Lines[0].Price);
    }

    [Fact]
    public async Task A_changed_order_cannot_drop_below_what_already_came()
    {
        var shop = await ShopAsync();
        var order = await SentAsync(shop, ("AA-01", 1, "10"), ("USB-01", 1, "5"));
        var receipt = await ReceiveAsync(shop, order, "S-1", ("AA-01", 1, "6", Condition.Good));
        var line = (await ViewAsync(shop, order)).Lines[0].Id;
        Expect.Fails(await db.Orders.CancelAsync(shop.Owner.Caller, shop.Id, order, "x"), "order_has_deliveries");
        await OkAsync(db.Orders.ReviseAsync(shop.Owner.Caller, shop.Id, order));
        Expect.Fails(await db.Orders.SetLinesAsync(shop.Owner.Caller, shop.Id, order, new Dictionary<Guid, string> { [line] = "5" }, new Dictionary<Guid, string>()), "below_received");
        Expect.Fails(await db.Orders.SetLinesAsync(shop.Owner.Caller, shop.Id, order, new Dictionary<Guid, string>(), new Dictionary<Guid, string>(), line), "below_received");
        await OkAsync(db.Orders.SetLinesAsync(shop.Owner.Caller, shop.Id, order, new Dictionary<Guid, string> { [line] = "6" }, new Dictionary<Guid, string>(), (await ViewAsync(shop, order)).Lines[1].Id));
        await SendAsync(shop, order);
        Assert.True((await ViewAsync(shop, order)).Complete);
        // Undoing the delivery opens the finished order again.
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, receipt, "Salah", Guid.NewGuid()));
        Assert.Equal((false, 6m), (await ViewAsync(shop, order)) is var v ? (v.Complete, v.Lines[0].Due) : default);
        await OkAsync(db.Orders.CancelAsync(shop.Owner.Caller, shop.Id, order, "Pemasok tutup"));
        Assert.Empty((await shop.StockAsync("AA-01")).Incoming);
    }

    [Fact]
    public async Task A_wholesaler_receives_on_orders_only_and_open_orders_keep_the_feature_and_site()
    {
        var shop = await ShopAsync("wholesale");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko Sumber", "S-1")), "module_off");
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        var order = await SentAsync(shop, ("AA-01", 12, "2"));
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Slip(shop, order, "S-1") with { SiteId = bandung }), "order_site");
        var list = (await db.Work.ListAsync(shop.Owner.Caller, shop.Id, DocumentKind.Receipt)).Result.Value;
        Assert.Equal((false, "PO-0001"), (list.MayBuyDirect, Assert.Single(list.Orders).Number));
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        Expect.Fails(await db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { EnabledModules = [.. settings.Current.EnabledModules.Where(m => m != Modules.Purchasing)] }), "open_work");
        Expect.Fails(await db.Sites.SetActiveAsync(shop.Owner.Caller, shop.Id, shop.Site, false), "site_expects");
        await ReceiveAsync(shop, order, "S-1", ("AA-01", 12, "2", Condition.Good));
        Assert.Equal(24, await shop.OnHandAsync("AA-01"));
        using (db.Clock.AheadBy(TimeSpan.FromDays(20)))
            Assert.False((await ViewAsync(shop, order)).Late);
    }

    [Fact]
    public async Task Suppliers_keep_one_name_each_and_a_plausible_delivery_time()
    {
        var shop = await ShopAsync();
        var id = (await db.Suppliers.SaveAsync(shop.Owner.Caller, shop.Id, null, "Toko Sumber", "0812 000", "3")).Result.Value;
        Expect.Fails(await db.Suppliers.SaveAsync(shop.Owner.Caller, shop.Id, null, " toko  sumber ", null, null), "supplier_taken");
        Expect.Fails(await db.Suppliers.SaveAsync(shop.Owner.Caller, shop.Id, id, "Toko Sumber", null, "400"), "lead_days");
        await OkAsync(db.Suppliers.SaveAsync(shop.Owner.Caller, shop.Id, id, "Toko Sumber Baru", null, ""));
        Assert.Equal(("Toko Sumber Baru", null, null), Assert.Single((await db.Suppliers.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value) is var s ? (s.Name, s.Contact, s.LeadDays) : default);
    }

    private async Task<Shop> ShopAsync(string template = "retail")
    {
        var shop = await Shop.OpenAsync(db, template, ("AA-01", "Dus", 12, 0), ("USB-01", null, 0, 0));
        if (template == "retail") await shop.TurnOnAsync(Modules.Purchasing);
        return shop;
    }

    private async Task<Guid> DraftAsync(Shop shop, Person by, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var order = (await db.Orders.StartAsync(by.Caller, shop.Id, new("Toko Sumber", shop.Site, Shop.Today.AddDays(3), null))).Result.Value;
        await FillAsync(shop, order, by, lines);
        return order;
    }

    private Task FillAsync(Shop shop, Guid order, params (string Code, decimal Pack, string Amount)[] lines) => FillAsync(shop, order, shop.Owner, lines);

    private async Task FillAsync(Shop shop, Guid order, Person by, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var typed = new Dictionary<Guid, string>();
        foreach (var (code, pack, amount) in lines)
            typed[(await db.Orders.AddPackAsync(by.Caller, shop.Id, order, await shop.PackAsync(code, pack))).Result.Value.LineId!.Value] = amount;
        await OkAsync(db.Orders.SetLinesAsync(by.Caller, shop.Id, order, typed, new Dictionary<Guid, string>()));
    }

    private async Task<Guid> SentAsync(Shop shop, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var order = await DraftAsync(shop, shop.Owner, lines);
        await SendAsync(shop, order);
        return order;
    }

    private async Task SendAsync(Shop shop, Guid order, Person? by = null) => await OkAsync(db.Orders.SendAsync((by ?? shop.Owner).Caller, shop.Id, order, await VersionAsync(shop, order)));
    private async Task<int> VersionAsync(Shop shop, Guid order) => (await ViewAsync(shop, order)).Version;
    private async Task<OrderView> ViewAsync(Shop shop, Guid order, Person? by = null) => (await db.Orders.GetAsync((by ?? shop.Owner).Caller, shop.Id, order)).Result.Value;
    private async Task<(decimal Accepted, decimal Checking, decimal Refused, decimal Due)> LineAsync(Shop shop, Guid order) => (await ViewAsync(shop, order)).Lines[0] is var l ? (l.Accepted, l.Checking, l.Refused, l.Due) : default;
    private static StartWork Slip(Shop shop, Guid order, string slip) => new(DocumentKind.Receipt, shop.Site, Shop.Today, null, slip, OrderId: order);

    private async Task<Guid> StartAsync(Shop shop, Guid order, string slip)
    {
        var started = await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Slip(shop, order, slip));
        Assert.Null(started.Result.Error);
        return started.Result.Value.DocumentId;
    }

    private async Task<Guid> ReceiveAsync(Shop shop, Guid order, string slip, params (string Code, decimal Pack, string Amount, Condition Condition)[] lines)
    {
        var draft = await StartAsync(shop, order, slip);
        var typed = new Dictionary<Guid, string>();
        foreach (var (code, pack, amount, condition) in lines)
            typed[(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync(code, pack), condition)).Result.Value.LineId!.Value] = amount;
        await OkAsync(db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, typed));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private static async Task OkAsync<T>(Task<Visit<T>> change) => Assert.Null((await change).Result.Error);
}
