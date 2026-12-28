using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Npgsql;

namespace AdaStok.Tests;

public sealed class ReservationTests(TestDatabase db)
{
    [Fact]
    public async Task Six_of_ten_are_kept_while_four_are_sold_and_the_rest_comes_back()
    {
        var shop = await ShopAsync(10);
        var hold = await HoldAsync(shop, "6");
        Assert.Equal(new Figures(10, 6), await shop.FiguresAsync("AA-01"));
        await shop.IssueAsync(null, ("AA-01", 1, "4"));

        var second = await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"));
        Assert.True((await shop.DraftViewAsync(second)).NotEnough);
        var refused = await shop.ConfirmAsync(second);
        Expect.Fails(refused, "only_reserved_left");
        Assert.Equal(["AA-01"], refused.Error!.Names);

        var handOver = await HandOverAsync(shop, hold);
        Assert.Equal((6m, 6m), ((await shop.DraftViewAsync(handOver)).Lines[0].Entered, (await shop.DraftViewAsync(handOver)).Lines[0].Left));
        await shop.RetypeAsync(handOver, null, ("AA-01", "2"));
        Assert.Null((await shop.ConfirmAsync(handOver)).Error);
        Assert.Equal(new Figures(4, 4), await shop.FiguresAsync("AA-01"));
        var line = Assert.Single((await ViewAsync(shop, hold)).Lines);
        Assert.Equal((6m, 2m, 0m, 4m), (line.Quantity, line.HandedOver, line.GivenBack, line.Remaining));

        await ReleaseAsync(shop, hold, "4");
        Assert.Equal(4, (await shop.FiguresAsync("AA-01")).Available);
        var view = await ViewAsync(shop, hold);
        Assert.Equal((4m, 0m, false, false), (view.Lines[0].GivenBack, view.Lines[0].Remaining, view.MayHandOver, view.MayRelease));
        Assert.Equal([DocumentKind.Issue, DocumentKind.Unhold], view.Events.Select(e => e.Document.Kind));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Two_terminals_promise_the_last_piece_to_one_customer()
    {
        for (var round = 0; round < 4; round++)
        {
            var shop = await ShopAsync(1);
            var drafts = new[] { await DraftAsync(shop, "1"), await DraftAsync(shop, "1"), await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1")) };
            var results = await Task.WhenAll(drafts.Select(d => shop.ConfirmAsync(d)));
            Assert.Equal(1, results.Count(r => r.Ok));
            Assert.All(results.Where(r => !r.Ok), r => Assert.Contains(r.Error!.Code, new[] { "only_reserved_left", "not_enough" }));
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task Handing_over_giving_back_and_expiry_cannot_use_the_same_goods_twice()
    {
        for (var round = 0; round < 4; round++)
        {
            var shop = await ShopAsync(10);
            var hold = await HoldAsync(shop, "6");
            var handOver = await HandOverAsync(shop, hold);
            var version = (await shop.DraftViewAsync(handOver)).Version;
            var expiry = Task.Run(async () => { using (db.Clock.AheadBy(TimeSpan.FromDays(3))) return (await db.Reservations.ReleaseExpiredAsync(shop.Id)).Error; });
            var (shipped, released) = (db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, handOver, version, Guid.NewGuid()), db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, "6"), "Batal", Guid.NewGuid()));
            await Task.WhenAll(expiry, shipped, released);
            Assert.Null(await expiry);

            var line = (await ViewAsync(shop, hold)).Lines[0];
            Assert.Equal((0m, 6m), (line.Remaining, line.HandedOver + line.GivenBack));
            Assert.Equal((await shipped).Result.Ok ? 4 : 10, await shop.OnHandAsync("AA-01"));
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task Giving_back_twice_with_one_form_has_one_effect_and_never_more_than_is_left()
    {
        var shop = await ShopAsync(10);
        var hold = await HoldAsync(shop, "6");
        var (key, amount) = (Guid.NewGuid(), await AmountAsync(shop, hold, "2"));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, amount, "Ambil sebagian", key)));
        Assert.Single(results.Select(r => r.Result.Value).Distinct());
        Assert.Equal(new Figures(10, 4), await shop.FiguresAsync("AA-01"));

        Expect.Fails(await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, "3"), "Ambil sebagian", key), "command_reused");
        Expect.Fails(await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, "5"), "x", Guid.NewGuid()), "hold_changed");
        Expect.Fails(await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, "1"), " ", Guid.NewGuid()), "note_required");
        Expect.Fails(await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, ""), "x", Guid.NewGuid()), "release_nothing");
        Expect.Fails(await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, "0,5"), "x", Guid.NewGuid()), "line_fraction");
        Assert.Equal(new Figures(10, 4), await shop.FiguresAsync("AA-01"));
    }

    [Fact]
    public async Task What_nobody_collects_is_free_again_after_the_last_day_and_the_history_blames_no_one()
    {
        var shop = await ShopAsync(10);
        var (forgotten, extended) = (await HoldAsync(shop, "3"), await HoldAsync(shop, "2"));
        Assert.Null((await db.Reservations.ExtendAsync(shop.Owner.Caller, shop.Id, extended, Shop.Today.AddDays(9))).Result.Error);
        Assert.Equal(0, (await db.Reservations.ReleaseExpiredAsync(shop.Id)).Value);
        Assert.DoesNotContain(shop.Id, await db.Gate.WithExpiredHoldsAsync(default));

        using (db.Clock.AheadBy(TimeSpan.FromDays(2)))
        {
            // Late until the clock has run, and still not available to others.
            Assert.True((await ViewAsync(shop, forgotten)).Late);
            Assert.Contains(shop.Id, await db.Gate.WithExpiredHoldsAsync(default));
            Assert.Equal(1, (await db.Reservations.ReleaseExpiredAsync(shop.Id)).Value);
            Assert.Equal(0, (await db.Reservations.ReleaseExpiredAsync(shop.Id)).Value);
        }
        Assert.Equal(new Figures(10, 2), await shop.FiguresAsync("AA-01"));
        var release = Assert.Single((await ViewAsync(shop, forgotten)).Events);
        Assert.Equal(("AdaStok", Reservations.Expired), (release.By, release.Reason));
        Assert.DoesNotContain((await db.People.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.People, p => p.Name == "AdaStok");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_new_date_saved_while_the_clock_waits_its_turn_keeps_the_goods_reserved()
    {
        var shop = await ShopAsync(10);
        var hold = await HoldAsync(shop, "3");
        await using var other = await db.OpenAsync(db.OwnerConnection);
        await using var saving = await other.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{shop.Id}', true); SELECT 1 FROM adastok.documents WHERE id = '{hold}' FOR UPDATE", other).ExecuteNonQueryAsync();

        var clock = Task.Run(async () => { using (db.Clock.AheadBy(TimeSpan.FromDays(3))) return await db.Reservations.ReleaseExpiredAsync(shop.Id); });
        await using var waiting = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY (pg_blocking_pids(pid)))", other);
        while (await waiting.ExecuteScalarAsync() is not true)
        {
            Assert.False(clock.IsCompleted, "The clock did not wait for the person who was changing the date.");
            await Task.Delay(20);
        }
        await new NpgsqlCommand("UPDATE adastok.holds SET expires_at = expires_at + interval '9 days'", other).ExecuteNonQueryAsync();
        await saving.CommitAsync();

        // One: the clock had already chosen this reservation as late when the new date came in.
        Assert.Equal(1, (await clock).Value);
        Assert.Equal(new Figures(10, 3), await shop.FiguresAsync("AA-01"));
        Assert.Empty((await ViewAsync(shop, hold)).Events);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Cancelling_a_hand_over_puts_the_goods_back_on_the_reservation()
    {
        var shop = await ShopAsync(10);
        var hold = await HoldAsync(shop, "6");
        var handOver = await HandOverAsync(shop, hold);
        Assert.Equal(handOver, await HandOverAsync(shop, hold));
        Assert.Null((await shop.ConfirmAsync(handOver)).Error);
        Expect.Fails(await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, hold), "hold_empty");

        Assert.Null((await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, handOver, "Salah pelanggan", Guid.NewGuid())).Result.Error);
        Assert.Equal(new Figures(10, 6), await shop.FiguresAsync("AA-01"));
        Assert.Equal((6m, 0m), ((await ViewAsync(shop, hold)).Lines[0].Remaining, (await ViewAsync(shop, hold)).Lines[0].HandedOver));
        Expect.Fails(await db.Work.ReplaceAsync(shop.Owner.Caller, shop.Id, handOver), "cannot_replace");
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, hold, "x", Guid.NewGuid()), "cannot_cancel");
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_hand_over_takes_only_the_reserved_items_in_any_of_their_packs_and_never_more()
    {
        var shop = await ShopAsync(30);
        var hold = await HoldAsync(shop, "1", 12);
        await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, "2"), "Kurang dua", Guid.NewGuid());
        var draft = await HandOverAsync(shop, hold);
        // Ten pieces no longer fill a box, so the draft lists pieces.
        var line = Assert.Single((await shop.DraftViewAsync(draft)).Lines);
        Assert.Equal((true, 10m, 10m), (line.Pack.IsBase, line.Entered, line.Left));

        Expect.Fails(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync("USB-01")), "not_on_source");
        await shop.RetypeAsync(draft, null, ("AA-01", "11"));
        Assert.True((await shop.DraftViewAsync(draft)).TooMuch);
        Expect.Fails(await shop.ConfirmAsync(draft), "hold_changed");
        Assert.Equal(new Figures(30, 10), await shop.FiguresAsync("AA-01"));
    }

    [Fact]
    public async Task Counter_staff_reserve_at_their_site_and_a_manager_may_settle_a_promise()
    {
        var shop = await ShopAsync(10);
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        var eko = await db.JoinAsync(shop.Owner, shop.Id, "Eko", Roles.Counter, shop.Site);
        var far = await db.JoinAsync(shop.Owner, shop.Id, "Fitri", Roles.Counter, bandung);
        var clerk = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk, shop.Site);
        var manager = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager, shop.Site);

        var draft = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, Party: "Bu Rina", DueOn: Shop.Today.AddDays(1)), eko, ("AA-01", 1, "6"));
        Assert.Null((await shop.ConfirmAsync(draft, eko)).Error);
        Assert.Equal("Bu Rina", Assert.Single((await db.Reservations.ListAsync(eko.Caller, shop.Id)).Result.Value.Open).Party);
        Assert.Empty((await db.Reservations.ListAsync(far.Caller, shop.Id)).Result.Value.Open);
        Expect.Fails(await db.Reservations.GetAsync(far.Caller, shop.Id, draft), "not_found");
        Expect.Fails(await db.Reservations.ListAsync(clerk.Caller, shop.Id), "permission_needed");
        Expect.Fails(await db.Reservations.ReleaseAsync(clerk.Caller, shop.Id, draft, await AmountAsync(shop, draft, "1"), "x", Guid.NewGuid()), "permission_needed");
        Expect.Fails(await db.Reservations.ExtendAsync(manager.Caller, shop.Id, draft, Shop.Today.AddDays(3)), "permission_needed");
        Assert.Null((await db.Reservations.ReleaseAsync(manager.Caller, shop.Id, draft, await AmountAsync(shop, draft, "2"), "Stok kurang, pelanggan sudah dihubungi", Guid.NewGuid())).Result.Error);
        Assert.Equal(4, (await shop.FiguresAsync("AA-01")).Reserved);
    }

    [Fact]
    public async Task Reservations_stay_on_while_goods_are_reserved_and_need_a_sensible_last_day()
    {
        var shop = await ShopAsync(10);
        await HoldAsync(shop, "6");
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        var refused = await db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { EnabledModules = [.. settings.Current.EnabledModules.Where(m => m != Modules.Reservations)] });
        Expect.Fails(refused, "open_work");
        Assert.Equal(["RSV-0001"], refused.Result.Error!.Names);
        foreach (var until in new DateOnly?[] { null, Shop.Today.AddDays(-1), Shop.Today.AddDays(400) })
            Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Hold, shop.Site, Shop.Today, DueOn: until)), "hold_date");
    }

    [Fact]
    public async Task Reserving_reveals_nothing_to_someone_who_counts_the_item_blind()
    {
        var shop = await ShopAsync(10);
        await HoldAsync(shop, "6");
        Assert.Null((await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, null, CountWhat.InStock, null, Strict: true))).Result.Error);
        var item = await shop.StockAsync("AA-01");
        Assert.Null(item.Stock);
        Assert.Empty(item.Reservations);
        Expect.Fails(await shop.ConfirmAsync(await DraftAsync(shop, "9")), "counting_now");
    }

    [Fact]
    public async Task Two_reservations_that_swapped_a_piece_are_both_found_although_the_total_is_right()
    {
        var shop = await ShopAsync(10);
        await HoldAsync(shop, "2");
        await HoldAsync(shop, "5");
        await RunAsync(db.OwnerConnection, shop.Id, "ALTER TABLE adastok.holds DISABLE TRIGGER USER; UPDATE adastok.holds SET quantity = 7, remaining = CASE remaining WHEN 2 THEN 3 ELSE 4 END", commit: true);
        var problems = (await db.Stock.CheckAsync(shop.Owner.Caller, shop.Id)).Result.Value.Differences;
        Assert.Equal([("hold", "RSV-0001"), ("hold", "RSV-0002")], problems.Select(p => (p.Kind, p.Document!.Number)));
    }

    [Theory]
    [InlineData("UPDATE adastok.holds SET remaining = 0", PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData("UPDATE adastok.balances SET reserved = 0", PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData("INSERT INTO adastok.movements (tenant_id, posting_id, line_id, sku_id, location_id, delta, reserved_delta, hold_id) SELECT tenant_id, posting_id, line_id, sku_id, location_id, 0, 5, hold_id FROM adastok.movements WHERE hold_id IS NOT NULL LIMIT 1", PostgresErrorCodes.CheckViolation)]
    [InlineData("INSERT INTO adastok.movements (tenant_id, posting_id, line_id, sku_id, location_id, delta, reserved_delta) SELECT tenant_id, posting_id, line_id, sku_id, location_id, -5, 0 FROM adastok.movements WHERE hold_id IS NOT NULL LIMIT 1", PostgresErrorCodes.CheckViolation)]
    [InlineData("INSERT INTO adastok.movements (tenant_id, posting_id, line_id, sku_id, location_id, delta, reserved_delta) SELECT tenant_id, posting_id, line_id, sku_id, location_id, 0, 1 FROM adastok.movements WHERE hold_id IS NOT NULL LIMIT 1", PostgresErrorCodes.CheckViolation)]
    public async Task The_database_itself_protects_a_promise(string sql, string state)
    {
        var shop = await ShopAsync(10);
        await HoldAsync(shop, "6");
        Assert.Equal(state, (await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db.AppConnection, shop.Id, sql))).SqlState);
    }

    private async Task<Shop> ShopAsync(decimal opening)
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, opening), ("USB-01", null, 0, opening)]);
        await shop.TurnOnAsync(Modules.Reservations);
        return shop;
    }

    private static Task<Guid> DraftAsync(Shop shop, string amount, decimal pack = 1) =>
        shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, Party: "Pak Joko", DueOn: Shop.Today.AddDays(1)), null, ("AA-01", pack, amount));

    private static async Task<Guid> HoldAsync(Shop shop, string amount, decimal pack = 1)
    {
        var draft = await DraftAsync(shop, amount, pack);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private async Task<ReservationView> ViewAsync(Shop shop, Guid hold) => (await db.Reservations.GetAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value;
    private async Task<Guid> HandOverAsync(Shop shop, Guid hold) => (await db.Reservations.HandOverAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value;
    private async Task<Dictionary<Guid, string>> AmountAsync(Shop shop, Guid hold, string amount) => new() { [(await ViewAsync(shop, hold)).Lines[0].Kept[0].HoldId] = amount };
    private async Task ReleaseAsync(Shop shop, Guid hold, string amount) => Assert.Null((await db.Reservations.ReleaseAsync(shop.Owner.Caller, shop.Id, hold, await AmountAsync(shop, hold, amount), "Tidak jadi", Guid.NewGuid())).Result.Error);

    private async Task RunAsync(string connectionString, Guid tenant, string sql, bool commit = false)
    {
        await using var connection = await db.OpenAsync(connectionString);
        await using var transaction = await connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{tenant}', true)", connection).ExecuteNonQueryAsync();
        await new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync();
        if (commit) await transaction.CommitAsync();
    }
}
