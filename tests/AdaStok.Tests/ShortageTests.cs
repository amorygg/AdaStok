using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

/// <summary>T20: a count finds fewer goods than customers were promised.</summary>
public sealed class ShortageTests(TestDatabase db)
{
    private static readonly Dictionary<(Guid, Guid), string> NoChange = [];

    [Fact]
    public async Task Four_found_with_six_of_ten_promised_stops_sales_until_two_promises_are_settled()
    {
        var (shop, citra, dewi) = await ShopAsync(10);
        var (rina, joko) = (await HoldAsync(shop, "4", "Bu Rina"), await HoldAsync(shop, "2", "Pak Joko"));
        var count = await CountAsync(shop, citra, "4");
        var review = await ReviewAsync(shop, dewi, count);
        Assert.Equal((10m, 4m, 6m, 2m), (review.Lines[0].Expected, review.Lines[0].Counted, review.Lines[0].Promised, review.Lines[0].Short));
        Assert.Equal(["Bu Rina", "Pak Joko"], review.Lines[0].AtRisk.Select(r => r.Party!).Order());
        Assert.Equal(0, (await shop.FiguresAsync("AA-01")).Available);
        Assert.Equal((4m, 6m), Assert.Single((await shop.StockAsync("AA-01")).Shortages) is var s ? (s.Observed, s.Promised) : default);
        Assert.Contains((await db.Workspaces.TodayAsync(dewi.Caller, shop.Id, null)).Result.Value.Work, w => w.Kind == WorkKind.Shortage);

        // Nothing leaves and nothing new is promised, not even to the customers who already wait.
        Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"))), "sales_stopped");
        Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, DueOn: Shop.Today), null, ("AA-01", 1, "1"))), "sales_stopped");
        Expect.Fails(await shop.ConfirmAsync((await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, rina)).Result.Value), "sales_stopped");
        Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, Note: "Rusak", Aside: true), null, ("AA-01", 1, "1"))), "sales_stopped");
        Expect.Fails(await db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, review.Version, "Hilang", Guid.NewGuid()), "promised_more");
        Assert.Equal(new Figures(10, 6, 0, 4), await shop.FiguresAsync("AA-01"));

        // The manager gives two pieces back. The shelf has to be looked at again before anything is corrected.
        await ReleaseAsync(shop, dewi, joko, "2");
        Assert.True((await ReviewAsync(shop, dewi, count)).Lines[0].Changed);
        Assert.Equal(1, (await db.Counts.CountChangedAgainAsync(dewi.Caller, shop.Id, count)).Result.Value);
        Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"))), "sales_stopped");
        await FillAsync(shop, citra, count, "4");
        Assert.Equal(CountState.Review, (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value.State);
        var fits = await ReviewAsync(shop, dewi, count);
        Assert.Equal((0m, false, 1), (fits.Lines[0].Short, fits.Lines[0].Changed, fits.Lines[0].Earlier.Count));
        var key = Guid.NewGuid();
        var twice = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, fits.Version, "Hilang enam", key)));
        Assert.Single(twice.Select(t => t.Result.Value.DocumentId).Distinct());

        Assert.Equal(new Figures(4, 4), await shop.FiguresAsync("AA-01"));
        Assert.Equal(-6m, (await shop.StockAsync("AA-01")).Movements[0].Change);
        Assert.Empty((await shop.StockAsync("AA-01")).Shortages);
        Assert.Null((await shop.ConfirmAsync((await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, rina)).Result.Value)).Error);
        Assert.Equal(new Figures(0, 0), await shop.FiguresAsync("AA-01"));
        // The first observation is still on record.
        Assert.Equal((4m, AttemptOutcome.StockMoved), (await ReviewAsync(shop, dewi, count)).Lines[0].Earlier[0] is var first ? (first.Counted, first.Outcome) : default);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task The_missing_pieces_turn_up_and_sales_start_again_without_a_correction()
    {
        var (shop, citra, dewi) = await ShopAsync(10);
        await HoldAsync(shop, "6", "Bu Rina");
        var count = await CountAsync(shop, citra, "4");
        await OkAsync(db.Counts.SendBackAsync(dewi.Caller, shop.Id, count, "Lihat di laci"));
        await FillAsync(shop, citra, count, "10");
        Assert.Equal(CountState.Agreed, (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value.State);
        Assert.Equal(4, (await shop.FiguresAsync("AA-01")).Available);
        await shop.IssueAsync(null, ("AA-01", 1, "4"));
    }

    [Fact]
    public async Task Goods_that_arrive_and_promises_that_move_away_do_not_hit_the_stop()
    {
        var (shop, citra, _) = await ShopAsync(10);
        var back = (await db.Places.AddAsync(shop.Owner.Caller, shop.Id, shop.Site, "BACK", "Gudang")).Result.Value;
        var hold = await HoldAsync(shop, "6", "Bu Rina");
        await CountAsync(shop, citra, "4");
        var delivery = await shop.DraftAsync(new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko", "S-1", PlaceId: back), null, ("AA-01", 1, "8"));
        Assert.Null((await shop.ConfirmAsync(delivery)).Error);
        // The whole promise is kept from the new goods instead.
        var kept = (await db.Reservations.GetAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value.Lines[0].Kept[0].HoldId;
        await OkAsync(db.Reservations.MoveAsync(shop.Owner.Caller, shop.Id, hold, kept, back, Guid.NewGuid()));
        Assert.Null((await shop.ConfirmAsync((await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value)).Error);
        // The other shelf still waits for its count, so only the goods in the back room are for sale.
        Assert.Equal(new Figures(12, 0, 0, 10), await shop.FiguresAsync("AA-01"));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_sale_racing_the_count_either_leaves_before_the_stop_or_not_at_all()
    {
        for (var round = 0; round < 4; round++)
        {
            var (shop, citra, _) = await ShopAsync(10);
            await HoldAsync(shop, "6", "Bu Rina");
            var count = (await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, await db.MemberIdAsync(shop.Owner, shop.Id, citra), CountWhat.InStock, null, true))).Result.Value;
            await FillAsync(shop, citra, count, "4");
            var sale = await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "3"));
            var version = (await shop.DraftViewAsync(sale)).Version;
            var (sold, submitted) = (db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, sale, version, Guid.NewGuid()), db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange));
            await Task.WhenAll(sold, submitted);
            // If the sale came first, the count is out of date and asks to be repeated.
            Assert.Equal((await sold).Result.Ok ? CountState.Counting : CountState.Review, (await submitted).Result.Value.State);
            if (!(await sold).Result.Ok) Expect.Fails(await sold, "sales_stopped");
        }
    }

    [Fact]
    public async Task Only_an_approver_discards_a_count_that_stopped_sales_and_an_owner_cannot_correct_below_a_promise()
    {
        var (shop, citra, dewi) = await ShopAsync(10);
        await HoldAsync(shop, "6", "Bu Rina");
        var item = await shop.StockAsync("AA-01");
        var refused = await db.Counts.CorrectAsync(shop.Owner.Caller, shop.Id, item.Item.Id, shop.Site, "4", "Hilang", item.Place.Version, Guid.NewGuid());
        Expect.Fails(refused, "correct_below_promised");
        Assert.Equal(["6"], refused.Result.Error!.Names);

        // Citra starts and counts it herself, so she could normally discard it as well.
        var count = (await db.Counts.StartAsync(citra.Caller, shop.Id, new(shop.Site, null, CountWhat.InStock, null, true))).Result.Value;
        await FillAsync(shop, citra, count, "4");
        await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange);
        Expect.Fails(await db.Counts.DiscardAsync(citra.Caller, shop.Id, count), "count_stops_sales");
        Expect.Fails(await db.Counts.CountChangedAgainAsync(citra.Caller, shop.Id, count), "permission_needed");
        await OkAsync(db.Counts.DiscardAsync(dewi.Caller, shop.Id, count));
        Assert.Equal(new Figures(10, 6), await shop.FiguresAsync("AA-01"));
        Assert.Contains((await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events, e => e.Action == "count.shortage" && e.Details["found"] == "4" && e.Details["promised"] == "6");
    }

    private async Task<(Shop, Person Citra, Person Dewi)> ShopAsync(decimal opening)
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, opening)]);
        await shop.TurnOnAsync(Modules.Reservations);
        return (shop, await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk), await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager));
    }

    private static async Task<Guid> HoldAsync(Shop shop, string amount, string party)
    {
        var draft = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, Party: party, DueOn: Shop.Today.AddDays(3)), null, ("AA-01", 1, amount));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private async Task<Guid> CountAsync(Shop shop, Person counter, string found)
    {
        var count = (await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, await db.MemberIdAsync(shop.Owner, shop.Id, counter), CountWhat.InStock, null, true))).Result.Value;
        await FillAsync(shop, counter, count, found);
        Assert.Equal(CountState.Review, (await db.Counts.SubmitAsync(counter.Caller, shop.Id, count, NoChange)).Result.Value.State);
        return count;
    }

    private async Task FillAsync(Shop shop, Person counter, Guid count, string found)
    {
        var line = (await db.Counts.SheetAsync(counter.Caller, shop.Id, count)).Result.Value.Lines[0];
        await OkAsync(db.Counts.SaveAsync(counter.Caller, shop.Id, count, new Dictionary<(Guid, Guid), string> { [(line.Id, line.Packs.Single(p => p.IsBase).Id)] = found }));
    }

    private async Task ReleaseAsync(Shop shop, Person by, Guid hold, string amount)
    {
        var kept = (await db.Reservations.GetAsync(by.Caller, shop.Id, hold)).Result.Value.Lines[0].Kept[0].HoldId;
        await OkAsync(db.Reservations.ReleaseAsync(by.Caller, shop.Id, hold, new Dictionary<Guid, string> { [kept] = amount }, "Stok kurang, pelanggan sudah dihubungi", Guid.NewGuid()));
    }

    private async Task<CountReview> ReviewAsync(Shop shop, Person by, Guid count) => (await db.Counts.ReviewAsync(by.Caller, shop.Id, count)).Result.Value;
    private static async Task OkAsync<T>(Task<Visit<T>> change) => Assert.Null((await change).Result.Error);
}
