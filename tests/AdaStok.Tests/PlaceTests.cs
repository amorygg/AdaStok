using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Npgsql;

namespace AdaStok.Tests;

/// <summary>Several shelves in one site, and goods that are here but may not be sold.</summary>
public sealed class PlaceTests(TestDatabase db)
{
    [Fact]
    public async Task Damaged_pieces_wait_aside_and_refused_ones_never_enter()
    {
        var shop = await ShopAsync(0);
        var receipt = await ReceiveAsync(shop, ("AA-01", 12, "8", Condition.Good), ("AA-01", 1, "5", Condition.Damaged), ("AA-01", 12, "1", Condition.Refused));
        Assert.Equal(new Figures(96, 0, 5), await shop.FiguresAsync("AA-01"));
        var document = (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, receipt)).Result.Value;
        Assert.Equal([(Condition.Good, 96m), (Condition.Damaged, 5m), (Condition.Refused, (decimal?)null)], document.Lines.Select(l => (l.Condition, l.Change)));
        Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "97"))), "not_enough");

        var row = Assert.Single(await AsideAsync(shop));
        Assert.Equal((5m, 5m, "Toko Sumber", true, true, true), (row.Quantity, row.Left, row.Supplier, row.MayRestock, row.MaySendBack, row.MayWriteOff));
        var back = await DecideAsync(shop, row, DocumentKind.Restock, "3");
        await DecideAsync(shop, row, DocumentKind.SupplierReturn, "1");
        Assert.Equal((3m, 99m), (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, back)).Result.Value.Lines[0] is var line ? (line.Change, line.After) : default);
        Expect.Fails(await TryAsync(shop, row, DocumentKind.WriteOff, "2"), "more_than_left");
        await DecideAsync(shop, row, DocumentKind.WriteOff, "1");
        Expect.Fails(await TryAsync(shop, row, DocumentKind.Restock, "1"), "aside_done");
        Assert.Equal(new Figures(99, 0, 0), await shop.FiguresAsync("AA-01"));
        Assert.Empty(await AsideAsync(shop));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task One_broken_piece_gets_one_decision_even_when_two_people_decide_at_once()
    {
        for (var round = 0; round < 4; round++)
        {
            var shop = await ShopAsync(10);
            await SetAsideAsync(shop, "3");
            // Other pieces lie in the same place. They must not cover for these.
            await SetAsideAsync(shop, "4");
            var row = (await AsideAsync(shop))[0];
            var results = await Task.WhenAll(TryAsync(shop, row, DocumentKind.Restock, "3"), TryAsync(shop, row, DocumentKind.WriteOff, "3"), TryAsync(shop, row, DocumentKind.Restock, "2"));
            Assert.Equal(1, results.Count(r => r.Result.Ok));
            Assert.Equal(4, (await AsideAsync(shop)).Single(r => r.LineId != row.LineId).Left);
            Assert.InRange((await AsideAsync(shop)).Where(r => r.LineId == row.LineId).Sum(r => r.Left), 0, 1);
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task The_same_decision_sent_twice_counts_once()
    {
        var shop = await ShopAsync(10);
        await SetAsideAsync(shop, "3");
        var (row, key) = ((await AsideAsync(shop))[0], Guid.NewGuid());
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, row.LineId, DocumentKind.Restock, "2", "Hanya kotor", null, key)));
        Assert.Single(results.Select(r => r.Result.Value).Distinct());
        Assert.Equal(new Figures(9, 0, 1), await shop.FiguresAsync("AA-01"));
        Expect.Fails(await db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, row.LineId, DocumentKind.Restock, "1", "Hanya kotor", null, key), "command_reused");
    }

    [Fact]
    public async Task Writing_goods_off_needs_an_approver_who_did_not_set_them_aside_when_a_second_person_is_required()
    {
        var shop = await ShopAsync(20);
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager);
        var citra = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk);
        var eko = await db.JoinAsync(shop.Owner, shop.Id, "Eko", Roles.Counter);
        await SetAsideAsync(shop, "2");
        await DecideAsync(shop, (await AsideAsync(shop))[0], DocumentKind.WriteOff, "2");
        Assert.Equal("direct", (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events.First(e => e.Action == "aside.written_off").Details["review"]);

        await shop.SettingsAsync(s => s with { SeparateReviewer = true });
        await SetAsideAsync(shop, "3", dewi);
        var row = (await AsideAsync(shop, dewi))[0];
        Assert.False(row.MayWriteOff);
        Expect.Fails(await TryAsync(shop, row, DocumentKind.WriteOff, "3", dewi), "other_person_decides");
        Expect.Fails(await TryAsync(shop, row, DocumentKind.WriteOff, "3", citra), "permission_needed");
        Expect.Fails(await db.SetAside.ListAsync(eko.Caller, shop.Id), "permission_needed");
        Expect.Fails(await TryAsync(shop, row, DocumentKind.Restock, "1", eko), "not_found");
        // Putting fine goods back loses nothing, so the clerk may do it.
        await DecideAsync(shop, row, DocumentKind.Restock, "1", citra);
        await DecideAsync(shop, row, DocumentKind.WriteOff, "2", shop.Owner);
        Assert.Equal("independent", (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events.First(e => e.Action == "aside.written_off").Details["review"]);
    }

    [Fact]
    public async Task Damage_found_later_goes_back_to_the_supplier_only_up_to_what_they_delivered()
    {
        var shop = await ShopAsync(50);
        await SetAsideAsync(shop, "1");
        // Nobody knows where a piece from the shelf came from, so it cannot be sent to a supplier.
        Expect.Fails(await TryAsync(shop, (await AsideAsync(shop))[0], DocumentKind.SupplierReturn, "1"), "no_supplier");

        var receipt = await ReceiveAsync(shop, ("AA-01", 12, "1", Condition.Good));
        var draft = (await db.Work.SetAsideFromAsync(shop.Owner.Caller, shop.Id, receipt, "Bocor")).Result.Value;
        Expect.Fails(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync("USB-01")), "not_on_source");
        await shop.FillAsync(draft, null, ("AA-01", 1, "13"));
        Assert.True((await shop.DraftViewAsync(draft)).TooMuch);
        Expect.Fails(await shop.ConfirmAsync(draft), "more_than_left");
        await shop.RetypeAsync(draft, null, ("AA-01", "12"));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        Expect.Fails(await db.Work.SetAsideFromAsync(shop.Owner.Caller, shop.Id, receipt, "Bocor"), "aside_nothing");

        var row = (await AsideAsync(shop)).Single(r => r.Supplier is not null);
        await DecideAsync(shop, row, DocumentKind.Restock, "4");
        await DecideAsync(shop, row, DocumentKind.SupplierReturn, "8");
        // The four that were fine can be set aside again later, the eight that left cannot.
        var again = (await db.Work.SetAsideFromAsync(shop.Owner.Caller, shop.Id, receipt, "Bocor juga")).Result.Value;
        await shop.FillAsync(again, null, ("AA-01", 1, "5"));
        Expect.Fails(await shop.ConfirmAsync(again), "more_than_left");
        await shop.RetypeAsync(again, null, ("AA-01", "4"));
        Assert.Null((await shop.ConfirmAsync(again)).Error);
        Assert.Equal(new Figures(49, 0, 5), await shop.FiguresAsync("AA-01"));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Documents_are_cancelled_from_the_last_one_back()
    {
        var shop = await ShopAsync(0);
        var receipt = await ReceiveAsync(shop, ("AA-01", 12, "1", Condition.Good), ("AA-01", 1, "2", Condition.Damaged));
        var restock = await DecideAsync(shop, (await AsideAsync(shop))[0], DocumentKind.Restock, "2");
        var refused = await CancelAsync(shop, receipt);
        Expect.Fails(refused, "later_documents");
        Assert.Equal(["BTS-0001"], refused.Result.Error!.Names);
        Assert.Null((await CancelAsync(shop, restock)).Result.Error);
        Assert.Equal(2, (await AsideAsync(shop))[0].Left);
        Assert.Null((await CancelAsync(shop, receipt)).Result.Error);
        Assert.Equal(new Figures(0, 0, 0), await shop.FiguresAsync("AA-01"));
        Assert.Empty(await AsideAsync(shop));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_move_between_shelves_keeps_the_total_and_each_shelf_sells_only_its_own()
    {
        var shop = await ShopAsync(20);
        var back = await BackRoomAsync(shop);
        await MoveAsync(shop, "15", back);
        Assert.Equal(new Figures(20, 0), await shop.FiguresAsync("AA-01"));
        var item = await shop.StockAsync("AA-01");
        Assert.Equal([5m, 15m, 0m], item.Places.Select(p => p.Stock!.Value.OnHand));
        Assert.Equal([-15m, 20m], item.Movements.Select(m => m.Change));
        Assert.Equal([15m], (await db.Stock.ItemAsync(shop.Owner.Caller, shop.Id, item.Item.Id, shop.Site, placeId: back)).Result.Value.Movements.Select(m => m.Change));

        var six = await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "6"));
        Expect.Fails(await shop.ConfirmAsync(six), "not_enough");
        var fromBack = await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale", PlaceId: back), null, ("AA-01", 1, "6"));
        Assert.Null((await shop.ConfirmAsync(fromBack)).Error);
        Assert.Equal(14, await shop.OnHandAsync("AA-01"));

        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Move, shop.Site, Shop.Today, ToPlaceId: null)), "move_to");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Move, shop.Site, Shop.Today, PlaceId: back, ToPlaceId: back)), "move_same");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Move, shop.Site, Shop.Today, Aside: true)), "aside_note");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_count_covers_one_shelf_and_leaves_the_other_alone()
    {
        var shop = await ShopAsync(20);
        var back = await BackRoomAsync(shop);
        await MoveAsync(shop, "15", back);
        var count = (await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, null, CountWhat.InStock, null, true, back))).Result.Value;
        var sheet = (await db.Counts.SheetAsync(shop.Owner.Caller, shop.Id, count)).Result.Value;
        var line = Assert.Single(sheet.Lines);
        Assert.Equal(CountState.Review, (await db.Counts.SubmitAsync(shop.Owner.Caller, shop.Id, count, new Dictionary<(Guid, Guid), string> { [(line.Id, line.Packs.Single(p => p.IsBase).Id)] = "14" })).Result.Value.State);
        var review = (await db.Counts.ReviewAsync(shop.Owner.Caller, shop.Id, count)).Result.Value;
        Assert.Equal(("Gudang belakang", 15m), (review.Place!.Name, review.Lines[0].Expected));
        Assert.Null((await db.Counts.ApproveAsync(shop.Owner.Caller, shop.Id, count, review.Version, "Hilang satu", Guid.NewGuid())).Result.Error);
        Assert.Equal([5m, 14m, 0m], (await shop.StockAsync("AA-01")).Places.Select(p => p.Stock!.Value.OnHand));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_reservation_moves_to_another_shelf_before_its_goods_are_taken_from_there()
    {
        var shop = await ShopAsync(20);
        await shop.TurnOnAsync(Modules.Reservations);
        var back = await BackRoomAsync(shop);
        await MoveAsync(shop, "12", back);
        var hold = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, Party: "Bu Rina", DueOn: Shop.Today.AddDays(2)), null, ("AA-01", 1, "6"));
        Assert.Null((await shop.ConfirmAsync(hold)).Error);
        async Task<ReservationView> View() => (await db.Reservations.GetAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value;
        var kept = (await View()).Lines[0].Kept[0];
        Expect.Fails(await db.Reservations.MoveAsync(shop.Owner.Caller, shop.Id, hold, kept.HoldId, kept.Place.Id, Guid.NewGuid()), "move_same");

        var key = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => db.Reservations.MoveAsync(shop.Owner.Caller, shop.Id, hold, kept.HoldId, back, key)));
        Assert.Single(results.Select(r => r.Result.Value).Distinct());
        var line = (await View()).Lines[0];
        Assert.Equal((6m, 0m, 0m, 6m, "Gudang belakang"), (line.Quantity, line.HandedOver, line.GivenBack, line.Remaining, Assert.Single(line.Kept).Place.Name));
        Assert.Equal([new Figures(8, 0), new Figures(12, 6), new Figures(0, 0)], (await shop.StockAsync("AA-01")).Places.Select(p => p.Stock!.Value));

        // The shelf now has eight free pieces again, and the hand-over takes from the back room.
        await shop.IssueAsync(null, ("AA-01", 1, "8"));
        Assert.Null((await shop.ConfirmAsync((await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value)).Error);
        Assert.Equal((6m, 0m), ((await View()).Lines[0].HandedOver, (await View()).Lines[0].Remaining));
        Assert.Equal(new Figures(6, 0), await shop.FiguresAsync("AA-01"));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Reserved_goods_do_not_move_and_a_full_promise_does_not_fit_on_an_empty_shelf()
    {
        var shop = await ShopAsync(10);
        await shop.TurnOnAsync(Modules.Reservations);
        var back = await BackRoomAsync(shop);
        var hold = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, DueOn: Shop.Today), null, ("AA-01", 1, "6"));
        Assert.Null((await shop.ConfirmAsync(hold)).Error);
        Expect.Fails(await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, ToPlaceId: back), null, ("AA-01", 1, "5"))), "only_reserved_left");
        var kept = (await db.Reservations.GetAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value.Lines[0].Kept[0];
        Expect.Fails(await db.Reservations.MoveAsync(shop.Owner.Caller, shop.Id, hold, kept.HoldId, back, Guid.NewGuid()), "not_free_there");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_place_closes_only_when_it_is_empty_and_free_of_work()
    {
        var shop = await ShopAsync(10);
        Expect.Fails(await db.Places.AddAsync(shop.Owner.Caller, shop.Id, shop.Site, "rak 2", "Rak dua"), "place_code_format");
        Expect.Fails(await db.Places.AddAsync(shop.Owner.Caller, shop.Id, shop.Site, "MAIN", "Rak dua"), "place_code_taken");
        var back = await BackRoomAsync(shop);
        var waiting = await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, ToPlaceId: back));
        Expect.Fails(await db.Places.SetActiveAsync(shop.Owner.Caller, shop.Id, back, false), "site_has_work");
        await shop.FillAsync(waiting, null, ("AA-01", 1, "1"));
        Assert.Null((await shop.ConfirmAsync(waiting)).Error);
        Expect.Fails(await db.Places.SetActiveAsync(shop.Owner.Caller, shop.Id, back, false), "place_has_stock");
        Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, PlaceId: back, ToPlaceId: (await shop.StockAsync("AA-01")).Places[0].Place.Id), null, ("AA-01", 1, "1")))).Error);
        Assert.Null((await db.Places.SetActiveAsync(shop.Owner.Caller, shop.Id, back, false)).Result.Error);
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Move, shop.Site, Shop.Today, ToPlaceId: back)), "move_to");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale", PlaceId: back)), "site_required");
        // The main shelf and the set-aside place belong to every site and cannot be closed.
        Expect.Fails(await db.Places.SetActiveAsync(shop.Owner.Caller, shop.Id, (await shop.StockAsync("AA-01")).Places[0].Place.Id, false), "not_found");
    }

    [Fact]
    public async Task The_check_finds_a_move_that_lost_a_piece_on_the_way()
    {
        var shop = await ShopAsync(10);
        await MoveAsync(shop, "4", await BackRoomAsync(shop));
        await RunAsync(db.OwnerConnection, shop.Id, """
            ALTER TABLE adastok.movements DISABLE TRIGGER USER;
            UPDATE adastok.movements SET delta = 3, balance_after = 3 WHERE delta = 4;
            UPDATE adastok.balances SET on_hand = 3 WHERE on_hand = 4;
            ALTER TABLE adastok.movements ENABLE TRIGGER USER;
            """, commit: true);
        Assert.Equal([("pair", "MOV-0001")], (await db.Stock.CheckAsync(shop.Owner.Caller, shop.Id)).Result.Value.Differences.Select(d => (d.Kind, d.Document!.Number)));
    }

    [Fact]
    public async Task The_database_refuses_a_promise_on_goods_that_are_set_aside()
    {
        var shop = await ShopAsync(10);
        await shop.TurnOnAsync(Modules.Reservations);
        await SetAsideAsync(shop, "4");
        var hold = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, DueOn: Shop.Today), null, ("AA-01", 1, "1"));
        Assert.Null((await shop.ConfirmAsync(hold)).Error);
        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db.AppConnection, shop.Id, """
            INSERT INTO adastok.movements (tenant_id, posting_id, line_id, sku_id, location_id, delta, reserved_delta, hold_id)
            SELECT m.tenant_id, m.posting_id, m.line_id, m.sku_id, l.id, 0, 1, m.hold_id FROM adastok.movements m, adastok.locations l WHERE m.hold_id IS NOT NULL AND l.kind = 'quarantine' LIMIT 1
            """));
        Assert.Equal("55000", error.SqlState);
    }

    private Task<Shop> ShopAsync(decimal opening) => Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, opening), ("USB-01", null, 0, opening)]);
    private async Task<Guid> BackRoomAsync(Shop shop) => (await db.Places.AddAsync(shop.Owner.Caller, shop.Id, shop.Site, "back", "Gudang belakang")).Result.Value;
    private static async Task MoveAsync(Shop shop, string amount, Guid to) => Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, ToPlaceId: to), null, ("AA-01", 1, amount)))).Error);
    private static async Task SetAsideAsync(Shop shop, string amount, Person? by = null) => Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Move, shop.Site, Shop.Today, Note: "Penyok", Aside: true), by, ("AA-01", 1, amount)), by)).Error);
    private async Task<IReadOnlyList<AsideRow>> AsideAsync(Shop shop, Person? by = null) => (await db.SetAside.ListAsync((by ?? shop.Owner).Caller, shop.Id)).Result.Value.Rows;
    private Task<Visit<Guid>> CancelAsync(Shop shop, Guid document) => db.Work.CancelAsync(shop.Owner.Caller, shop.Id, document, "Salah catat", Guid.NewGuid());

    private Task<Visit<Guid>> TryAsync(Shop shop, AsideRow row, DocumentKind outcome, string amount, Person? by = null) =>
        db.SetAside.DecideAsync((by ?? shop.Owner).Caller, shop.Id, row.LineId, outcome, amount, "Sudah diperiksa", null, Guid.NewGuid());

    private async Task<Guid> DecideAsync(Shop shop, AsideRow row, DocumentKind outcome, string amount, Person? by = null)
    {
        var decided = await TryAsync(shop, row, outcome, amount, by);
        Assert.Null(decided.Result.Error);
        return decided.Result.Value;
    }

    private async Task<Guid> ReceiveAsync(Shop shop, params (string Code, decimal Pack, string Amount, Condition Condition)[] lines)
    {
        var draft = await shop.DraftAsync(new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko Sumber", $"S-{Guid.NewGuid():N}"));
        var typed = new Dictionary<Guid, string>();
        foreach (var (code, pack, amount, condition) in lines)
            typed[(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync(code, pack), condition)).Result.Value.LineId!.Value] = amount;
        Assert.Null((await db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, typed)).Result.Error);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private async Task RunAsync(string connectionString, Guid tenant, string sql, bool commit = false)
    {
        await using var connection = await db.OpenAsync(connectionString);
        await using var transaction = await connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{tenant}', true)", connection).ExecuteNonQueryAsync();
        await new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync();
        if (commit) await transaction.CommitAsync();
    }
}
