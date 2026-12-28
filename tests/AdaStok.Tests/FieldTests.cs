using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using Npgsql;

namespace AdaStok.Tests;

public sealed class ExtraFieldRuleTests
{
    [Theory]
    [InlineData(FieldType.Text, "  Rak   B3 ", "id-ID", "Rak B3")]
    [InlineData(FieldType.Number, "1.250,5", "id-ID", "1250.5")]
    [InlineData(FieldType.Number, "1.250", "id-ID", "1250")]
    [InlineData(FieldType.Number, "1.250", "en", "1.25")]
    [InlineData(FieldType.Number, "0", "en", "0")]
    [InlineData(FieldType.Date, "2027-02-28", "id-ID", "2027-02-28")]
    [InlineData(FieldType.YesNo, "no", "id-ID", "no")]
    [InlineData(FieldType.Choice, "Utara", "id-ID", "Utara")]
    [InlineData(FieldType.Text, "   ", "id-ID", null)]
    public void Stores_one_exact_form_per_type(FieldType type, string typed, string locale, string? stored) =>
        Assert.Equal(stored, ExtraFields.Read(Field(type), typed, locale).Value);

    [Theory]
    [InlineData(FieldType.Number, "1,250.5", "number_format")]
    [InlineData(FieldType.Number, "tiga", "number_format")]
    [InlineData(FieldType.Number, "0,1234567", "extra_number")]
    [InlineData(FieldType.Date, "2027-02-29", "extra_date")]
    [InlineData(FieldType.Date, "28/02/2027", "extra_date")]
    [InlineData(FieldType.YesNo, "maybe", "extra_choice")]
    [InlineData(FieldType.Choice, "Barat", "extra_choice")]
    [InlineData(FieldType.Choice, "", "extra_required")]
    public void Refuses_what_does_not_fit_the_type(FieldType type, string typed, string code)
    {
        var read = ExtraFields.Read(Field(type, required: true), typed, "id-ID");
        Assert.Equal((code, "x-route"), (read.Error?.Code, read.Error?.Field));
    }

    [Fact]
    public void Text_longer_than_the_limit_is_refused_and_not_cut() =>
        Expect.Fails(ExtraFields.Read(Field(FieldType.Text), new string('a', ExtraFields.TextLimit + 1), "en"), "extra_long");

    [Fact]
    public void A_form_never_touches_fields_it_does_not_show()
    {
        var stored = new Dictionary<string, string> { ["hidden"] = "kept", ["route"] = "Utara" };
        var next = ExtraFields.ReadAll([Field(FieldType.Choice)], new Dictionary<string, string> { ["route"] = "", ["hidden"] = "changed", ["made_up"] = "x" }, stored, "en").Value;
        Assert.Equal([new("hidden", "kept")], next);
    }

    [Fact]
    public void Keys_come_from_the_name_and_are_never_used_twice()
    {
        Assert.Equal("route_group", ExtraFields.KeyFor("Route group", []));
        Assert.Equal("route_group_3", ExtraFields.KeyFor("Route  group!", ["route_group", "route_group_2"]));
        Assert.Equal("field", ExtraFields.KeyFor("路线", []));
        Assert.True(ExtraFields.KeyFor(new string('a', 60), [new string('a', 36)]).Length <= 40);
    }

    private static ExtraField Field(FieldType type, bool required = false) => new("route", "Rute", "Route", type, required, type == FieldType.Choice ? ["Utara", "Selatan"] : []);
}

public sealed class FieldTests(TestDatabase db)
{
    [Fact]
    public async Task A_shop_keeps_a_shelf_note_and_a_distributor_demands_a_route()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 0)]);
        var trade = await Shop.OpenAsync(db, "wholesale", ("AA-01", null, 0, 0));
        await AddAsync(shop, new("Catatan rak", "Shelf note", FieldType.Text, false, null));
        var route = await AddAsync(trade, new("Rute kirim", "Route group", FieldType.Choice, true, "Utara, Selatan"));

        Assert.Null((await AddItemAsync(shop, "USB-01")).Error);
        Assert.Null((await DescribeAsync(shop, "AA-01", ("catatan_rak", "Rak B3 atas"))).Error);
        Assert.Equal("Rak B3 atas", await ValueAsync(shop, "AA-01"));
        // Words of the note find the item, the way staff ask for it.
        Assert.Equal(["AA-01"], (await db.Items.FindAsync(shop.Owner.Caller, shop.Id, "b3 rak")).Result.Value.Similar.Select(i => i.Code));
        Assert.Empty((await db.Items.FindAsync(trade.Owner.Caller, trade.Id, "b3 rak")).Result.Value.Similar);

        Expect.Fails(await AddItemAsync(trade, "USB-01"), "extra_required");
        Expect.Fails(await AddItemAsync(trade, "USB-01", ("rute_kirim", "Barat")), "extra_choice");
        Assert.Null((await AddItemAsync(trade, "USB-01", ("rute_kirim", "Utara"))).Error);
        // The item that was there first keeps working and is listed until someone fills it in.
        Assert.Equal(1, Assert.Single(await ListAsync(trade)).Missing);
        Assert.Equal(["AA-01"], (await db.Fields.ToFillAsync(trade.Owner.Caller, trade.Id, route)).Result.Value.Items.Select(i => i.Code));
        Expect.Fails(await db.Fields.ToFillAsync(shop.Owner.Caller, shop.Id, route), "not_found");
        Expect.Fails(await db.Fields.SetActiveAsync(shop.Owner.Caller, shop.Id, route, false), "not_found");
    }

    [Fact]
    public async Task Filling_a_list_saves_every_row_or_none_and_never_replaces_a_value()
    {
        var shop = await Shop.OpenAsync(db, items: [("A-1", null, 0, 0), ("A-2", null, 0, 0), ("A-3", null, 0, 0)]);
        var other = await Shop.OpenAsync(db, items: [("Z-9", null, 0, 0)]);
        var weight = await AddAsync(shop, new("Berat", "Weight", FieldType.Number, true, null));
        var (one, two, three) = (await shop.SkuAsync("A-1"), await shop.SkuAsync("A-2"), await shop.SkuAsync("A-3"));

        var wrong = await FillAsync(shop, weight, (one, "2,5"), (two, "berat"));
        Assert.Equal(("number_format", $"v-{two}"), (wrong.Error!.Code, wrong.Error.Field));
        Assert.Null(await ValueAsync(shop, "A-1"));
        Expect.Fails(await FillAsync(shop, weight, (one, "1"), (await other.SkuAsync("Z-9"), "1")), "not_found");
        Expect.Fails(await FillAsync(shop, weight, (one, " ")), "extra_nothing");

        Assert.Equal(2, (await FillAsync(shop, weight, (one, "2,5"), (two, ""), (three, "0"))).Value);
        Assert.Equal(("2.5", null, "0"), (await ValueAsync(shop, "A-1"), await ValueAsync(shop, "A-2"), await ValueAsync(shop, "A-3")));
        await FillAsync(shop, weight, (one, "9"));
        Assert.Equal("2.5", await ValueAsync(shop, "A-1"));
        Assert.Equal(1, Assert.Single(await ListAsync(shop)).Missing);
    }

    [Fact]
    public async Task A_field_can_be_renamed_and_hidden_without_losing_what_was_filled_in()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 0)]);
        var field = await AddAsync(shop, new("Rak", null, FieldType.Text, false, null));
        await DescribeAsync(shop, "AA-01", ("rak", "B3"));

        // A different type is ignored. Text that was stored would not be a date.
        Assert.Null((await SaveAsync(shop, field, new("Letak", "Shelf", FieldType.Date, true, null))).Error);
        var renamed = Assert.Single(await ListAsync(shop)).Field;
        Assert.Equal(("rak", "Letak", "Shelf", FieldType.Text, true), (renamed.Key, renamed.NameId, renamed.NameEn, renamed.Type, renamed.Required));

        await db.Fields.SetActiveAsync(shop.Owner.Caller, shop.Id, field, false);
        Assert.Empty((await db.Items.GetAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync("AA-01"))).Result.Value.Extras);
        Assert.Empty((await db.Items.FindAsync(shop.Owner.Caller, shop.Id, "B3")).Result.Value.Similar);
        // While it is hidden another field may take its name, and then it cannot come back under it.
        var next = await AddAsync(shop, new("letak", null, FieldType.Text, false, null));
        Expect.Fails(await db.Fields.SetActiveAsync(shop.Owner.Caller, shop.Id, field, true), "extra_name_taken");
        await db.Fields.SetActiveAsync(shop.Owner.Caller, shop.Id, next, false);
        await db.Fields.SetActiveAsync(shop.Owner.Caller, shop.Id, field, true);
        Assert.Equal("B3", await ValueAsync(shop, "AA-01"));
        Assert.Equal(["field.shown", "field.hidden", "field.added", "field.hidden", "field.changed", "item.described", "field.added"],
            (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events.Take(7).Select(e => e.Action));
    }

    [Fact]
    public async Task A_choice_in_use_cannot_disappear_even_while_someone_is_choosing_it()
    {
        for (var round = 0; round < 6; round++)
        {
            var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 0)]);
            var field = await AddAsync(shop, new("Rute", null, FieldType.Choice, false, "Utara, Selatan, Barat"));
            var (choosing, removing) = (DescribeAsync(shop, "AA-01", ("rute", "Barat")), SaveAsync(shop, field, new("Rute", null, FieldType.Choice, false, "Utara, Selatan")));
            var (chosen, removed) = (await choosing, await removing);
            Assert.True(chosen.Ok != removed.Ok, $"chosen {chosen.Error?.Code}, removed {removed.Error?.Code}");
            Assert.Equal(chosen.Ok ? "Barat" : null, await ValueAsync(shop, "AA-01"));
            Assert.Equal(chosen.Ok ? "extra_choice_used" : null, removed.Error?.Code);
        }
    }

    [Fact]
    public async Task Archived_items_come_back_and_new_sizes_start_only_with_complete_details()
    {
        var shop = await Shop.OpenAsync(db, "clothing", ("LAMA-1", null, 0, 0));
        Assert.Null((await db.Items.AddAsync(shop.Owner.Caller, shop.Id, new("Kaos", null, "KAOS", "piece", 0, new Dictionary<string, string> { ["size"] = "M" }))).Result.Error);
        var old = await shop.SkuAsync("LAMA-1");
        await db.Items.SetActiveAsync(shop.Owner.Caller, shop.Id, old, false);
        await AddAsync(shop, new("Musim", "Season", FieldType.Choice, true, "Hujan, Kemarau"));
        Assert.Equal(1, Assert.Single(await ListAsync(shop)).Missing);

        Expect.Fails(await db.Items.SetActiveAsync(shop.Owner.Caller, shop.Id, old, true), "extra_first");
        await DescribeAsync(shop, "LAMA-1", ("musim", "Hujan"));
        Assert.Null((await db.Items.SetActiveAsync(shop.Owner.Caller, shop.Id, old, true)).Result.Error);

        var medium = await shop.SkuAsync("KAOS-M");
        async Task<string?> AddLargeAsync() => (await db.Items.AddVariantsAsync(shop.Owner.Caller, shop.Id, medium, "KAOS", new Dictionary<string, string> { ["size"] = "L" })).Result.Error?.Code;
        Assert.Equal("extra_first", await AddLargeAsync());
        await DescribeAsync(shop, "KAOS-M", ("musim", "Kemarau"));
        Assert.Null(await AddLargeAsync());
        Assert.Equal("Kemarau", await ValueAsync(shop, "KAOS-L"));
    }

    [Fact]
    public async Task Staff_read_the_note_where_they_look_up_stock_and_only_owners_change_it()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 0)]);
        var field = await AddAsync(shop, new("Rak", null, FieldType.Text, false, null));
        await DescribeAsync(shop, "AA-01", ("rak", "B3"));
        var sari = await db.JoinAsync(shop.Owner, shop.Id, "Sari", Roles.Clerk, shop.Site);
        var sku = await shop.SkuAsync("AA-01");
        Assert.Equal("B3", Assert.Single((await db.Stock.ItemAsync(sari.Caller, shop.Id, sku, shop.Site)).Result.Value.Extras).Value);
        Expect.Fails(await db.Items.DescribeAsync(sari.Caller, shop.Id, sku, new Dictionary<string, string> { ["rak"] = "C1" }), "permission_needed");
        Expect.Fails(await db.Fields.ListAsync(sari.Caller, shop.Id), "permission_needed");
        Expect.Fails(await db.Fields.FillAsync(sari.Caller, shop.Id, field, new Dictionary<Guid, string> { [sku] = "C1" }), "permission_needed");
    }

    [Fact]
    public async Task A_business_has_a_limited_number_of_clearly_named_fields()
    {
        var shop = await Shop.OpenAsync(db);
        Expect.Fails(await SaveAsync(shop, null, new(" ", null, FieldType.Text, false, null)), "extra_name");
        Expect.Fails(await SaveAsync(shop, null, new("Rute", null, FieldType.Choice, false, "Utara, utara")), "extra_choices");
        for (var i = 1; i < ExtraFields.MostFields; i++) await AddAsync(shop, new($"Data {i}", null, FieldType.Text, false, null));
        Expect.Fails(await SaveAsync(shop, null, new("Lain", "data 4", FieldType.Text, false, null)), "extra_name_taken");
        // Two people take the last place at once.
        var last = await Task.WhenAll(SaveAsync(shop, null, new("A", null, FieldType.Text, false, null)), SaveAsync(shop, null, new("B", null, FieldType.Text, false, null)));
        Assert.Equal("extra_full", Assert.Single(last, r => !r.Ok).Error!.Code);
    }

    [Theory]
    [InlineData("UPDATE adastok.field_definitions SET key = 'other'", PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData("UPDATE adastok.field_definitions SET type = 'date'", PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData("DELETE FROM adastok.field_definitions", PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData("UPDATE adastok.skus SET extras = '[1]'", PostgresErrorCodes.CheckViolation)]
    public async Task The_database_keeps_keys_and_types_as_they_were_created(string sql, string state)
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 0)]);
        await AddAsync(shop, new("Rak", null, FieldType.Text, false, null));
        await using var connection = await db.OpenAsync(db.AppConnection);
        await using var transaction = await connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{shop.Id}', true)", connection).ExecuteNonQueryAsync();
        Assert.Equal(state, (await Assert.ThrowsAsync<PostgresException>(() => new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync())).SqlState);
    }

    private async Task<Core.Outcome<Guid>> SaveAsync(Shop shop, Guid? field, FieldForm form) => (await db.Fields.SaveAsync(shop.Owner.Caller, shop.Id, field, form)).Result;
    private async Task<Guid> AddAsync(Shop shop, FieldForm form) => (await SaveAsync(shop, null, form)).Value;
    private async Task<IReadOnlyList<FieldView>> ListAsync(Shop shop) => [.. (await db.Fields.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Fields.Where(f => f.Active)];
    private async Task<Core.Outcome<int>> FillAsync(Shop shop, Guid field, params (Guid Sku, string Typed)[] rows) => (await db.Fields.FillAsync(shop.Owner.Caller, shop.Id, field, rows.ToDictionary(r => r.Sku, r => r.Typed))).Result;
    private async Task<string?> ValueAsync(Shop shop, string code) => (await db.Items.GetAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync(code))).Result.Value.Extras.Single().Value;
    private async Task<Core.Outcome<bool>> DescribeAsync(Shop shop, string code, params (string Key, string Value)[] typed) =>
        (await db.Items.DescribeAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync(code), typed.ToDictionary(t => t.Key, t => t.Value))).Result;
    private async Task<Core.Outcome<Guid>> AddItemAsync(Shop shop, string code, params (string Key, string Value)[] typed) =>
        (await db.Items.AddAsync(shop.Owner.Caller, shop.Id, new(code, null, code, "piece", 0, Extras: typed.ToDictionary(t => t.Key, t => t.Value)))).Result;
}
