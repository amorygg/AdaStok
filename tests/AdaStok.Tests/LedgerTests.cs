using System.Text;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AdaStok.Tests;

/// <summary>A shop with real stock, for every test that moves some.</summary>
internal sealed class Shop(TestDatabase db, Person owner, Guid id, Guid site)
{
    public Person Owner => owner;
    public Guid Id => id;
    public Guid Site => site;

    public static async Task<Shop> OpenAsync(TestDatabase db, string template = "retail", params (string Code, string? Pack, decimal Size, decimal Opening)[] items)
    {
        var owner = await db.NewPersonAsync("Ani");
        var id = await db.NewBusinessAsync(owner, template: template);
        var shop = new Shop(db, owner, id, (await db.Sites.ListAsync(owner.Caller, id)).Result.Value.Sites[0].Id);
        foreach (var (code, pack, size, _) in items)
            Assert.True((await db.Items.AddAsync(owner.Caller, id, new(code, null, code, "piece", 0, null, pack, pack is null ? null : size, pack is null ? null : $"C-{code}"))).Result.Ok);
        if (items.Any(i => i.Opening > 0))
            await shop.OpeningAsync("Kode,Qty,Satuan\n" + string.Join('\n', items.Where(i => i.Opening > 0).Select(i => $"{i.Code},{i.Opening:0},pcs")));
        return shop;
    }

    public async Task<Guid> OpeningAsync(string file)
    {
        var job = await SavedAsync(file);
        Assert.Null((await db.Imports.PostAsync(owner.Caller, id, job, Guid.NewGuid())).Result.Error);
        return job;
    }

    public async Task<Guid> SavedAsync(string file)
    {
        var job = (await db.Imports.UploadAsync(owner.Caller, id, Encoding.UTF8.GetBytes(file), "opening.csv", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)))).Result.Value.JobId;
        await db.Imports.MapAsync(owner.Caller, id, job, (await db.Imports.GetAsync(owner.Caller, id, job)).Result.Value.Suggested);
        Assert.Null((await db.Imports.SaveAsync(owner.Caller, id, job, 2)).Result.Error);
        return job;
    }

    public async Task<Guid> SkuAsync(string code) => (await db.Items.FindAsync(owner.Caller, id, code)).Result.Value.Exact[0].Item.Id;
    public async Task<Guid> PackAsync(string code, decimal factor = 1) => (await db.Items.GetAsync(owner.Caller, id, await SkuAsync(code))).Result.Value.Packs.First(p => p.Factor == factor && p.RetiredAt is null).Id;
    public async Task<StockItem> StockAsync(string code, Guid? at = null) => (await db.Stock.ItemAsync(owner.Caller, id, await SkuAsync(code), at ?? site)).Result.Value;
    public async Task<decimal> OnHandAsync(string code, Guid? at = null) => (await StockAsync(code, at)).Stock!.Value.OnHand;

    public async Task<Figures> FiguresAsync(string code, Guid? at = null) => (await StockAsync(code, at)).Stock!.Value;

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));

    /// <summary>Opens a draft and fills it the way the pages do: add the pack, then type the amount.</summary>
    public async Task<Guid> DraftAsync(StartWork form, Person? by = null, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var started = await db.Work.StartAsync((by ?? owner).Caller, id, form);
        Assert.Null(started.Result.Error);
        await FillAsync(started.Result.Value.DocumentId, by, lines);
        return started.Result.Value.DocumentId;
    }

    public async Task FillAsync(Guid draft, Person? by = null, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var caller = (by ?? owner).Caller;
        var typed = new Dictionary<Guid, string>();
        foreach (var (code, pack, amount) in lines)
        {
            var added = await db.Work.AddPackAsync(caller, id, draft, await PackAsync(code, pack));
            Assert.Null(added.Result.Error);
            typed[added.Result.Value.LineId!.Value] = amount;
        }
        Assert.Null((await db.Work.SetQuantitiesAsync(caller, id, draft, typed)).Result.Error);
    }

    public async Task<DraftView> DraftViewAsync(Guid draft, Person? by = null) => (await db.Work.GetAsync((by ?? owner).Caller, id, draft)).Result.Value;

    public async Task<Outcome<Guid>> ConfirmAsync(Guid draft, Person? by = null) =>
        (await db.Work.ConfirmAsync((by ?? owner).Caller, id, draft, (await DraftViewAsync(draft, by)).Version, Guid.NewGuid())).Result;

    /// <summary>Types new amounts for the lines a draft already has, by item code.</summary>
    public async Task RetypeAsync(Guid draft, Person? by = null, params (string Code, string Amount)[] amounts) =>
        Assert.Null((await db.Work.SetQuantitiesAsync((by ?? owner).Caller, id, draft, (await DraftViewAsync(draft, by)).Lines.Where(l => amounts.Any(a => a.Code == l.Item.Code))
            .ToDictionary(l => l.Id, l => amounts.First(a => a.Code == l.Item.Code).Amount))).Result.Error);

    public async Task<Guid> IssueAsync(Person? by = null, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var draft = await DraftAsync(new(DocumentKind.Issue, site, Today, Reason: "sale"), by, lines);
        Assert.Null((await ConfirmAsync(draft, by)).Error);
        return draft;
    }

    public async Task SettingsAsync(Func<AdaStok.Core.Settings.BusinessSettings, AdaStok.Core.Settings.BusinessSettings> change)
    {
        var now = (await db.Settings.GetAsync(owner.Caller, id)).Result.Value;
        Assert.Null((await db.Settings.PublishAsync(owner.Caller, id, now.Revision, change(now.Current))).Result.Error);
    }

    public Task TurnOnAsync(params string[] modules) => SettingsAsync(s => s with { EnabledModules = [.. s.EnabledModules, .. modules] });

    public async Task HealthyAsync() => Assert.Empty((await db.Stock.CheckAsync(owner.Caller, id)).Result.Value.Differences);
}

public sealed class LedgerTests(TestDatabase db)
{
    [Fact]
    public async Task A_saved_opening_becomes_stock_once()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Box", 12, 0), ("USB-01", null, 0, 0), ("NOL-01", null, 0, 0)]);
        var job = await shop.SavedAsync("Kode,Qty,Satuan\nAA-01,10,box\nUSB-01,8,pcs\nNOL-01,0,pcs");
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));

        var key = Guid.NewGuid();
        var twice = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => db.Imports.PostAsync(shop.Owner.Caller, shop.Id, job, key)));
        Assert.All(twice, r => Assert.Equal(job, r.Result.Value));
        Expect.Fails(await db.Imports.PostAsync(shop.Owner.Caller, shop.Id, job, Guid.NewGuid()), "import_closed");
        Expect.Fails(await db.Imports.ReopenAsync(shop.Owner.Caller, shop.Id, job, "x"), "import_closed");

        Assert.Equal((120, 8, 0), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("USB-01"), await shop.OnHandAsync("NOL-01")));
        var movement = Assert.Single((await shop.StockAsync("AA-01")).Movements);
        Assert.Equal((1L, 120m, 120m, DocumentKind.Opening, "OPN-0001", "Ani"), (movement.Version, movement.Change, movement.After, movement.Kind, movement.Number, movement.Actor));
        // Zero was counted, so it is on the document, but nothing moved.
        Assert.Empty((await shop.StockAsync("NOL-01")).Movements);
        Assert.Equal(3, (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, movement.DocumentId)).Result.Value.Lines.Count);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task An_opening_is_refused_for_an_item_that_already_moved()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 0), ("USB-01", null, 0, 0)]);
        var late = await shop.SavedAsync("Kode,Qty,Satuan\nAA-01,5,pcs\nUSB-01,5,pcs");
        await PostRawAsync(shop, "AA-01", 3);
        var refused = await db.Imports.PostAsync(shop.Owner.Caller, shop.Id, late, Guid.NewGuid());
        Expect.Fails(refused, "opening_too_late");
        Assert.Equal(["AA-01"], refused.Result.Error!.Names);
        Assert.Equal((3, 0), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("USB-01")));
    }

    [Fact]
    public async Task Two_terminals_taking_the_last_piece_leave_one_winner()
    {
        for (var round = 0; round < 5; round++)
        {
            var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 1)]);
            var results = await Task.WhenAll(PostRawAsync(shop, "AA-01", -1), PostRawAsync(shop, "AA-01", -1));
            Assert.Equal(1, results.Count(r => r.Ok));
            Assert.Equal("not_enough", results.Single(r => !r.Ok).Error!.Code);
            Assert.Equal(0, await shop.OnHandAsync("AA-01"));
            await shop.HealthyAsync();
        }
    }

    [Fact]
    public async Task Many_postings_in_opposite_item_order_neither_deadlock_nor_lose_a_change()
    {
        var shop = await Shop.OpenAsync(db, items: [("A", null, 0, 100), ("B", null, 0, 100), ("C", null, 0, 100)]);
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => PostRawAsync(shop, i % 2 == 0 ? [("A", -1), ("B", 2), ("C", -1)] : [("C", -1), ("B", 2), ("A", -1)])));
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Equal((76, 148, 76), (await shop.OnHandAsync("A"), await shop.OnHandAsync("B"), await shop.OnHandAsync("C")));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_failure_after_the_first_line_leaves_no_half_change()
    {
        var shop = await Shop.OpenAsync(db, items: [("A", null, 0, 5), ("B", null, 0, 5)]);
        Expect.Fails(await PostRawAsync(shop, ("A", -2), ("B", -6)), "not_enough");
        // The same item on two lines is added up, so six cannot be taken as three and three.
        Expect.Fails(await PostRawAsync(shop, ("A", -3), ("A", -3)), "not_enough");
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostRawAsync(shop, fail: true, ("A", -2)));
        Assert.Equal((5, 5), (await shop.OnHandAsync("A"), await shop.OnHandAsync("B")));
        await shop.HealthyAsync();
    }

    [Theory]
    [InlineData("UPDATE adastok.balances SET on_hand = 999")]
    [InlineData("INSERT INTO adastok.balances (tenant_id, sku_id, location_id, on_hand, version) SELECT tenant_id, sku_id, gen_random_uuid(), 9, 1 FROM adastok.balances")]
    [InlineData("DELETE FROM adastok.movements")]
    [InlineData("UPDATE adastok.movements SET delta = 1")]
    [InlineData("UPDATE adastok.postings SET actor_id = gen_random_uuid()")]
    [InlineData("SELECT adastok.apply_movement()")]
    public async Task The_app_login_cannot_change_stock_without_a_movement(string sql)
    {
        var shop = await Shop.OpenAsync(db, items: [("A", null, 0, 5)]);
        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db.AppConnection, shop.Id, sql));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task The_database_itself_refuses_negative_stock_and_another_business()
    {
        var (shop, other) = (await Shop.OpenAsync(db, items: [("A", null, 0, 5)]), await Shop.OpenAsync(db, items: [("A", null, 0, 5)]));
        const string take = """
            INSERT INTO adastok.movements (tenant_id, posting_id, line_id, sku_id, location_id, delta)
            SELECT m.tenant_id, m.posting_id, m.line_id, m.sku_id, m.location_id, -6 FROM adastok.movements m LIMIT 1
            """;
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db.AppConnection, shop.Id, take))).SqlState);
        var foreign = await other.SkuAsync("A");
        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db.AppConnection, shop.Id, $"SELECT * FROM adastok.lock_positions(ARRAY['{foreign}']::uuid[], (SELECT array_agg(id) FROM adastok.locations WHERE is_main))"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }

    [Fact]
    public async Task The_check_finds_a_balance_that_was_tampered_with()
    {
        var shop = await Shop.OpenAsync(db, items: [("A", null, 0, 5), ("B", null, 0, 5)]);
        // Only the table owner can do this, for example during a bad manual repair.
        await RunAsync(db.OwnerConnection, shop.Id, $"UPDATE adastok.balances SET on_hand = 4 WHERE sku_id = '{await shop.SkuAsync("A")}'", commit: true);
        var check = (await db.Stock.CheckAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        Assert.Equal([("balance", "A")], check.Differences.Select(d => (d.Kind, d.Item)));
        Assert.Equal(2, check.Positions);
    }

    [Fact]
    public async Task Stock_is_shown_per_site_only_to_people_of_that_site_and_can_be_read_for_an_earlier_day()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 5)]);
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        var citra = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk, bandung);
        var sku = await shop.SkuAsync("AA-01");

        Expect.Fails(await db.Stock.ItemAsync(citra.Caller, shop.Id, sku, shop.Site), "not_found");
        var view = (await db.Stock.ItemAsync(citra.Caller, shop.Id, sku, null)).Result.Value;
        Assert.Equal(("BDG", 0m), (view.Site.Code, view.Stock!.Value.OnHand));
        Assert.Equal(["BDG"], view.Sites.Select(s => s.Site.Code));
        Assert.Empty(view.Movements);
        var document = (await shop.StockAsync("AA-01")).Movements[0].DocumentId;
        Expect.Fails(await db.Stock.DocumentAsync(citra.Caller, shop.Id, document), "not_found");
        Assert.Null((await db.Stock.ListAsync(citra.Caller, shop.Id, null, "OPN-0001", null, null)).Result.Value.Document);
        Assert.Equal(document, (await db.Stock.ListAsync(shop.Owner.Caller, shop.Id, null, "opn-0001", null, null)).Result.Value.Document);

        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7).AddDays(-1));
        Assert.Equal(0, (await db.Stock.ListAsync(shop.Owner.Caller, shop.Id, shop.Site, null, null, yesterday)).Result.Value.Rows[0].Stock!.Value.OnHand);
        using (db.Clock.AheadBy(TimeSpan.FromDays(3)))
            Assert.Equal((5m, yesterday.AddDays(1)), (await db.Stock.ListAsync(shop.Owner.Caller, shop.Id, shop.Site, null, null, yesterday.AddDays(1))).Result.Value is var list ? (list.Rows[0].Stock!.Value.OnHand, list.AsOf!.Value) : default);
        Expect.Fails(await db.Sites.SetActiveAsync(shop.Owner.Caller, shop.Id, shop.Site, false), "site_has_stock");
    }

    private Task<Outcome<Guid>> PostRawAsync(Shop shop, string code, decimal delta) => PostRawAsync(shop, false, (code, delta));
    private Task<Outcome<Guid>> PostRawAsync(Shop shop, params (string Code, decimal Delta)[] changes) => PostRawAsync(shop, false, changes);

    /// <summary>Drives the write path directly, below the receiving and issuing screens.</summary>
    private async Task<Outcome<Guid>> PostRawAsync(Shop shop, bool fail, params (string Code, decimal Delta)[] changes)
    {
        var lines = new List<(Guid Sku, Guid Pack, decimal Delta)>();
        foreach (var (code, delta) in changes) lines.Add((await shop.SkuAsync(code), await shop.PackAsync(code), delta));
        return (await db.Gate.RunAsync<Guid>(shop.Owner.Caller, shop.Id, Needs.Membership, async scope =>
        {
            var location = await Places.MainAsync(scope.Db, shop.Site, default);
            var document = await Ledger.NewDocumentAsync(scope, DocumentKind.Adjustment, shop.Site, Ledger.Today(scope), default);
            var rows = lines.Select((l, i) => Ledger.NewLine(scope, document, i + 1, l.Sku, l.Pack, 1, location, Math.Abs(l.Delta))).ToList();
            scope.Db.DocumentLines.AddRange(rows);
            var posting = await Ledger.PostAsync(scope, document, Guid.NewGuid(), [.. rows.Zip(lines, (r, l) => new StockChange(r, l.Delta))], null, default);
            if (!posting.Ok) return posting.Error!;
            await scope.Db.SaveChangesAsync();
            return fail ? throw new InvalidOperationException("The connection dropped here.") : document.Id;
        })).Result;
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
