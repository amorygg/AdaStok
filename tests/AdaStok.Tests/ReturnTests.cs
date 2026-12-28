using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

public sealed class ReturnTests(TestDatabase db)
{
    [Fact]
    public async Task Two_of_three_sold_come_back_and_then_only_one_more_can()
    {
        var shop = await ShopAsync(10);
        var sale = await shop.IssueAsync(null, ("M-RED", 1, "3"));
        await ReturnAsync(shop, sale, ("M-RED", "2"));
        Assert.Equal(new Figures(7, 0, 2), await shop.FiguresAsync("M-RED"));

        var again = await StartAsync(shop, sale);
        Assert.Equal((null, 1m), (await shop.DraftViewAsync(again)).Lines[0] is var l ? (l.Entered, l.Left) : default);
        await shop.RetypeAsync(again, null, ("M-RED", "2"));
        Expect.Fails(await shop.ConfirmAsync(again), "more_than_left");
        Assert.Equal(again, await StartAsync(shop, sale));

        // Checked and put back once. The piece cannot be added to the shelf a second time.
        var row = Assert.Single(await AsideAsync(shop));
        await OkAsync(DecideAsync(shop, row, DocumentKind.Restock, "2"));
        Expect.Fails(await DecideAsync(shop, row, DocumentKind.Restock, "1"), "aside_done");
        Assert.Equal(new Figures(9, 0, 0), await shop.FiguresAsync("M-RED"));
        await shop.RetypeAsync(again, null, ("M-RED", "1"));
        Assert.Null((await shop.ConfirmAsync(again)).Error);
        Expect.Fails(await db.Returns.StartAsync(shop.Owner.Caller, shop.Id, sale, "x"), "return_done");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Two_counters_taking_the_same_return_accept_it_once()
    {
        for (var round = 0; round < 4; round++)
        {
            var shop = await ShopAsync(10);
            var sale = await shop.IssueAsync(null, ("M-RED", 1, "3"));
            var first = await StartAsync(shop, sale);
            await shop.RetypeAsync(first, null, ("M-RED", "3"));
            var version = (await shop.DraftViewAsync(first)).Version;
            // Cancelling the sale at the same moment must not leave a return without one.
            var (back, cancelled) = (db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, first, version, Guid.NewGuid()), db.Work.CancelAsync(shop.Owner.Caller, shop.Id, sale, "Salah", Guid.NewGuid()));
            await Task.WhenAll(back, cancelled);
            Assert.True((await back).Result.Ok ^ (await cancelled).Result.Ok);
            Assert.Equal((await back).Result.Ok ? new Figures(7, 0, 3) : new Figures(10, 0, 0), await shop.FiguresAsync("M-RED"));
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task A_returned_red_never_becomes_a_blue_and_the_exchange_waits_for_a_real_one()
    {
        var shop = await ShopAsync(5, blue: 0);
        await shop.TurnOnAsync(Modules.Reservations);
        var sale = await shop.IssueAsync(null, ("M-RED", 1, "1"));
        var draft = await StartAsync(shop, sale);
        Expect.Fails(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync("L-BLUE")), "not_on_source");
        await shop.RetypeAsync(draft, null, ("M-RED", "1"));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);

        Expect.Fails(await db.Returns.StartExchangeAsync(shop.Owner.Caller, shop.Id, draft, "blue", "1"), "exchange_item");
        var exchange = (await db.Returns.StartExchangeAsync(shop.Owner.Caller, shop.Id, draft, "l-blue", "1")).Result.Value;
        var waiting = await ViewAsync(shop, exchange);
        Assert.Equal((0m, false, false, false), (waiting.Available, waiting.MayHandOver, waiting.MayReserve, waiting.Done));
        Assert.Equal(["M-RED"], waiting.CameBack.Select(i => i.Item.Code));
        // Trying anyway opens a draft, and the shelf refuses it like any other sale.
        var phantom = (await db.Returns.ReplaceAsync(shop.Owner.Caller, shop.Id, exchange, keep: false)).Result.Value.Id;
        Expect.Fails(await shop.ConfirmAsync(phantom), "not_enough");
        await OkAsync(db.Work.DiscardAsync(shop.Owner.Caller, shop.Id, phantom));
        Assert.Equal((new Figures(4, 0, 1), new Figures(0, 0, 0)), (await shop.FiguresAsync("M-RED"), await shop.FiguresAsync("L-BLUE")));
        Assert.DoesNotContain((await TodayAsync(shop)).Work, w => w.Kind == WorkKind.Exchange);

        await ReceiveAsync(shop, "L-BLUE", "2");
        Assert.Contains((await TodayAsync(shop)).Work, w => w.Kind == WorkKind.Exchange);
        var hold = (await db.Returns.ReplaceAsync(shop.Owner.Caller, shop.Id, exchange, keep: true)).Result.Value;
        Assert.False(hold.FromReservation);
        Assert.Null((await shop.ConfirmAsync(hold.Id)).Error);
        Assert.Equal(new Figures(2, 1, 0), await shop.FiguresAsync("L-BLUE"));
        // The kept piece leaves through its reservation, so it is not taken from the shelf twice.
        Assert.Equal(new Replacement(hold.Id, true), (await db.Returns.ReplaceAsync(shop.Owner.Caller, shop.Id, exchange, keep: false)).Result.Value);
        var handOver = (await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, hold.Id)).Result.Value;
        Assert.Null((await shop.ConfirmAsync(handOver)).Error);
        var done = await ViewAsync(shop, exchange);
        Assert.Equal((true, 1m, false), (done.Done, done.HandedOver, done.MayClose));
        Assert.Equal(new Figures(1, 0, 0), await shop.FiguresAsync("L-BLUE"));
        Expect.Fails(await db.Returns.ReplaceAsync(shop.Owner.Caller, shop.Id, exchange, keep: false), "exchange_done");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task An_exchange_that_the_customer_gives_up_is_closed_with_a_reason()
    {
        var shop = await ShopAsync(5, blue: 3);
        var back = await ReturnAsync(shop, await shop.IssueAsync(null, ("M-RED", 1, "1")), ("M-RED", "1"));
        var exchange = (await db.Returns.StartExchangeAsync(shop.Owner.Caller, shop.Id, back, "L-BLUE", "1")).Result.Value;
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        Expect.Fails(await db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { EnabledModules = [.. settings.Current.EnabledModules.Where(m => m != Modules.Returns)] }), "open_work");
        var draft = (await db.Returns.ReplaceAsync(shop.Owner.Caller, shop.Id, exchange, keep: false)).Result.Value.Id;
        Expect.Fails(await db.Returns.CloseAsync(shop.Owner.Caller, shop.Id, exchange, "Uang dikembalikan"), "exchange_open");
        await OkAsync(db.Work.DiscardAsync(shop.Owner.Caller, shop.Id, draft));
        Expect.Fails(await db.Returns.CloseAsync(shop.Owner.Caller, shop.Id, exchange, " "), "note_required");
        await OkAsync(db.Returns.CloseAsync(shop.Owner.Caller, shop.Id, exchange, "Uang dikembalikan"));
        Assert.Empty((await db.Returns.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Exchanges);
        Assert.Equal(3, await shop.OnHandAsync("L-BLUE"));
    }

    [Fact]
    public async Task Under_separate_review_whoever_took_the_return_does_not_declare_it_sound()
    {
        var shop = await ShopAsync(10);
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Owner);
        var eko = await db.JoinAsync(shop.Owner, shop.Id, "Eko", Roles.Counter);
        await shop.SettingsAsync(s => s with { SeparateReviewer = true });
        await ReturnAsync(shop, await shop.IssueAsync(null, ("M-RED", 1, "3")), ("M-RED", "3"));
        var row = Assert.Single(await AsideAsync(shop));
        Assert.Equal((false, false), (row.MayRestock, row.MayWriteOff));
        Expect.Fails(await DecideAsync(shop, row, DocumentKind.Restock, "1"), "other_person_decides");
        await OkAsync(DecideAsync(shop, row, DocumentKind.Restock, "1", dewi));

        // Counter staff may take the goods back, but not decide about them.
        var sale = await shop.IssueAsync(eko, ("M-RED", 1, "1"));
        var draft = (await db.Returns.StartAsync(eko.Caller, shop.Id, sale, "Kekecilan")).Result.Value;
        await shop.RetypeAsync(draft, eko, ("M-RED", "1"));
        Assert.Null((await shop.ConfirmAsync(draft, eko)).Error);
        Expect.Fails(await db.SetAside.ListAsync(eko.Caller, shop.Id), "permission_needed");
        Expect.Fails(await db.Returns.StartAsync((await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk)).Caller, shop.Id, sale, "x"), "permission_needed");
    }

    [Fact]
    public async Task A_faulty_return_goes_to_the_supplier_only_against_a_delivery_that_had_it()
    {
        var shop = await ShopAsync(0);
        var (small, large) = (await ReceiveAsync(shop, "M-RED", "2"), await ReceiveAsync(shop, "M-RED", "6"));
        await ReturnAsync(shop, await shop.IssueAsync(null, ("M-RED", 1, "5")), ("M-RED", "4"));
        var row = Assert.Single(await AsideAsync(shop));
        Assert.Equal((null, true), (row.Supplier, row.MaySendBack));
        Assert.Equal([6m, 2m], row.Deliveries.Select(d => d.Left));
        Expect.Fails(await DecideAsync(shop, row, DocumentKind.SupplierReturn, "1"), "aside_delivery");
        var of = row.Deliveries.ToDictionary(d => d.Left, d => d.LineId);
        Task<Visit<Guid>> SendBack(string amount, Guid delivery) => db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, row.LineId, DocumentKind.SupplierReturn, amount, "Jahitan lepas", null, Guid.NewGuid(), delivery);
        Expect.Fails(await SendBack("3", of[2]), "more_than_delivered");
        var sent = await SendBack("2", of[2]);
        Assert.Equal("Toko Sumber", (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, sent.Result.Value)).Result.Value.Supplier);
        Expect.Fails(await SendBack("1", of[2]), "aside_delivery");
        // The small delivery is used up, whichever way its goods went back.
        Expect.Fails(await db.Work.SetAsideFromAsync(shop.Owner.Caller, shop.Id, small, "x"), "aside_nothing");
        Assert.Null((await SendBack("2", of[6])).Result.Error);
        Assert.Equal(new Figures(3, 0, 0), await shop.FiguresAsync("M-RED"));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task The_sale_is_found_by_number_or_item_and_a_cancelled_one_is_not_offered()
    {
        var shop = await ShopAsync(10);
        var (one, two) = (await shop.IssueAsync(null, ("M-RED", 1, "1")), await shop.IssueAsync(null, ("L-BLUE", 1, "1")));
        async Task<IEnumerable<string>> Found(string? text) => (await db.Returns.ListAsync(shop.Owner.Caller, shop.Id, text)).Result.Value.Sales.Select(s => s.Number);
        Assert.Equal(["OUT-0002", "OUT-0001"], await Found(null));
        Assert.Equal(["OUT-0001"], await Found("out-0001"));
        Assert.Equal(["OUT-0002"], await Found("L-BLUE"));
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, one, "Salah", Guid.NewGuid()));
        Assert.Equal(["OUT-0002"], await Found(null));
        Expect.Fails(await db.Returns.StartAsync(shop.Owner.Caller, shop.Id, one, "x"), "return_done");
        var back = await ReturnAsync(shop, two, ("L-BLUE", "1"));
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, two, "x", Guid.NewGuid()), "later_documents");
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, back, "Salah barang", Guid.NewGuid()));
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, two, "x", Guid.NewGuid()));
        Assert.Equal(new Figures(10, 0, 0), await shop.FiguresAsync("L-BLUE"));
    }

    private async Task<Shop> ShopAsync(decimal red, decimal? blue = null)
    {
        var shop = await Shop.OpenAsync(db, items: [("M-RED", null, 0, red), ("L-BLUE", null, 0, blue ?? red)]);
        await shop.TurnOnAsync(Modules.Returns);
        return shop;
    }

    private async Task<Guid> StartAsync(Shop shop, Guid sale) => (await db.Returns.StartAsync(shop.Owner.Caller, shop.Id, sale, "Kekecilan")).Result.Value;

    private async Task<Guid> ReturnAsync(Shop shop, Guid sale, params (string Code, string Amount)[] amounts)
    {
        var draft = await StartAsync(shop, sale);
        await shop.RetypeAsync(draft, null, amounts);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private static async Task<Guid> ReceiveAsync(Shop shop, string code, string amount)
    {
        var draft = await shop.DraftAsync(new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko Sumber", $"S-{Guid.NewGuid():N}"), null, (code, 1, amount));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private async Task<IReadOnlyList<AsideRow>> AsideAsync(Shop shop) => (await db.SetAside.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows;
    private Task<Visit<Guid>> DecideAsync(Shop shop, AsideRow row, DocumentKind outcome, string amount, Person? by = null) => db.SetAside.DecideAsync((by ?? shop.Owner).Caller, shop.Id, row.LineId, outcome, amount, "Sudah diperiksa", null, Guid.NewGuid());
    private async Task<ExchangeView> ViewAsync(Shop shop, Guid exchange) => (await db.Returns.GetExchangeAsync(shop.Owner.Caller, shop.Id, exchange)).Result.Value;
    private async Task<Today> TodayAsync(Shop shop) => (await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null)).Result.Value;
    private static async Task OkAsync<T>(Task<Visit<T>> change) => Assert.Null((await change).Result.Error);
}
