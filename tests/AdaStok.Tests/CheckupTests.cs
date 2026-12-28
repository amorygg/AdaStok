using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Npgsql;

namespace AdaStok.Tests;

public sealed class CheckupTests(TestDatabase db)
{
    [Fact]
    public async Task An_item_whose_stock_and_history_disagree_stops_until_it_is_repaired_and_the_rest_goes_on()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 10), ("USB-01", null, 0, 10)]);
        await shop.TurnOnAsync(Modules.Reservations);
        var (kept, stuck) = (await HoldAsync(shop, "USB-01"), await HoldAsync(shop, "AA-01"));
        await BreakAsync(shop, "on_hand + 3");
        Assert.True((await db.Checkups.RunDueAsync(shop.Id)).Value);

        var draft = await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"));
        var refused = await shop.ConfirmAsync(draft);
        Assert.Equal(("stock_disputed", "AA-01"), (refused.Error!.Code, Assert.Single(refused.Error.Names!)));
        await shop.IssueAsync(null, ("USB-01", 1, "1"));
        // The clock gives back what it can and does not get stuck on the item that stopped.
        using (db.Clock.AheadBy(TimeSpan.FromDays(3))) Assert.Null((await db.Reservations.ReleaseExpiredAsync(shop.Id)).Error);
        Assert.Equal((0m, 2m), (Left(await ViewAsync(shop, kept)), Left(await ViewAsync(shop, stuck))));

        Assert.Equal((WorkKind.StockWrong, "AA-01"), (await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Work[0] is var first ? (first.Kind, first.Detail) : default);
        Assert.Equal((ExceptionKind.StockWrong, "AA-01"), (await db.Exceptions.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows[0] is var row ? (row.Kind, row.Detail) : default);
        var clerk = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk);
        Assert.DoesNotContain((await db.Workspaces.TodayAsync(clerk.Caller, shop.Id, null)).Result.Value.Work, w => w.Kind == WorkKind.StockWrong);
        Expect.Fails(await db.Checkups.RunAsync(clerk.Caller, shop.Id), "permission_needed");

        // Checking again changes nothing while the fault is there. After the repair it lets the item go.
        Assert.Equal(1, (await db.Checkups.RunAsync(shop.Owner.Caller, shop.Id)).Result.Value);
        await BreakAsync(shop, "on_hand - 3");
        Expect.Fails(await shop.ConfirmAsync(draft), "stock_disputed");
        Assert.Equal(0, (await db.Checkups.RunAsync(shop.Owner.Caller, shop.Id)).Result.Value);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        await shop.HealthyAsync();
        Assert.Equal([("ledger.settled", "Ani"), ("ledger.disputed", "AdaStok")], (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events.Where(e => e.Action.StartsWith("ledger.")).Select(e => (e.Action, e.Actor)));
    }

    [Fact]
    public async Task Each_business_is_checked_once_a_night_and_a_missed_night_is_made_up()
    {
        var shop = await Shop.OpenAsync(db);
        Assert.Contains(shop.Id, await db.Gate.BusinessesAsync(default));
        Assert.True((await db.Checkups.RunDueAsync(shop.Id)).Value);
        Assert.False((await db.Checkups.RunDueAsync(shop.Id)).Value);
        async Task<bool> AtAsync(int nights, int hour)
        {
            var when = Shop.Today.AddDays(nights).ToDateTime(new TimeOnly(hour, 0)).AddHours(-7);
            using (db.Clock.AheadBy(DateTime.SpecifyKind(when, DateTimeKind.Utc) - DateTime.UtcNow)) return (await db.Checkups.RunDueAsync(shop.Id)).Value;
        }
        Assert.True(await AtAsync(2, 2));
        Assert.False(await AtAsync(2, 4));
        Assert.False(await AtAsync(2, 15));
        Assert.True(await AtAsync(3, 1));
        // The server was off during the fourth night.
        Assert.False(await AtAsync(4, 6));
        Assert.True(await AtAsync(4, 9));
    }

    private static decimal Left(ReservationView view) => view.Lines.Sum(l => l.Remaining);
    private async Task<ReservationView> ViewAsync(Shop shop, Guid hold) => (await db.Reservations.GetAsync(shop.Owner.Caller, shop.Id, hold)).Result.Value;

    private static async Task<Guid> HoldAsync(Shop shop, string code)
    {
        var draft = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, Party: "Pak Joko", DueOn: Shop.Today.AddDays(1)), null, (code, 1, "2"));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    /// <summary>Changes a balance behind the back of its history, which only the owner of the database can do.</summary>
    private async Task BreakAsync(Shop shop, string to)
    {
        await using var connection = await db.OpenAsync(db.OwnerConnection);
        await using var transaction = await connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{shop.Id}', true)", connection).ExecuteNonQueryAsync();
        Assert.Equal(1, await new NpgsqlCommand($"UPDATE adastok.balances SET on_hand = {to} WHERE sku_id = '{await shop.SkuAsync("AA-01")}' AND on_hand > 0", connection).ExecuteNonQueryAsync());
        await transaction.CommitAsync();
    }
}
