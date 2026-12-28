using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

public sealed class TransferTests(TestDatabase db)
{
    [Fact]
    public async Task Twenty_are_sent_eighteen_arrive_and_two_stay_visible_until_they_come()
    {
        var (shop, bandung) = await ShopAsync(50);
        var transfer = await SendAsync(shop, bandung, "20");
        Assert.Equal((30, 0), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("AA-01", bandung)));
        var arrival = await ReceiveAsync(shop, transfer, bandung);
        var draft = await shop.DraftViewAsync(arrival);
        // The receiver counts. The page says what was sent, never that it arrived.
        Assert.Equal((null, 20m), (draft.Lines[0].Entered, draft.Lines[0].Left));
        await shop.RetypeAsync(arrival, null, ("AA-01", "18"));
        Assert.Null((await shop.ConfirmAsync(arrival)).Error);
        Assert.Equal((30, 18), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("AA-01", bandung)));
        Assert.Equal((18m, 18m), (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, arrival)).Result.Value.Lines[0] is var saved ? (saved.Change, saved.After) : default);
        Assert.Equal((20m, 18m, 2m), (await ViewAsync(shop, transfer)).Lines[0] is var l ? (l.Sent, l.Arrived, l.OnTheWay) : default);
        Assert.Equal(2m, Assert.Single((await shop.StockAsync("AA-01", bandung)).Incoming).Quantity);

        var rest = await ReceiveAsync(shop, transfer, bandung);
        await shop.RetypeAsync(rest, null, ("AA-01", "20"));
        Assert.True((await shop.DraftViewAsync(rest)).TooMuch);
        Expect.Fails(await shop.ConfirmAsync(rest), "more_than_left");
        await shop.RetypeAsync(rest, null, ("AA-01", "2"));
        Assert.Null((await shop.ConfirmAsync(rest)).Error);
        Assert.Equal((0m, false), (await ViewAsync(shop, transfer)) is var v ? (v.Lines[0].OnTheWay, v.MayReceive) : default);
        Expect.Fails(await db.Transfers.ReceiveAsync(shop.Owner.Caller, shop.Id, transfer, bandung, null), "transfer_done");
        Assert.Empty((await db.Transfers.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Arriving);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_failure_between_the_two_legs_moves_nothing_and_the_retry_works()
    {
        var (shop, bandung) = await ShopAsync(50);
        var draft = await shop.DraftAsync(Form(shop, bandung), null, ("AA-01", 1, "20"));
        var transit = (await shop.DraftViewAsync(draft)).To!.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Gate.RunAsync<bool>(shop.Owner.Caller, shop.Id, Needs.Membership, async scope =>
        {
            var line = scope.Db.DocumentLines.Single(l => l.DocumentId == draft);
            var document = scope.Db.Documents.Single(d => d.Id == draft);
            Assert.True((await Ledger.PostAsync(scope, document, Guid.NewGuid(), [new(line, -20)], null, default)).Ok);
            await scope.Db.SaveChangesAsync();
            throw new InvalidOperationException("The server stopped after the goods left the shelf.");
        }));
        Assert.Equal(50, await shop.OnHandAsync("AA-01"));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        Assert.Equal(20m, (await ViewAsync(shop, draft)).Lines[0].OnTheWay);
        Assert.NotEqual(Guid.Empty, transit);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Two_people_receiving_the_same_truck_cannot_book_it_twice()
    {
        for (var round = 0; round < 4; round++)
        {
            var (shop, bandung) = await ShopAsync(50);
            var budi = await db.JoinAsync(shop.Owner, shop.Id, "Budi", Roles.Clerk);
            var transfer = await SendAsync(shop, bandung, "20");
            // One counts at the destination while the other books the truck as returned.
            var (there, back) = (await ReceiveAsync(shop, transfer, bandung), await ReceiveAsync(shop, transfer, shop.Site, budi));
            await shop.RetypeAsync(there, null, ("AA-01", "20"));
            await shop.RetypeAsync(back, budi, ("AA-01", "20"));
            var results = await Task.WhenAll(shop.ConfirmAsync(there), shop.ConfirmAsync(back, budi));
            Assert.Equal(1, results.Count(r => r.Ok));
            Assert.Equal("more_than_left", results.Single(r => !r.Ok).Error!.Code);
            Assert.Equal(50, await shop.OnHandAsync("AA-01") + await shop.OnHandAsync("AA-01", bandung));
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task Damaged_returned_and_lost_pieces_account_for_the_whole_load()
    {
        var (shop, bandung) = await ShopAsync(50);
        var transfer = await SendAsync(shop, bandung, "20");
        var arrival = await ReceiveAsync(shop, transfer, bandung);
        var good = (await shop.DraftViewAsync(arrival)).Lines[0].Id;
        var split = await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, arrival, await shop.PackAsync("AA-01"), Condition.Damaged);
        Expect.Fails(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, arrival, await shop.PackAsync("AA-01"), Condition.Refused), "not_found");
        Assert.Null((await db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, arrival, new Dictionary<Guid, string> { [good] = "12", [split.Result.Value.LineId!.Value] = "9" })).Result.Error);
        // Good and damaged together cannot exceed what was sent.
        Expect.Fails(await shop.ConfirmAsync(arrival), "more_than_left");
        Assert.Null((await db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, arrival, new Dictionary<Guid, string> { [split.Result.Value.LineId!.Value] = "3" })).Result.Error);
        Assert.Null((await shop.ConfirmAsync(arrival)).Error);
        Assert.Equal(new Figures(12, 0, 3), await shop.FiguresAsync("AA-01", bandung));

        var back = await ReceiveAsync(shop, transfer, shop.Site);
        await shop.RetypeAsync(back, null, ("AA-01", "4"));
        Assert.Null((await shop.ConfirmAsync(back)).Error);
        Assert.Equal(34, await shop.OnHandAsync("AA-01"));
        Expect.Fails(await db.Transfers.WriteOffAsync(shop.Owner.Caller, shop.Id, transfer, " ", Guid.NewGuid()), "note_required");
        var key = Guid.NewGuid();
        var losses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => db.Transfers.WriteOffAsync(shop.Owner.Caller, shop.Id, transfer, "Jatuh di jalan", key)));
        Assert.Single(losses.Select(x => x.Result.Value).Distinct());
        var line = (await ViewAsync(shop, transfer)).Lines[0];
        Assert.Equal((20m, 12m, 3m, 4m, 1m, 0m), (line.Sent, line.Arrived, line.Damaged, line.CameBack, line.Lost, line.OnTheWay));
        // The damaged ones wait at the site that received them.
        var aside = Assert.Single((await db.SetAside.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows);
        Assert.Equal(("BDG", 3m, false), (aside.Site.Code, aside.Left, aside.MaySendBack));

        // A loss that turns up again is undone, and the pieces can still be received.
        Assert.Null((await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, losses[0].Result.Value, "Ditemukan", Guid.NewGuid())).Result.Error);
        Assert.Equal(1m, (await ViewAsync(shop, transfer)).Lines[0].OnTheWay);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Each_site_sees_the_transfer_but_not_the_other_sites_stock()
    {
        var (shop, bandung) = await ShopAsync(50);
        var solo = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "SLO", "Solo")).Result.Value;
        var here = await db.JoinAsync(shop.Owner, shop.Id, "Budi", Roles.Clerk, shop.Site);
        var there = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk, bandung);
        var far = await db.JoinAsync(shop.Owner, shop.Id, "Dodi", Roles.Clerk, solo);
        var transfer = await SendAsync(shop, bandung, "20", here);

        var list = (await db.Transfers.ListAsync(there.Caller, shop.Id)).Result.Value;
        Assert.Equal((transfer, "JKT"), (list.Arriving[0].Id, list.Arriving[0].From.Code));
        Assert.Contains(list.Destinations, s => s.Code == "JKT");
        Assert.Equal((true, false, false), (await ViewAsync(shop, transfer, there)) is var v ? (v.MayReceive, v.MayTakeBack, v.MayWriteOff) : default);
        Assert.Equal((false, true), (await ViewAsync(shop, transfer, here)) is var h ? (h.MayReceive, h.MayTakeBack) : default);
        Expect.Fails(await db.Transfers.GetAsync(far.Caller, shop.Id, transfer), "not_found");
        Expect.Fails(await db.Transfers.ReceiveAsync(here.Caller, shop.Id, transfer, bandung, null), "permission_needed");
        Expect.Fails(await db.Transfers.ReceiveAsync(there.Caller, shop.Id, transfer, solo, null), "not_found");
        // The receiver may read the document, without the sender's remaining stock on it.
        Assert.Null((await db.Stock.DocumentAsync(there.Caller, shop.Id, transfer)).Result.Value.Lines[0].After);
        Assert.Equal(30, (await db.Stock.DocumentAsync(here.Caller, shop.Id, transfer)).Result.Value.Lines[0].After);
        Expect.Fails(await db.Stock.ItemAsync(there.Caller, shop.Id, await shop.SkuAsync("AA-01"), shop.Site), "not_found");

        var arrival = await ReceiveAsync(shop, transfer, bandung, there);
        await shop.RetypeAsync(arrival, there, ("AA-01", "20"));
        Assert.Null((await shop.ConfirmAsync(arrival, there)).Error);
        Assert.False(Assert.Single((await ViewAsync(shop, transfer, here)).Events).MayOpen);
        Expect.Fails(await db.Stock.DocumentAsync(here.Caller, shop.Id, arrival), "not_found");
    }

    [Fact]
    public async Task Goods_on_the_way_cannot_be_promised_or_sold_by_anyone()
    {
        var (shop, bandung) = await ShopAsync(20);
        await shop.TurnOnAsync(Modules.Reservations);
        await SendAsync(shop, bandung, "20");
        foreach (var site in new[] { shop.Site, bandung })
        {
            Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Hold, site, Shop.Today, DueOn: Shop.Today), null, ("AA-01", 1, "1"))), "only_reserved_left");
            Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Issue, site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"))), "not_enough");
        }
    }

    [Fact]
    public async Task Missing_goods_are_written_off_by_someone_who_did_not_handle_them()
    {
        var (shop, bandung) = await ShopAsync(50);
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Owner);
        await shop.SettingsAsync(s => s with { SeparateReviewer = true });
        var transfer = await SendAsync(shop, bandung, "20");
        Assert.Equal((false, true), (await ViewAsync(shop, transfer)) is var v ? (v.MayWriteOff, v.OwnWork) : default);
        Expect.Fails(await db.Transfers.WriteOffAsync(shop.Owner.Caller, shop.Id, transfer, "Hilang", Guid.NewGuid()), "other_person_decides");
        Assert.Null((await db.Transfers.WriteOffAsync(dewi.Caller, shop.Id, transfer, "Hilang", Guid.NewGuid())).Result.Error);
        Assert.Equal("independent", (await db.History.ListAsync(dewi.Caller, shop.Id, null)).Result.Value.Events.First(e => e.Action == "transfer.lost").Details["review"]);
    }

    [Fact]
    public async Task A_transfer_is_cancelled_only_before_anything_arrived()
    {
        var (shop, bandung) = await ShopAsync(50);
        var (first, second) = (await SendAsync(shop, bandung, "5"), await SendAsync(shop, bandung, "6"));
        Assert.Null((await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, first, "Salah lokasi", Guid.NewGuid())).Result.Error);
        Assert.Equal(44, await shop.OnHandAsync("AA-01"));
        Assert.Equal(0m, (await ViewAsync(shop, first)).Lines[0].Sent);
        var arrival = await ReceiveAsync(shop, second, bandung);
        await shop.RetypeAsync(arrival, null, ("AA-01", "1"));
        Assert.Null((await shop.ConfirmAsync(arrival)).Error);
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, second, "x", Guid.NewGuid()), "later_documents");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task An_item_left_empty_has_not_come_yet_and_does_not_stop_the_others()
    {
        var (shop, bandung) = await ShopAsync(50);
        var draft = await shop.DraftAsync(Form(shop, bandung), null, ("AA-01", 12, "2"), ("USB-01", 1, "5"));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        var arrival = await ReceiveAsync(shop, draft, bandung);
        Expect.Fails(await shop.ConfirmAsync(arrival), "work_blank");
        await shop.RetypeAsync(arrival, null, ("AA-01", "1"));
        Assert.Null((await shop.ConfirmAsync(arrival)).Error);
        Assert.Equal([("AA-01", 12m), ("USB-01", 5m)], (await ViewAsync(shop, draft)).Lines.Select(l => (l.Item.Code, l.OnTheWay)));
        Assert.Equal(["AA-01"], (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, arrival)).Result.Value.Lines.Select(l => l.Item.Code));
    }

    [Fact]
    public async Task Late_goods_are_flagged_and_keep_the_feature_and_both_sites_open()
    {
        var (shop, bandung) = await ShopAsync(20);
        var transfer = await SendAsync(shop, bandung, "20");
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        Expect.Fails(await db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { EnabledModules = [.. settings.Current.EnabledModules.Where(m => m != Modules.Transfers)] }), "open_work");
        Expect.Fails(await db.Sites.SetActiveAsync(shop.Owner.Caller, shop.Id, bandung, false), "site_expects");
        Expect.Fails(await db.Sites.SetActiveAsync(shop.Owner.Caller, shop.Id, shop.Site, false), "site_has_stock");
        Assert.False((await ViewAsync(shop, transfer)).Late);
        Assert.Contains((await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Work, w => w is { Kind: WorkKind.Arriving, Detail: "Jakarta" });
        using (db.Clock.AheadBy(TimeSpan.FromDays(4)))
        {
            Assert.True((await ViewAsync(shop, transfer)).Late);
            Assert.True((await shop.StockAsync("AA-01", bandung)).Incoming[0].Late);
        }
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Form(shop, shop.Site)), "move_to");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, Form(shop, bandung) with { DueOn = Shop.Today.AddDays(-1) }), "arrival_date");
    }

    private async Task<(Shop, Guid)> ShopAsync(decimal opening)
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, opening), ("USB-01", null, 0, opening)]);
        await shop.TurnOnAsync(Modules.Transfers);
        return (shop, (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value);
    }

    private static StartWork Form(Shop shop, Guid to) => new(DocumentKind.Transfer, shop.Site, Shop.Today, ToSiteId: to, DueOn: Shop.Today.AddDays(2));

    private static async Task<Guid> SendAsync(Shop shop, Guid to, string amount, Person? by = null)
    {
        var draft = await shop.DraftAsync(Form(shop, to), by, ("AA-01", 1, amount));
        Assert.Null((await shop.ConfirmAsync(draft, by)).Error);
        return draft;
    }

    private async Task<Guid> ReceiveAsync(Shop shop, Guid transfer, Guid at, Person? by = null) => (await db.Transfers.ReceiveAsync((by ?? shop.Owner).Caller, shop.Id, transfer, at, null)).Result.Value;
    private async Task<TransferView> ViewAsync(Shop shop, Guid transfer, Person? by = null) => (await db.Transfers.GetAsync((by ?? shop.Owner).Caller, shop.Id, transfer)).Result.Value;
}
