using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using AdaStok.Core.Access;
using AdaStok.Core.Imports;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Imports;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Npgsql;
using Sheet = AdaStok.Infrastructure.Imports.Sheet;

namespace AdaStok.Tests;

public sealed class SheetReaderTests
{
    [Fact]
    public void Reads_quotes_line_breaks_and_leading_zeros_and_keeps_real_line_numbers()
    {
        var sheet = Csv("Kode,Nama\r\n001200,\"Baterai, \"\"AA\"\"\nisi 12\"\r\n\r\n007,Kabel\r\n");
        Assert.Equal(["Kode", "Nama"], sheet.Headers);
        Assert.Equal([(2, "001200"), (5, "007")], sheet.Rows.Select(r => (r.RowNo, r.Cells[0])));
        Assert.Equal("Baterai, \"AA\"isi 12", sheet.Rows[0].Cells[1]);
    }

    [Theory]
    [InlineData("Kode;Jumlah\nA;1,5", ';')]
    [InlineData("Kode\tJumlah\nA\t1,5", '\t')]
    public void Finds_the_separator_that_Excel_used(string text, char _) => Assert.Equal(["A", "1,5"], Csv(text).Rows[0].Cells);

    [Fact]
    public void Reads_older_windows_text_and_a_byte_order_mark()
    {
        Assert.Equal("Café", Read([.. Encoding.Latin1.GetBytes("Kode,Nama\nA,Café")]).Rows[0].Cells[1]);
        Assert.Equal("Kode", Read([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Kode,Nama\nA,B")]).Headers[0]);
    }

    [Fact]
    public void Reads_a_workbook_with_gaps_numbers_formulas_and_a_second_sheet()
    {
        var sheet = Read(Workbook(false, ["Kode", "Qty", "Satuan"], ["001200", 0.1 + 0.2, null], ["B", "=1+1", "pcs"]), "a.xlsx");
        Assert.Equal(("Stok", "Lama"), (sheet.Name, Assert.Single(sheet.Ignored)));
        Assert.Equal(["001200", "0.3", ""], sheet.Rows[0].Cells);
        Assert.Equal(["tnt", "tft"], sheet.Rows.Select(r => r.Kinds));
    }

    [Fact]
    public void Refuses_files_it_cannot_trust()
    {
        Fails([], "a.csv", "file_empty");
        Fails(Encoding.UTF8.GetBytes("Kode,Qty"), "a.csv", "file_empty");
        Fails(new byte[SheetReader.MostBytes + 1], "a.csv", "file_large");
        Fails([0xD0, 0xCF, 0x11, 0xE0, 0, 0], "a.xls", "file_type");
        Fails(Workbook(false, ["Kode"], ["A"]), "a.csv", "file_type");
        Fails(Encoding.UTF8.GetBytes("Kode,Qty\nA,1"), "a.xlsx", "file_type");
        Fails(Encoding.UTF8.GetBytes("Kode,Qty\nA,\"1"), "a.csv", "file_unreadable");
        Fails(Workbook(true, ["Kode"], ["A"]), "a.xlsx", "file_macros");
        Fails(Encoding.UTF8.GetBytes("Kode\n" + string.Concat(Enumerable.Repeat("A\n", SheetReader.MostRows + 1))), "a.csv", "file_rows");
        Fails(Encoding.UTF8.GetBytes(string.Join(',', Enumerable.Range(0, 41)) + "\n" + string.Join(',', Enumerable.Range(0, 41))), "a.csv", "file_columns");
        Fails(Bomb(), "a.xlsx", "file_large");
        Fails([(byte)'P', (byte)'K', 3, 4, 1, 2, 3], "a.xlsx", "file_unreadable");

        static void Fails(byte[] file, string name, string code) => Expect.Fails(SheetReader.Read(file, name), code);
    }

    private static Sheet Csv(string text) => Read(Encoding.UTF8.GetBytes(text));
    private static Sheet Read(byte[] file, string name = "a.csv") => SheetReader.Read(file, name).Value;

    /// <summary>A few kilobytes that claim to unpack to more than the limit.</summary>
    private static byte[] Bomb()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var entry = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.SmallestSize).Open())
            for (var i = 0; i < 90; i++) entry.Write(new byte[1024 * 1024]);
        return stream.ToArray();
    }

    internal static byte[] Workbook(bool macros, params object?[][] rows)
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, macros ? SpreadsheetDocumentType.MacroEnabledWorkbook : SpreadsheetDocumentType.Workbook))
        {
            var book = document.AddWorkbookPart();
            var sheets = new Sheets();
            foreach (var (name, id) in new[] { ("Stok", 1u), ("Lama", 2u) })
            {
                var part = book.AddNewPart<WorksheetPart>();
                var data = new SheetData();
                for (var r = 0; r < rows.Length; r++)
                {
                    var row = new Row { RowIndex = (uint)r + 1 };
                    for (var c = 0; c < rows[r].Length; c++)
                    {
                        if (rows[r][c] is not { } value) continue;
                        var cell = new Cell { CellReference = $"{(char)('A' + c)}{r + 1}" };
                        if (value is string text && text.StartsWith('=')) (cell.CellFormula, cell.CellValue) = (new(text[1..]), new("2"));
                        else if (value is string plain) (cell.DataType, cell.InlineString) = (CellValues.InlineString, new(new Text(plain)));
                        else cell.CellValue = new(Convert.ToDouble(value));
                        row.Append(cell);
                    }
                    data.Append(row);
                }
                part.Worksheet = new(data);
                sheets.Append(new DocumentFormat.OpenXml.Spreadsheet.Sheet { Name = name, SheetId = id, Id = book.GetIdOfPart(part) });
            }
            book.Workbook = new(sheets);
            if (macros) book.AddNewPart<VbaProjectPart>().FeedData(new MemoryStream([1, 2, 3]));
        }
        return stream.ToArray();
    }
}

public sealed class ImportTests(TestDatabase db)
{
    private const string SampleFile = """
        SourceLine,Kode,Nama Barang,Gudang,Qty,Satuan
        A-01,AA-01,Baterai AA,JKT,10,
        A-02,USB-01,Kabel USB,JKT,8,pcs
        A-02,USB-01,Kabel USB,JKT,8,pcs
        A-03,NOTE-01,Buku catatan,JKT,3,box
        """;
    private static readonly DateOnly Counted = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));

    [Fact]
    public async Task The_sample_shop_file_ends_with_120_batteries_8_cables_and_30_notebooks()
    {
        var (ani, shop) = await SampleShopAsync();
        var job = await UploadAsync(ani, shop, SampleFile);
        var start = await ViewAsync(ani, shop, job);
        Assert.Equal(6, start.Suggested.Columns.Count);
        Assert.Null(start.Review);
        Assert.True((await db.Imports.MapAsync(ani.Caller, shop, job, start.Suggested)).Result.Ok);

        // Before anything is resolved: the missing unit is held, both copies of A-02 are held, the notebooks are ready.
        var first = (await ViewAsync(ani, shop, job)).Review!;
        Assert.Equal(["unit_missing", "line_repeated", "line_repeated", null], first.Rows.Select(r => r.Problem));
        Expect.Fails(await db.Imports.SaveAsync(ani.Caller, shop, job, (await ViewAsync(ani, shop, job)).Version), "import_unresolved");

        var box = first.Rows[0].Item!.Packs.Single(p => p.Factor == 12).Id;
        Expect.Fails(await db.Imports.DecideAsync(ani.Caller, shop, job, 2, new(RowDecision.Fix, PackId: box)), "note_required");
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, job, 2, new(RowDecision.Fix, PackId: box, Note: "Dihitung ulang: 10 dus")));
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, job, 4, new(RowDecision.Exclude, Note: "Baris terekspor dua kali")));

        var view = await ViewAsync(ani, shop, job);
        Assert.Equal((4, 1, 3, 0), (view.Review!.Rows.Count, view.Review.Excluded, view.Review.Ready, view.Review.Blocked.Count()));
        Assert.Equal([("AA-01", 120m), ("NOTE-01", 30m), ("USB-01", 8m)], view.Review.Positions.Select(p => (p.Item.Code, p.Total)));
        Expect.Fails(await db.Imports.SaveAsync(ani.Caller, shop, job, view.Version - 1), "import_changed");
        Assert.Equal(3, (await db.Imports.SaveAsync(ani.Caller, shop, job, view.Version)).Result.Value);

        // The same file again leads back to this import and adds nothing.
        Assert.Equal(new Uploaded(job, true), (await db.Imports.UploadAsync(ani.Caller, shop, Encoding.UTF8.GetBytes(SampleFile), "again.csv", Counted)).Result.Value);
        Expect.Fails(await db.Imports.SaveAsync(ani.Caller, shop, job, view.Version + 1), "import_closed");
    }

    [Fact]
    public async Task A_corrected_file_after_saving_is_a_comparison_and_never_a_second_opening()
    {
        var (ani, shop) = await SampleShopAsync();
        await SaveAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nAA-01,JKT,10,box\nUSB-01,JKT,8,pcs");
        var changed = await MappedAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nUSB-01,JKT,8,pcs\nAA-01,JKT,125,pcs\nNOTE-01,JKT,3,box");
        var view = await ViewAsync(ani, shop, changed);
        Assert.Equal([("AA-01", 125m, 120m), ("NOTE-01", 30m, null), ("USB-01", 8m, (decimal?)8m)], view.Review!.Positions.Select(p => (p.Item.Code, p.Total, p.Saved)));
        Expect.Fails(await db.Imports.SaveAsync(ani.Caller, shop, changed, view.Version), "import_unresolved");

        Assert.Equal(2, (await db.Imports.SkipCountedAsync(ani.Caller, shop, changed, "Sudah dihitung")).Result.Value);
        view = await ViewAsync(ani, shop, changed);
        Assert.Equal(["NOTE-01"], view.Review!.Positions.Select(p => p.Item.Code));
        Assert.Equal(1, (await db.Imports.SaveAsync(ani.Caller, shop, changed, view.Version)).Result.Value);
    }

    [Fact]
    public async Task Two_files_saving_the_same_item_at_once_fix_one_opening()
    {
        var (ani, shop) = await SampleShopAsync();
        var jobs = new[] { await MappedAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nAA-01,JKT,1,box"), await MappedAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nAA-01,JKT,2,box") };
        var results = await Task.WhenAll(jobs.Select(j => db.Imports.SaveAsync(ani.Caller, shop, j, 2)));
        Assert.Equal(1, results.Count(r => r.Result.Ok));
        Expect.Fails(results.Single(r => !r.Result.Ok), "import_unresolved");
    }

    [Fact]
    public async Task The_same_build_reads_a_distributor_file_by_case_size_and_a_second_site()
    {
        var budi = await db.NewPersonAsync("Budi");
        var business = await db.NewBusinessAsync(budi, template: "wholesale");
        await db.Sites.AddAsync(budi.Caller, business, "BDG", "Bandung");
        await AddAsync(budi, business, "AA-01", "Carton", 24);
        var job = await MappedAsync(budi, business, "Description,SKU,Cases,UnitsPerCase,Warehouse\nAA battery,AA-01,2,24,JKT\nAA battery,AA-01,8,1,BDG\nAA battery,AA-01,1,12,BDG");
        var review = (await ViewAsync(budi, business, job)).Review!;
        Assert.Equal([null, null, "pack_size_mismatch"], review.Rows.Select(r => r.Problem));
        Assert.Equal([("BDG", 8m), ("JKT", 48m)], review.Positions.Select(p => (p.Site.Code, p.Total)));

        // The next file with these headers starts from the confirmed mapping.
        var next = await UploadAsync(budi, business, "Description,SKU,Cases,UnitsPerCase,Warehouse\nAA battery,AA-01,3,24,JKT");
        Assert.Equal((await ViewAsync(budi, business, job)).Mapping!.Columns.OrderBy(c => c.Key), (await ViewAsync(budi, business, next)).Suggested.Columns.OrderBy(c => c.Key));
    }

    [Fact]
    public async Task One_and_a_quarter_kilos_or_twelve_hundred_fifty_depends_only_on_the_confirmed_format()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var rice = (await db.Items.AddAsync(ani.Caller, shop, new("Beras", null, "BERAS", "g", 0))).Result.Value;
        await OkAsync(db.Items.AddPackAsync(ani.Caller, shop, rice, "kg", 1000, 3));
        await AddAsync(ani, shop, "AA-01", "Dus", 12);
        var job = await UploadAsync(ani, shop, "Kode,Qty,Satuan\nBERAS,\"1,250\",kg\nAA-01,\"1,250\",pcs");
        foreach (var (locale, grams, piece) in new[] { ("id-ID", 1250m, "quantity_fraction"), ("en", 1_250_000m, null) })
        {
            var suggested = (await ViewAsync(ani, shop, job)).Suggested;
            await OkAsync(db.Imports.MapAsync(ani.Caller, shop, job, suggested with { Locale = locale }));
            var rows = (await ViewAsync(ani, shop, job)).Review!.Rows;
            Assert.Equal((grams, piece), (rows[0].Base, rows[1].Problem));
        }
    }

    [Fact]
    public async Task Every_kind_of_unclear_row_is_held_with_its_own_reason()
    {
        var (ani, shop) = await SampleShopAsync();
        var battery = (await db.Items.FindAsync(ani.Caller, shop, "AA-01")).Result.Value.Exact[0].Item.Id;
        var box = (await db.Items.GetAsync(ani.Caller, shop, battery)).Result.Value.Packs.Single(p => !p.IsBase).Id;
        await OkAsync(db.Items.ResizeAsync(ani.Caller, shop, battery, box, 10, false));
        await OkAsync(db.Items.SetActiveAsync(ani.Caller, shop, (await db.Items.FindAsync(ani.Caller, shop, "NOTE-01")).Result.Value.Exact[0].Item.Id, false));
        var job = await MappedAsync(ani, shop, """
            Kode,Gudang,Qty,Satuan
            ,JKT,1,pcs
            NEW-1,JKT,1,pcs
            NOTE-01,JKT,1,pcs
            USB-01,,1,pcs
            USB-01,Gudang Baru,1,pcs
            USB-01,JKT,,pcs
            USB-01,JKT,satu,pcs
            USB-01,JKT,"1,5",pcs
            USB-01,JKT,-1,pcs
            USB-01,JKT,1,dus
            AA-01,JKT,1,box
            =A1,JKT,1,pcs
            USB-01,JKT,0,pcs
            """);
        var review = (await ViewAsync(ani, shop, job)).Review!;
        Assert.Equal(["code_missing", "item_unknown", "item_archived", "site_missing", "site_unknown", "quantity_missing", "quantity_unreadable", "quantity_fraction",
            "quantity_unreadable", "unit_unknown", "unit_ambiguous", "formula", null], review.Rows.Select(r => r.Problem));
        // Zero is a count. The empty cell above is not.
        Assert.Equal(0, Assert.Single(review.Positions).Total);

        await OkAsync(db.Imports.NameSiteAsync(ani.Caller, shop, job, "gudang baru", review.Rows[0].Site?.Id ?? (await ViewAsync(ani, shop, job)).Sites[0].Id));
        Assert.Equal(1, (await db.Imports.AddMissingItemsAsync(ani.Caller, shop, job)).Result.Value);
        review = (await ViewAsync(ani, shop, job)).Review!;
        Assert.Equal((null, null), (review.Rows[1].Problem, review.Rows[4].Problem));
    }

    [Fact]
    public async Task Equal_rows_without_line_numbers_wait_for_a_person_and_different_lines_are_added_up()
    {
        var (ani, shop) = await SampleShopAsync();
        var twins = await MappedAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nUSB-01,JKT,8,pcs\nUSB-01,JKT,8,buah\nUSB-01,JKT,5,pcs");
        Assert.Equal(["looks_repeated", "looks_repeated", null], (await ViewAsync(ani, shop, twins)).Review!.Rows.Select(r => r.Problem));
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, twins, 2, new(RowDecision.Confirm)));
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, twins, 3, new(RowDecision.Confirm)));
        Assert.Equal(21, Assert.Single((await ViewAsync(ani, shop, twins)).Review!.Positions).Total);
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, twins, 3, new(RowDecision.Undo)));
        Assert.Equal([null, "looks_repeated", null], (await ViewAsync(ani, shop, twins)).Review!.Rows.Select(r => r.Problem));

        var lines = await MappedAsync(ani, shop, "No,Kode,Gudang,Qty,Satuan\n1,USB-01,JKT,8,pcs\n2,USB-01,JKT,8,pcs");
        Assert.Equal([2, 3], Assert.Single((await ViewAsync(ani, shop, lines)).Review!.Positions).RowNos);
    }

    [Fact]
    public async Task A_saved_count_keeps_its_meaning_after_the_catalog_changes_and_can_be_reopened_with_a_reason()
    {
        var (ani, shop) = await SampleShopAsync();
        var job = await SaveAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nAA-01,JKT,10,box");
        var item = (await db.Items.FindAsync(ani.Caller, shop, "AA-01")).Result.Value.Exact[0].Item.Id;
        var box = (await db.Items.GetAsync(ani.Caller, shop, item)).Result.Value.Packs.Single(p => !p.IsBase).Id;
        await OkAsync(db.Items.ResizeAsync(ani.Caller, shop, item, box, 10, false));
        await OkAsync(db.Items.RenameAsync(ani.Caller, shop, item, "Baterai", null, "BAT-AA"));
        Assert.Equal(120, Assert.Single((await ViewAsync(ani, shop, job)).Review!.Positions).Total);

        Expect.Fails(await db.Imports.ReopenAsync(ani.Caller, shop, job, " "), "note_required");
        await OkAsync(db.Imports.ReopenAsync(ani.Caller, shop, job, "Salah hitung"));
        await OkAsync(db.Imports.DiscardAsync(ani.Caller, shop, job));
        // The position is free again, and so is the file.
        Assert.False((await db.Imports.UploadAsync(ani.Caller, shop, Encoding.UTF8.GetBytes("Kode,Gudang,Qty,Satuan\nAA-01,JKT,10,box"), "a.csv", Counted)).Result.Value.SeenBefore);
    }

    [Fact]
    public async Task Someone_else_must_take_a_draft_over_with_a_reason_before_changing_it()
    {
        var (ani, shop) = await SampleShopAsync();
        var budi = await db.JoinAsync(ani, shop, "Budi", Roles.Owner);
        var citra = await db.JoinAsync(ani, shop, "Citra", Roles.Clerk);
        var job = await MappedAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nAA-01,JKT,10,");
        var refused = await db.Imports.DecideAsync(budi.Caller, shop, job, 2, new(RowDecision.Exclude, Note: "x"));
        Expect.Fails(refused, "import_held");
        Assert.Equal(["Ani"], refused.Result.Error!.Names);
        Expect.Fails(await db.Imports.GetAsync(citra.Caller, shop, job), "permission_needed");

        Expect.Fails(await db.Imports.TakeOverAsync(budi.Caller, shop, job, ""), "note_required");
        await OkAsync(db.Imports.TakeOverAsync(budi.Caller, shop, job, "Ani pulang"));
        await OkAsync(db.Imports.DecideAsync(budi.Caller, shop, job, 2, new(RowDecision.Exclude, Note: "x")));
        Expect.Fails(await db.Imports.DecideAsync(ani.Caller, shop, job, 2, new(RowDecision.Undo)), "import_held");
        var handover = (await db.History.ListAsync(ani.Caller, shop, null)).Result.Value.Events.Single(e => e.Action == "import.taken_over");
        Assert.Equal(("Budi", "Ani", "Ani pulang", "2"), (handover.Actor, handover.Details["from"], handover.Details["note"], handover.Details["version"]));
    }

    [Fact]
    public async Task Another_business_sees_none_of_it_and_the_evidence_cannot_be_edited()
    {
        var (ani, shop) = await SampleShopAsync();
        var (budi, other) = await SampleShopAsync();
        var job = await MappedAsync(ani, shop, "Kode,Gudang,Qty,Satuan\nAA-01,JKT,10,");
        Expect.Fails(await db.Imports.GetAsync(budi.Caller, shop, job), "not_found");
        Expect.Fails(await db.Imports.GetAsync(budi.Caller, other, job), "not_found");
        var foreignPack = (await db.Items.GetAsync(budi.Caller, other, (await db.Items.FindAsync(budi.Caller, other, "AA-01")).Result.Value.Exact[0].Item.Id)).Result.Value.Packs.Single(p => !p.IsBase).Id;
        Expect.Fails(await db.Imports.DecideAsync(ani.Caller, shop, job, 2, new(RowDecision.Fix, PackId: foreignPack, Note: "x")), "unit_unknown");
        Expect.Fails(await db.Imports.DecideAsync(ani.Caller, shop, job, 2, new(RowDecision.Fix, SiteId: (await ViewAsync(budi, other, await UploadAsync(budi, other, "Kode,Qty\nX,1"))).Sites[0].Id, Note: "x")), "site_required");

        await using var connection = await db.OpenAsync(db.AppConnection);
        foreach (var sql in new[] { "UPDATE adastok.import_rows SET cells = '{}'", "UPDATE adastok.opening_positions SET quantity = 1", "DELETE FROM adastok.import_rows" })
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync())).SqlState);
    }

    private async Task<(Person, Guid)> SampleShopAsync()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        await AddAsync(ani, shop, "AA-01", "Box", 12);
        await AddAsync(ani, shop, "USB-01", null, 0);
        await AddAsync(ani, shop, "NOTE-01", "Box", 10);
        return (ani, shop);
    }

    private async Task AddAsync(Person owner, Guid business, string code, string? pack, decimal size) =>
        Assert.True((await db.Items.AddAsync(owner.Caller, business, new(code, null, code, "piece", 0, null, pack, pack is null ? null : size))).Result.Ok);

    private async Task<Guid> UploadAsync(Person person, Guid business, string text) =>
        (await db.Imports.UploadAsync(person.Caller, business, Encoding.UTF8.GetBytes(text), "opening-review.csv", Counted)).Result.Value.JobId;

    private async Task<Guid> MappedAsync(Person person, Guid business, string text)
    {
        var job = await UploadAsync(person, business, text);
        await OkAsync(db.Imports.MapAsync(person.Caller, business, job, (await ViewAsync(person, business, job)).Suggested));
        return job;
    }

    private async Task<Guid> SaveAsync(Person person, Guid business, string text)
    {
        var job = await MappedAsync(person, business, text);
        Assert.True((await db.Imports.SaveAsync(person.Caller, business, job, 2)).Result.Ok);
        return job;
    }

    private async Task<JobView> ViewAsync(Person person, Guid business, Guid job) => (await db.Imports.GetAsync(person.Caller, business, job)).Result.Value;

    private static async Task OkAsync<T>(Task<Infrastructure.Tenancy.Visit<T>> change) => Assert.Null((await change).Result.Error);
}

/// <summary>Runs after everything else and by itself. A time limit says nothing while hundreds of tests share the machine.</summary>
[CollectionDefinition(Alone, DisableParallelization = true)]
public sealed class TimedTests { public const string Alone = "alone"; }

[Collection(TimedTests.Alone)]
public sealed class ImportSpeedTests(TestDatabase db)
{
    [Fact]
    public async Task Ten_thousand_rows_stay_well_inside_the_one_minute_budget()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var file = new StringBuilder("Kode,Nama Barang,Qty,Satuan\n");
        for (var i = 0; i < SheetReader.MostRows; i++) file.Append($"SKU-{i:D5},Barang {i},{i % 500},pcs\n");
        var clock = Stopwatch.StartNew();
        var job = (await db.Imports.UploadAsync(ani.Caller, shop, Encoding.UTF8.GetBytes(file.ToString()), "stok.csv", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)))).Result.Value.JobId;
        await db.Imports.MapAsync(ani.Caller, shop, job, (await db.Imports.GetAsync(ani.Caller, shop, job)).Result.Value.Suggested);
        Assert.Equal(SheetReader.MostRows, (await db.Imports.AddMissingItemsAsync(ani.Caller, shop, job)).Result.Value);
        var view = (await db.Imports.GetAsync(ani.Caller, shop, job)).Result.Value;
        Assert.Equal(SheetReader.MostRows, view.Review!.Ready);
        Assert.Equal(SheetReader.MostRows, (await db.Imports.SaveAsync(ani.Caller, shop, job, view.Version)).Result.Value);
        TestContext.Current.SendDiagnosticMessage("10,000 rows: {0} ms", clock.ElapsedMilliseconds);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(45), $"Took {clock.Elapsed}");
    }
}
