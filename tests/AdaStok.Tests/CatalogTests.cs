using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using Npgsql;

namespace AdaStok.Tests;

public sealed class PackMathTests
{
    [Theory]
    [InlineData("3", "12", 0, 0, "36")]        // three boxes of 12 pieces
    [InlineData("10", "24", 0, 0, "240")]
    [InlineData("1.25", "1000", 3, 0, "1250")] // 1.25 kg counted in grams
    [InlineData("1250", "1000", 3, 0, "1250000")]
    [InlineData("0", "12", 0, 0, "0")]
    [InlineData("0.5", "1.5", 1, 2, "0.75")]
    public void Converts_exactly(string entered, string factor, int entryScale, int baseScale, string expected) =>
        Assert.Equal(Number(expected), PackMath.ToBase(Number(entered), Number(factor), entryScale, baseScale).Value);

    [Theory]
    [InlineData("0.5", "12", 0, 0, "quantity_fraction")] // half a box
    [InlineData("0.0005", "1000", 4, 0, "quantity_fraction")]
    [InlineData("-1", "12", 0, 0, "quantity_negative")]
    [InlineData("99999999999999", "12", 0, 0, "quantity_range")]
    public void Refuses_what_it_would_have_to_round(string entered, string factor, int entryScale, int baseScale, string code) =>
        Expect.Fails(PackMath.ToBase(Number(entered), Number(factor), entryScale, baseScale), code);

    [Theory]
    [InlineData("12", 0, 0, null)]
    [InlineData("1000", 3, 0, null)]
    [InlineData("12.5", 0, 0, "factor_fraction")] // half a piece in every box
    [InlineData("12", 1, 0, "factor_fraction")]   // a tenth of a box is 1.2 pieces
    [InlineData("0", 0, 0, "factor_range")]
    [InlineData("0.0000001", 0, 6, "factor_range")]
    public void Checks_a_pack_size_before_it_is_saved(string factor, int entryScale, int baseScale, string? code) =>
        Assert.Equal(code, PackMath.CheckFactor(Number(factor), entryScale, baseScale)?.Code);

    [Fact]
    public void Printed_codes_are_valid_and_keep_their_sequence()
    {
        Assert.Equal("2000000000015", Ean13.FromSequence(1));
        // The published example for this symbology: 4006381333931.
        Assert.True(Ean13.IsValid("4006381333931"));
        Assert.False(Ean13.IsValid("4006381333932"));
        Assert.Equal("10100011010100111010111101111010001001011001101010100001010000101000010111010010000101100110101", Ean13.Bars("4006381333931"));
        Assert.Equal(987654321, Ean13.SequenceOf(Ean13.FromSequence(987654321)));
        Assert.Equal(95, Ean13.Bars(Ean13.FromSequence(42)).Length);
    }

    private static decimal Number(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class NumberTests
{
    [Theory]
    [InlineData("1250", "id-ID", "1250")]
    [InlineData("1.250", "id-ID", "1250")]
    [InlineData("1,250", "id-ID", "1.25")]
    [InlineData("1.250,5", "id-ID", "1250.5")]
    [InlineData("1,250", "en", "1250")]
    [InlineData("1.250", "en", "1.25")]
    [InlineData(" 007 ", "en", "7")]
    public void Reads_the_same_text_by_the_format_of_the_business(string text, string locale, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Core.Numbers.Parse(text, locale));

    [Theory]
    [InlineData("12.5", "id-ID")]
    [InlineData("12,50,0", "id-ID")]
    [InlineData("1,25", "en")]
    [InlineData("1.250.000", "en")]
    [InlineData("-3", "en")]
    [InlineData("1e3", "en")]
    [InlineData("12 pcs", "en")]
    [InlineData("=1+1", "en")]
    [InlineData("", "en")]
    [InlineData(null, "en")]
    public void Refuses_text_it_would_have_to_guess_at(string? text, string locale) => Assert.Null(Core.Numbers.Parse(text, locale));

    [Fact]
    public void Writes_what_it_can_read_back()
    {
        foreach (var locale in BusinessSettings.Locales)
            foreach (var value in new[] { 0m, 12m, 1250.5m, 1234567.000001m })
                Assert.Equal(value, Core.Numbers.Parse(Core.Numbers.Format(value, locale), locale));
    }
}

public sealed class CatalogTests(TestDatabase db)
{
    [Fact]
    public async Task The_same_barcode_means_twelve_in_one_business_and_twenty_four_in_another()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (shop, distributor) = (await db.NewBusinessAsync(ani), await db.NewBusinessAsync(budi, template: "wholesale"));
        await AddBatteryAsync(ani, shop, 12);
        var carton = await AddBatteryAsync(budi, distributor, 24);

        Assert.Equal(12, (await ScanAsync(ani, shop, "001200")).Pack.Factor);
        Assert.Equal(24, (await ScanAsync(budi, distributor, "001200")).Pack.Factor);
        Assert.Equal(1, (await ScanAsync(ani, shop, "aa-01")).Pack.Factor);
        // A leading zero is part of the code.
        Assert.Empty((await db.Items.FindAsync(ani.Caller, shop, "1200")).Result.Value.Exact);
        Expect.Fails(await db.Items.GetAsync(ani.Caller, shop, carton), "not_found");
        Expect.Fails(await db.Items.FindAsync(budi.Caller, shop, "001200"), "not_found");
    }

    [Fact]
    public async Task A_new_box_size_with_the_same_printed_code_stops_for_a_choice_until_the_old_boxes_are_gone()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var item = await AddBatteryAsync(ani, shop, 12);
        var old = (await PacksAsync(ani, shop, item)).Single(p => !p.IsBase);

        Expect.Fails(await db.Items.ResizeAsync(ani.Caller, shop, item, old.Id, 12, true), "factor_same");
        var next = (await db.Items.ResizeAsync(ani.Caller, shop, item, old.Id, 10, sameCodes: true)).Result.Value;
        var choice = (await db.Items.FindAsync(ani.Caller, shop, "001200")).Result.Value.Exact;
        Assert.Equal([10m, 12m], choice.Select(m => m.Pack.Factor));
        Assert.Equal([false, true], choice.Select(m => m.Pack.RetiredAt is not null));

        var packs = await PacksAsync(ani, shop, item);
        Assert.Equal(old.Id, packs.Single(p => p.Id == next).ReplacesId);
        Assert.Equal(12, packs.Single(p => p.Id == old.Id).Factor);
        Expect.Fails(await db.Items.ResizeAsync(ani.Caller, shop, item, old.Id, 8, true), "pack_fixed");

        // Relabel an old box, then stop using the shared code for it.
        var label = (await db.Items.IssueCodeAsync(ani.Caller, shop, item, old.Id)).Result.Value;
        await db.Items.EndCodeAsync(ani.Caller, shop, item, packs.Single(p => p.Id == old.Id).Codes.Single(c => c.Code == "001200").Id);
        Assert.Equal(10, (await ScanAsync(ani, shop, "001200")).Pack.Factor);
        Assert.Equal(12, (await ScanAsync(ani, shop, label)).Pack.Factor);
    }

    [Fact]
    public async Task Two_people_changing_the_same_box_at_once_produce_one_new_size()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var item = await AddBatteryAsync(ani, shop, 12);
        var box = (await PacksAsync(ani, shop, item)).Single(p => !p.IsBase).Id;
        var results = await Task.WhenAll(new[] { 10m, 8m, 6m }.Select(size => db.Items.ResizeAsync(ani.Caller, shop, item, box, size, false)));
        Assert.Equal(1, results.Count(r => r.Result.Ok));
        Assert.Equal(2, (await PacksAsync(ani, shop, item)).Count(p => p.RetiredAt is null));
    }

    [Fact]
    public async Task Sharing_a_supplier_code_must_be_confirmed_and_our_own_codes_are_never_shared_or_reused()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var battery = await AddBatteryAsync(ani, shop, 12);
        var cable = (await db.Items.AddAsync(ani.Caller, shop, new("Kabel USB", null, "USB-01", "piece", 0))).Result.Value;
        var piece = (await PacksAsync(ani, shop, cable)).Single().Id;

        var refused = await db.Items.AddCodeAsync(ani.Caller, shop, cable, piece, "001200", shared: false);
        Expect.Fails(refused, "code_shared");
        Assert.Equal(["AA-01 Dus (12)"], refused.Result.Error!.Names);
        Assert.True((await db.Items.AddCodeAsync(ani.Caller, shop, cable, piece, "001200", shared: true)).Result.Ok);
        Assert.Equal(2, (await db.Items.FindAsync(ani.Caller, shop, "001200")).Result.Value.Exact.Count);

        var own = (await db.Items.IssueCodeAsync(ani.Caller, shop, cable, piece)).Result.Value;
        Assert.Equal(own, (await db.Items.IssueCodeAsync(ani.Caller, shop, cable, piece)).Result.Value);
        var box = (await PacksAsync(ani, shop, battery)).Single(p => !p.IsBase).Id;
        Expect.Fails(await db.Items.AddCodeAsync(ani.Caller, shop, battery, box, own, shared: true), "code_is_internal");
        await db.Items.EndCodeAsync(ani.Caller, shop, cable, (await PacksAsync(ani, shop, cable)).Single().Codes.Single(c => c.Code == own).Id);
        Expect.Fails(await db.Items.AddCodeAsync(ani.Caller, shop, battery, box, own, shared: true), "code_is_internal");
        Assert.NotEqual(own, (await db.Items.IssueCodeAsync(ani.Caller, shop, cable, piece)).Result.Value);
    }

    [Fact]
    public async Task Codes_issued_at_the_same_moment_are_all_different_and_skip_a_supplier_code_that_looks_like_ours()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani, template: "clothing");
        await db.Items.AddAsync(ani.Caller, shop, new("Kaos", null, "K", "piece", 0, new Dictionary<string, string> { ["size"] = "S,M,L,XL,XXL,3XL" }));
        var rows = (await db.Items.FindAsync(ani.Caller, shop, null)).Result.Value.Similar;
        var packs = new List<(Guid Item, Guid Pack)>();
        foreach (var row in rows) packs.Add((row.Id, (await PacksAsync(ani, shop, row.Id)).Single().Id));
        await db.Items.AddCodeAsync(ani.Caller, shop, packs[0].Item, packs[0].Pack, Ean13.FromSequence(2), shared: false);

        // Retries are bounded, so issue in pairs, as two people at two counters would.
        var issued = new List<string>();
        foreach (var pair in packs.Chunk(2))
            issued.AddRange((await Task.WhenAll(pair.Select(p => db.Items.IssueCodeAsync(ani.Caller, shop, p.Item, p.Pack)))).Select(r => r.Result.Value));
        Assert.Equal(packs.Count, issued.Distinct().Count());
        Assert.DoesNotContain(Ean13.FromSequence(2), issued);
        Assert.All(issued, code => Assert.True(Ean13.IsValid(code)));
    }

    [Fact]
    public async Task Sizes_and_colors_make_one_sku_each_and_a_repeat_is_recognized_whatever_the_spelling()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani, template: "clothing");
        var first = (await db.Items.AddAsync(ani.Caller, shop, new("Kaos polos", "Atasan", "kaos", "piece", 0,
            new Dictionary<string, string> { ["color"] = "Merah, Biru", ["size"] = "M, L, l" }))).Result.Value;
        Assert.Equal(["KAOS-L-BIRU", "KAOS-L-MERAH", "KAOS-M-BIRU", "KAOS-M-MERAH"], await CodesAsync(ani, shop, "kaos"));
        Assert.Equal(["KAOS-L-BIRU"], await CodesAsync(ani, shop, "polos biru l kaos-l"));

        Expect.Fails(await db.Items.AddVariantsAsync(ani.Caller, shop, first, "NEW", Options(" m ", "MERAH")), "variants_exist");
        Expect.Fails(await db.Items.AddVariantsAsync(ani.Caller, shop, first, "KAOS", Options("", "Merah")), "option_required");
        Assert.Equal(2, (await db.Items.AddVariantsAsync(ani.Caller, shop, first, "KAOS", Options("M, L", "Hijau, biru"))).Result.Value);
        Assert.Equal(5, (await db.Items.GetAsync(ani.Caller, shop, first)).Result.Value.Siblings.Count);

        static Dictionary<string, string> Options(string size, string color) => new() { ["size"] = size, ["color"] = color };
    }

    [Fact]
    public async Task Archiving_keeps_the_item_findable_and_a_replacement_variant_blocks_restoring_it()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani, template: "clothing");
        var first = (await db.Items.AddAsync(ani.Caller, shop, new("Kaos", null, "K", "piece", 0, new Dictionary<string, string> { ["size"] = "M" }))).Result.Value;
        await db.Items.SetActiveAsync(ani.Caller, shop, first, false);
        Assert.False((await ScanAsync(ani, shop, "K-M")).Item.Active);
        Assert.Equal(1, (await db.Items.AddVariantsAsync(ani.Caller, shop, first, "K2", new Dictionary<string, string> { ["size"] = "m" })).Result.Value);
        Expect.Fails(await db.Items.SetActiveAsync(ani.Caller, shop, first, true), "variant_exists");
    }

    [Theory]
    [InlineData("", "A", "piece", 0, "item_name_required")]
    [InlineData("Barang", "", "piece", 0, "sku_format")]
    [InlineData("Barang", "é1", "piece", 0, "sku_format")]
    [InlineData("Barang", "A", "box", 0, "unit_required")]
    [InlineData("Barang", "A", "piece", 1, "scale_range")]
    public async Task Incomplete_items_are_refused(string name, string code, string unit, int scale, string error)
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        Expect.Fails(await db.Items.AddAsync(ani.Caller, shop, new(name, null, code, unit, scale)), error);
    }

    [Fact]
    public async Task A_refused_item_leaves_nothing_behind()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        await AddBatteryAsync(ani, shop, 12);
        Expect.Fails(await db.Items.AddAsync(ani.Caller, shop, new("Lain", null, "aa-01", "piece", 0)), "sku_taken");
        Expect.Fails(await db.Items.AddAsync(ani.Caller, shop, new("Lain", null, "L-1", "piece", 0, null, "Dus", 12.5m)), "factor_fraction");
        Expect.Fails(await db.Items.AddAsync(ani.Caller, shop, new("Lain", null, "L-1", "piece", 0, null, "Dus", 12, "001200")), "code_shared");
        Expect.Fails(await db.Items.AddAsync(ani.Caller, shop, new("Lain", null, "L-1", "piece", 0, new Dictionary<string, string> { ["size"] = "M" })), "variants_off");
        Assert.Equal(["AA-01"], (await db.Items.FindAsync(ani.Caller, shop, null)).Result.Value.Similar.Select(i => i.Code));
    }

    [Fact]
    public async Task Staff_look_items_up_but_only_the_owner_edits_and_a_switched_off_catalog_is_closed()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var item = await AddBatteryAsync(ani, shop, 12);
        var citra = await db.JoinAsync(ani, shop, "Citra", Roles.Clerk);
        Assert.Equal(12, (await ScanAsync(citra, shop, "001200")).Pack.Factor);
        Expect.Fails(await db.Items.RenameAsync(citra.Caller, shop, item, "X", null, "X"), "permission_needed");
        Expect.Fails(await db.Items.AddVariantsAsync(ani.Caller, shop, item, "X", new Dictionary<string, string>()), "module_off");
    }

    [Theory]
    [InlineData("UPDATE adastok.packs SET factor = 10")]
    [InlineData("UPDATE adastok.packs SET label = 'x'")]
    [InlineData("UPDATE adastok.skus SET base_unit = 'g'")]
    [InlineData("UPDATE adastok.item_codes SET code = '1'")]
    [InlineData("DELETE FROM adastok.item_codes")]
    public async Task The_app_login_cannot_change_what_a_pack_or_code_meant(string sql)
    {
        await using var connection = await db.OpenAsync(db.AppConnection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Browsing_pages_through_every_item_once()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani, template: "clothing");
        await db.Items.AddAsync(ani.Caller, shop, new("Kaos", null, "K", "piece", 0, new Dictionary<string, string> { ["size"] = string.Join(',', Enumerable.Range(1, 60)) }));
        var first = (await db.Items.FindAsync(ani.Caller, shop, null)).Result.Value;
        var second = (await db.Items.FindAsync(ani.Caller, shop, null, first.NextAfter)).Result.Value;
        Assert.Equal((50, 10, null), (first.Similar.Count, second.Similar.Count, second.NextAfter));
        Assert.Equal(60, first.Similar.Concat(second.Similar).Select(i => i.Id).Distinct().Count());
    }

    private async Task<Guid> AddBatteryAsync(Person owner, Guid business, decimal size) =>
        (await db.Items.AddAsync(owner.Caller, business, new("Baterai AA", "Baterai", "AA-01", "piece", 0, null, "Dus", size, "001200"))).Result.Value;

    private async Task<IReadOnlyList<PackView>> PacksAsync(Person person, Guid business, Guid item) => (await db.Items.GetAsync(person.Caller, business, item)).Result.Value.Packs;
    private async Task<Match> ScanAsync(Person person, Guid business, string code) => Assert.Single((await db.Items.FindAsync(person.Caller, business, code)).Result.Value.Exact);
    private async Task<IEnumerable<string>> CodesAsync(Person person, Guid business, string text) => (await db.Items.FindAsync(person.Caller, business, text)).Result.Value.Similar.Select(i => i.Code);
}
