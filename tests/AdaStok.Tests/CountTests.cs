using System.Text.Json;
using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

public sealed class CountTests(TestDatabase db)
{
    [Fact]
    public async Task Forty_seven_against_fifty_posts_minus_three_once()
    {
        var (shop, citra, dewi) = await ShopAsync(50);
        var count = await CountAsync(shop, citra, ("AA-01", "3", "11"), ("USB-01", null, "50"));
        var submitted = (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value;
        Assert.Equal(CountState.Review, submitted.State);
        Assert.Equal(50, await shop.OnHandAsync("AA-01"));

        var review = (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value;
        Assert.Equal([("AA-01", 50m, 47m, -3m, "Citra"), ("USB-01", 50m, 50m, 0m, "Citra")], review.Lines.Select(l => (l.Item.Code, l.Expected, l.Counted, l.Difference, l.CountedBy)));
        var key = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, review.Version, "Rak bawah kurang", key)));
        Assert.Single(results.Select(r => r.Result.Value.DocumentId).Distinct());
        Expect.Fails(await db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, review.Version, "Rak bawah kurang", Guid.NewGuid()), "count_closed");

        var stock = await shop.StockAsync("AA-01");
        Assert.Equal((47m, -3m, DocumentKind.Adjustment, "Dewi"), (stock.Stock!.Value.OnHand, stock.Movements[0].Change, stock.Movements[0].Kind, stock.Movements[0].Actor));
        // No difference, no movement.
        Assert.Single((await shop.StockAsync("USB-01")).Movements);
        Assert.True((await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value.Independent);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_sale_during_the_count_sends_only_that_item_back()
    {
        var (shop, citra, dewi) = await ShopAsync(50);
        var count = await CountAsync(shop, citra, ("AA-01", null, "47"), ("USB-01", null, "49"));
        await MoveAsync(shop, "AA-01", -1);
        var submitted = (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value;
        Assert.Equal((CountState.Counting, 1), (submitted.State, submitted.Recount));
        Assert.Equal(49, await shop.OnHandAsync("AA-01"));

        var sheet = await SheetAsync(shop, citra, count);
        Assert.Equal([("AA-01", null, 2), ("USB-01", (decimal?)49m, 1)], sheet.Lines.Select(l => (l.Item.Code, l.Counted, l.Attempt)));
        await FillAsync(shop, citra, count, ("AA-01", null, "46"));
        Assert.Equal(CountState.Review, (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value.State);
        var line = (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value.Lines.Single(l => l.Item.Code == "AA-01");
        Assert.Equal((49m, 46m), (line.Expected, line.Counted));
        // The overtaken observation is still on record.
        Assert.Equal((1, 50m, 47m, AttemptOutcome.StockMoved), (line.Earlier[0].Attempt, line.Earlier[0].Expected, line.Earlier[0].Counted, line.Earlier[0].Outcome));
    }

    [Fact]
    public async Task A_sale_before_the_approval_posts_nothing_and_asks_for_a_new_count()
    {
        var (shop, citra, dewi) = await ShopAsync(50);
        var count = await CountAsync(shop, citra, ("AA-01", null, "47"), ("USB-01", null, "50"));
        await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange);
        var version = (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value.Version;
        await MoveAsync(shop, "AA-01", -1);
        var result = (await db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, version, "Kurang", Guid.NewGuid())).Result.Value;
        Assert.Equal((CountState.Counting, 1, (Guid?)null), (result.State, result.Recount, result.DocumentId));
        Assert.Equal(49, await shop.OnHandAsync("AA-01"));
        Expect.Fails(await db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, version, "Kurang", Guid.NewGuid()), "count_closed");
    }

    [Fact]
    public async Task An_approval_racing_a_sale_never_loses_either()
    {
        for (var round = 0; round < 4; round++)
        {
            var (shop, citra, dewi) = await ShopAsync(50);
            var count = await CountAsync(shop, citra, ("AA-01", null, "47"), ("USB-01", null, "50"));
            await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange);
            var version = (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value.Version;
            var approval = db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, version, "Kurang", Guid.NewGuid());
            await Task.WhenAll(approval, MoveAsync(shop, "AA-01", -1));
            // Either the correction came first and the sale followed, or the sale came first and the count is repeated.
            Assert.Equal((await approval).Result.Value.State == CountState.Posted ? 46 : 49, await shop.OnHandAsync("AA-01"));
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task The_counter_is_never_told_the_expected_amount_by_any_page()
    {
        // 7919 appears nowhere else, so finding it in an answer means a leak.
        var (shop, citra, _) = await ShopAsync(7919);
        var sku = await shop.SkuAsync("AA-01");
        var receipt = (await shop.StockAsync("AA-01")).Movements[0].DocumentId;
        Assert.Contains("7919", JsonSerializer.Serialize(await db.Stock.ItemAsync(citra.Caller, shop.Id, sku, null)));
        var count = (await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, await db.MemberIdAsync(shop.Owner, shop.Id, citra), CountWhat.InStock, null, Strict: true))).Result.Value;
        var draft = (await db.Work.StartAsync(citra.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko", "S-1"))).Result.Value.DocumentId;
        var line = (await db.Work.AddPackAsync(citra.Caller, shop.Id, draft, await shop.PackAsync("AA-01"))).Result.Value.LineId!.Value;
        await db.Work.SetQuantitiesAsync(citra.Caller, shop.Id, draft, new Dictionary<Guid, string> { [line] = "1" });

        object[] answers =
        [
            await db.Counts.SheetAsync(citra.Caller, shop.Id, count), await db.Counts.ListAsync(citra.Caller, shop.Id), await db.Stock.ItemAsync(citra.Caller, shop.Id, sku, null),
            await db.Stock.ListAsync(citra.Caller, shop.Id, null, null, null, null), await db.Stock.ListAsync(citra.Caller, shop.Id, null, null, null, Today.AddDays(-1)), await db.Work.GetAsync(citra.Caller, shop.Id, draft),
            await db.Workspaces.TodayAsync(citra.Caller, shop.Id, null), await db.Items.GetAsync(citra.Caller, shop.Id, sku),
        ];
        Assert.All(answers, a => Assert.DoesNotContain("7919", JsonSerializer.Serialize(a, a.GetType())));
        Assert.DoesNotContain("7919", JsonSerializer.Serialize((await db.Stock.DocumentAsync(citra.Caller, shop.Id, receipt)).Result.Value.Lines.Select(l => l.After)));
        Expect.Fails(await db.Counts.ReviewAsync(citra.Caller, shop.Id, count), "not_found");
        // Receiving the item now would change what is being counted, and its answer would reveal the stock.
        Expect.Fails(await db.Work.ConfirmAsync(citra.Caller, shop.Id, draft, (await db.Work.GetAsync(citra.Caller, shop.Id, draft)).Result.Value.Version, Guid.NewGuid()), "counting_now");

        // Others still see stock, and the counter does again after handing the count in.
        Assert.Equal(7919, await shop.OnHandAsync("AA-01"));
        await FillAsync(shop, citra, count, ("AA-01", null, "7919"), ("USB-01", null, "7919"));
        Assert.Equal(CountState.Agreed, (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value.State);
        Assert.Equal(7919, (await db.Stock.ItemAsync(citra.Caller, shop.Id, sku, null)).Result.Value.Stock!.Value.OnHand);
    }

    [Fact]
    public async Task Nobody_approves_their_own_count_except_a_sole_owner_and_that_is_recorded()
    {
        var (shop, citra, dewi) = await ShopAsync(50);
        var own = await StartAsync(shop, shop.Owner);
        await FillAsync(shop, shop.Owner, own, ("AA-01", null, "49"), ("USB-01", null, "50"));
        await db.Counts.SubmitAsync(shop.Owner.Caller, shop.Id, own, NoChange);
        var review = (await db.Counts.ReviewAsync(shop.Owner.Caller, shop.Id, own)).Result.Value;
        Assert.True(review is { MayApprove: true, CountedByMe: true });
        await OkAsync(db.Counts.ApproveAsync(shop.Owner.Caller, shop.Id, own, review.Version, "Satu rusak", Guid.NewGuid()));
        Assert.False((await db.Counts.ReviewAsync(shop.Owner.Caller, shop.Id, own)).Result.Value.Independent);
        Assert.Equal("direct", (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events[0].Details["review"]);

        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        await OkAsync(db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { SeparateReviewer = true }));
        var second = await StartAsync(shop, shop.Owner);
        await FillAsync(shop, shop.Owner, second, ("AA-01", null, "48"), ("USB-01", null, "50"));
        await db.Counts.SubmitAsync(shop.Owner.Caller, shop.Id, second, NoChange);
        var version = (await db.Counts.ReviewAsync(shop.Owner.Caller, shop.Id, second)).Result.Value.Version;
        Expect.Fails(await db.Counts.ApproveAsync(shop.Owner.Caller, shop.Id, second, version, "x", Guid.NewGuid()), "other_person_needed");
        Expect.Fails(await db.Counts.ApproveAsync(citra.Caller, shop.Id, second, version, "x", Guid.NewGuid()), "permission_needed");
        await OkAsync(db.Counts.ApproveAsync(dewi.Caller, shop.Id, second, version, "Satu lagi rusak", Guid.NewGuid()));
        Assert.Equal(48, await shop.OnHandAsync("AA-01"));
    }

    [Fact]
    public async Task Someone_who_counted_before_a_handover_still_cannot_approve()
    {
        var (shop, citra, _) = await ShopAsync(50);
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        await OkAsync(db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { SeparateReviewer = true }));
        var count = await StartAsync(shop, shop.Owner);
        await FillAsync(shop, shop.Owner, count, ("AA-01", null, "40"));
        Expect.Fails(await db.Counts.TakeOverAsync(citra.Caller, shop.Id, count, ""), "note_required");
        await OkAsync(db.Counts.TakeOverAsync(citra.Caller, shop.Id, count, "Pergantian jaga"));
        await FillAsync(shop, citra, count, ("USB-01", null, "50"));
        await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange);
        Expect.Fails(await db.Counts.ApproveAsync(shop.Owner.Caller, shop.Id, count, (await db.Counts.ReviewAsync(shop.Owner.Caller, shop.Id, count)).Result.Value.Version, "x", Guid.NewGuid()), "other_person_needed");
    }

    [Fact]
    public async Task Empty_is_not_zero_and_an_unexpected_item_is_added()
    {
        var (shop, citra, dewi) = await ShopAsync(5);
        await db.Items.AddAsync(shop.Owner.Caller, shop.Id, new("Lem", null, "LEM-01", "piece", 0));
        var count = await StartAsync(shop, citra);
        await FillAsync(shop, citra, count, ("AA-01", null, "5"));
        Assert.Equal(new CountResult(CountState.Counting, 0, null, Missing: 1), (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value);
        await FillAsync(shop, citra, count, ("USB-01", null, "0"));
        Assert.Equal(ScanOutcome.AlreadyThere, (await db.Counts.ScanAsync(citra.Caller, shop.Id, count, "C-AA-01")).Result.Value.Outcome);
        Assert.Equal(ScanOutcome.Added, (await db.Counts.ScanAsync(citra.Caller, shop.Id, count, "lem-01")).Result.Value.Outcome);
        await FillAsync(shop, citra, count, ("LEM-01", null, "2"));
        await OkAsync(db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange));
        var review = (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value;
        Assert.Equal([("LEM-01", 2m, true), ("USB-01", -5m, false), ("AA-01", 0m, false)], review.Lines.Select(l => (l.Item.Code, l.Difference, l.AddedByCounter)));
        await OkAsync(db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, review.Version, "Hitung bulanan", Guid.NewGuid()));
        Assert.Equal((5, 0, 2), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("USB-01"), await shop.OnHandAsync("LEM-01")));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_reviewer_can_ask_for_another_count_and_the_first_one_stays_on_record()
    {
        var (shop, citra, dewi) = await ShopAsync(50);
        var count = await CountAsync(shop, citra, ("AA-01", null, "5"), ("USB-01", null, "50"));
        await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange);
        await OkAsync(db.Counts.SendBackAsync(dewi.Caller, shop.Id, count, "Sepertinya kurang nol"));
        Assert.Equal([null, (decimal?)50m], (await SheetAsync(shop, citra, count)).Lines.Select(l => l.Counted));
        await FillAsync(shop, citra, count, ("AA-01", null, "50"));
        Assert.Equal(CountState.Agreed, (await db.Counts.SubmitAsync(citra.Caller, shop.Id, count, NoChange)).Result.Value.State);
        var line = (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value.Lines.Single(l => l.Item.Code == "AA-01");
        Assert.Equal((5m, AttemptOutcome.SentBack), (line.Earlier[0].Counted, line.Earlier[0].Outcome));
    }

    [Fact]
    public async Task The_owner_corrects_alone_only_when_the_page_is_fresh_and_no_second_person_is_required()
    {
        var (shop, citra, dewi) = await ShopAsync(50);
        var sku = await shop.SkuAsync("AA-01");
        var seen = await shop.StockAsync("AA-01");
        Assert.True(seen.MayCorrect);
        Task<Visit<Guid>> Correct(Person who, string counted, long version, Guid? key = null, string reason = "Pecah saat dibuka") => db.Counts.CorrectAsync(who.Caller, shop.Id, sku, shop.Site, counted, reason, version, key ?? Guid.NewGuid());

        Expect.Fails(await Correct(citra, "49", seen.Place.Version), "permission_needed");
        Expect.Fails(await Correct(dewi, "49", seen.Place.Version), "other_person_needed");
        Expect.Fails(await Correct(shop.Owner, "49", seen.Place.Version, reason: " "), "note_required");
        Expect.Fails(await Correct(shop.Owner, "50", seen.Place.Version), "no_difference");
        Expect.Fails(await Correct(shop.Owner, "001200", seen.Place.Version), "quantity_is_code");
        Expect.Fails(await Correct(shop.Owner, "49,5", seen.Place.Version), "line_fraction");
        var key = Guid.NewGuid();
        var twice = new[] { await Correct(shop.Owner, "49", seen.Place.Version, key), await Correct(shop.Owner, "49", seen.Place.Version, key) };
        Assert.Equal(twice[0].Result.Value, twice[1].Result.Value);
        Expect.Fails(await Correct(shop.Owner, "40", seen.Place.Version), "stock_moved");
        Assert.Equal(49, await shop.OnHandAsync("AA-01"));

        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        await OkAsync(db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { SeparateReviewer = true }));
        Assert.False((await shop.StockAsync("AA-01")).MayCorrect);
        Expect.Fails(await Correct(shop.Owner, "48", (await shop.StockAsync("AA-01")).Place.Version), "other_person_needed");
    }

    [Fact]
    public async Task Counts_stay_inside_their_site_and_keep_the_feature_and_the_site_open()
    {
        var (shop, citra, _) = await ShopAsync(5);
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        var far = await db.JoinAsync(shop.Owner, shop.Id, "Fajar", Roles.Clerk, bandung);
        var count = await StartAsync(shop, citra);
        Expect.Fails(await db.Counts.SheetAsync(far.Caller, shop.Id, count), "not_found");
        Expect.Fails(await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, await db.MemberIdAsync(shop.Owner, shop.Id, far), CountWhat.InStock, null, false)), "counter_required");
        Expect.Fails(await db.Counts.StartAsync(far.Caller, shop.Id, new(bandung, null, CountWhat.InStock, null, false)), "count_nothing");
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        Expect.Fails(await db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { EnabledModules = [.. settings.Current.EnabledModules.Where(m => m != Modules.Counts)] }), "open_work");
        var empty = (await db.Counts.StartAsync(far.Caller, shop.Id, new(bandung, null, CountWhat.Pick, null, false))).Result.Value;
        Expect.Fails(await db.Sites.SetActiveAsync(shop.Owner.Caller, shop.Id, bandung, false), "site_has_work");
        Expect.Fails(await db.Counts.SubmitAsync(far.Caller, shop.Id, empty, NoChange), "count_empty");
        await OkAsync(db.Counts.DiscardAsync(far.Caller, shop.Id, empty));
        await OkAsync(db.Sites.SetActiveAsync(shop.Owner.Caller, shop.Id, bandung, false));
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
    private static readonly Dictionary<(Guid, Guid), string> NoChange = [];

    private async Task<(Shop, Person Counter, Person Manager)> ShopAsync(decimal opening)
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, opening), ("USB-01", null, 0, opening)]);
        return (shop, await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk, shop.Site), await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager, shop.Site));
    }

    private async Task<Guid> StartAsync(Shop shop, Person counter) => (await db.Counts.StartAsync(counter.Caller, shop.Id, new(shop.Site, null, CountWhat.InStock, null, false))).Result.Value;
    private async Task<CountSheet> SheetAsync(Shop shop, Person person, Guid count) => (await db.Counts.SheetAsync(person.Caller, shop.Id, count)).Result.Value;

    private async Task<Guid> CountAsync(Shop shop, Person counter, params (string Code, string? Boxes, string Pieces)[] amounts)
    {
        var count = await StartAsync(shop, counter);
        await FillAsync(shop, counter, count, amounts);
        return count;
    }

    private async Task FillAsync(Shop shop, Person counter, Guid count, params (string Code, string? Boxes, string Pieces)[] amounts)
    {
        var sheet = await SheetAsync(shop, counter, count);
        var typed = new Dictionary<(Guid, Guid), string>();
        foreach (var (code, boxes, pieces) in amounts)
        {
            var line = sheet.Lines.Single(l => l.Item.Code == code);
            typed[(line.Id, line.Packs.Single(p => p.IsBase).Id)] = pieces;
            if (boxes is not null) typed[(line.Id, line.Packs.Single(p => !p.IsBase).Id)] = boxes;
        }
        await OkAsync(db.Counts.SaveAsync(counter.Caller, shop.Id, count, typed));
    }

    /// <summary>A sale by somebody else while the count is going on.</summary>
    private async Task MoveAsync(Shop shop, string code, int change)
    {
        var draft = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Issue, shop.Site, Today, Reason: "sale"))).Result.Value.DocumentId;
        var line = (await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync(code))).Result.Value.LineId!.Value;
        await db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, new Dictionary<Guid, string> { [line] = $"{-change}" });
        await OkAsync(db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, (await db.Work.GetAsync(shop.Owner.Caller, shop.Id, draft)).Result.Value.Version, Guid.NewGuid()));
    }

    private static async Task OkAsync<T>(Task<Visit<T>> change) => Assert.Null((await change).Result.Error);
}
