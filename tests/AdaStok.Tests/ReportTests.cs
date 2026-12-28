using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace AdaStok.Tests;

public sealed class ReportTests(TestDatabase db)
{
    [Fact]
    public async Task Start_plus_every_change_is_the_end_whatever_kind_of_document_it_was()
    {
        var (shop, bandung) = await BusyShopAsync();
        var row = Assert.Single((await PageAsync(shop, ReportService.Statement, new(Find: "AA-01"))).Rows);
        // 50 opening, 24 received, 10 + 5 sold of which 5 were cancelled, 2 came back, 18 sent of which 3 came home, 1 broke.
        Assert.Equal((0m, 74m, -10m, 2m, -15m, -1m, 50m), (row.Start, row.Received, row.Out, row.Returned, row.Moved, row.Corrected, row.End));
        Assert.Equal(50m, (await shop.FiguresAsync("AA-01")) is var f ? f.OnHand + f.SetAside : 0);
        var there = Assert.Single((await PageAsync(shop, ReportService.Statement, new(bandung))).Rows);
        Assert.Equal((0m, 15m, 15m), (there.Start, there.Moved, there.End));

        var item = await shop.SkuAsync("AA-01");
        var changes = (await PageAsync(shop, ReportService.Changes, new(ItemId: item))).Rows;
        Assert.Equal(row.End - row.Start, changes.Sum(c => c.Change));
        Assert.Equal([DocumentKind.Opening, DocumentKind.Receipt], changes.Take(2).Select(c => c.Document.Kind));

        // Seen from tomorrow, all of it lies before the period.
        using (db.Clock.AheadBy(TimeSpan.FromDays(1)))
        {
            var later = Assert.Single((await PageAsync(shop, ReportService.Statement, new(From: Shop.Today.AddDays(1), Find: "AA-01"))).Rows);
            Assert.Equal((50m, 0m, 50m), (later.Start, later.Received, later.End));
            Assert.Empty((await PageAsync(shop, ReportService.Changes, new(From: Shop.Today.AddDays(1), ItemId: item))).Rows);
        }
        // Yesterday nothing had happened yet.
        Assert.Empty((await PageAsync(shop, ReportService.Statement, new(From: Shop.Today.AddDays(-9), To: Shop.Today.AddDays(-1)))).Rows);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Corrections_name_who_found_it_who_decided_and_what_it_is_about()
    {
        var (shop, _) = await BusyShopAsync();
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager);
        var citra = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk);
        var count = (await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, await db.MemberIdAsync(shop.Owner, shop.Id, citra), CountWhat.InStock, null, true))).Result.Value;
        // While Citra counts blind, no report gives the number away.
        async Task HiddenAsync<T>(Report<T> report)
        {
            var page = (await db.Reports.PageAsync(citra.Caller, shop.Id, report, new(shop.Site))).Result.Value;
            Assert.Equal((report.Key, 0, 1), (report.Key, page.Rows.Count, page.Hidden));
            Assert.NotEmpty((await PageAsync(shop, report, new())).Rows);
        }
        await HiddenAsync(ReportService.Stock);
        await HiddenAsync(ReportService.Statement);
        await HiddenAsync(ReportService.Changes);
        await HiddenAsync(ReportService.Deliveries);
        await HiddenAsync(ReportService.Corrections);
        var line = (await db.Counts.SheetAsync(citra.Caller, shop.Id, count)).Result.Value.Lines[0];
        await db.Counts.SaveAsync(citra.Caller, shop.Id, count, new Dictionary<(Guid, Guid), string> { [(line.Id, line.Packs.Single(p => p.IsBase).Id)] = "40" });
        await OkAsync(db.Counts.SubmitAsync(citra.Caller, shop.Id, count, new Dictionary<(Guid, Guid), string>()));
        await OkAsync(db.Counts.ApproveAsync(dewi.Caller, shop.Id, count, (await db.Counts.ReviewAsync(dewi.Caller, shop.Id, count)).Result.Value.Version, "Hilang", Guid.NewGuid()));

        var rows = (await PageAsync(shop, ReportService.Corrections, new())).Rows;
        Assert.Equal([(DocumentKind.Reversal, 5m, "Ani", "Ani", (DocumentKind?)DocumentKind.Issue), (DocumentKind.WriteOff, -1m, "Ani", "Ani", DocumentKind.Receipt), (DocumentKind.Adjustment, -4m, "Citra", "Dewi", null)],
            rows.Select(r => (r.Document.Kind, r.Change, r.Found, r.Decided, r.About?.Kind)));
    }

    [Fact]
    public async Task Deliveries_show_what_was_accepted_set_aside_refused_and_is_still_due()
    {
        var shop = await Shop.OpenAsync(db, "wholesale", ("AA-01", "Dus", 10, 0));
        var order = (await db.Orders.StartAsync(shop.Owner.Caller, shop.Id, new("Toko Sumber", shop.Site, Shop.Today.AddDays(3), null))).Result.Value;
        var line = (await db.Orders.AddPackAsync(shop.Owner.Caller, shop.Id, order, await shop.PackAsync("AA-01", 10))).Result.Value.LineId!.Value;
        await OkAsync(db.Orders.SetLinesAsync(shop.Owner.Caller, shop.Id, order, new Dictionary<Guid, string> { [line] = "10" }, new Dictionary<Guid, string>()));
        await OkAsync(db.Orders.SendAsync(shop.Owner.Caller, shop.Id, order, (await db.Orders.GetAsync(shop.Owner.Caller, shop.Id, order)).Result.Value.Version));
        var draft = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Shop.Today, null, "SJ-77", OrderId: order))).Result.Value.DocumentId;
        var typed = new Dictionary<Guid, string>();
        foreach (var (pack, amount, condition) in new[] { (10m, "8", Condition.Good), (1m, "5", Condition.Damaged), (1m, "3", Condition.Refused) })
            typed[(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, draft, await shop.PackAsync("AA-01", pack), condition)).Result.Value.LineId!.Value] = amount;
        await OkAsync(db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, typed));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);

        var rows = (await PageAsync(shop, ReportService.Deliveries, new(Find: "sj-77"))).Rows;
        Assert.Equal([(8m, 10m, 80m, 0m, 0m), (5m, 1m, 0m, 5m, 0m), (3m, 1m, 0m, 0m, 3m)], rows.Select(r => (r.Entered, r.Factor, r.Accepted, r.SetAside, r.Refused)));
        Assert.All(rows, r => Assert.Equal((15m, "PO-0001", "Toko Sumber", "SJ-77", false), (r.Due!.Value, r.Order, r.Supplier, r.SlipNo, r.Cancelled)));
        Assert.Equal(3, (await PageAsync(shop, ReportService.Deliveries, new(Find: "sumber"))).Rows.Count);
        Assert.Empty((await PageAsync(shop, ReportService.Deliveries, new(Find: "SJ-78"))).Rows);

        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, draft, "Salah", Guid.NewGuid()));
        Assert.All((await PageAsync(shop, ReportService.Deliveries, new())).Rows, r => Assert.Equal((true, 100m), (r.Cancelled, r.Due!.Value)));
        // It came and went, so it stays on the statement although nothing is left of it.
        Assert.Equal((0m, 0m), Assert.Single((await PageAsync(shop, ReportService.Statement, new())).Rows) is var s ? (s.Received, s.End) : default);
    }

    [Fact]
    public async Task Only_a_sale_that_stands_counts_as_a_sale()
    {
        var shop = await Shop.OpenAsync(db, items: [("LAKU", null, 0, 10), ("BATAL", null, 0, 10), ("CONTOH", null, 0, 10), ("DIAM", null, 0, 10), ("HABIS", null, 0, 0)]);
        await shop.IssueAsync(null, ("LAKU", 1, "1"));
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, await shop.IssueAsync(null, ("BATAL", 1, "1")), "Tidak jadi", Guid.NewGuid()));
        Assert.Null((await shop.ConfirmAsync(await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sample"), null, ("CONTOH", 1, "1")))).Error);
        var rows = (await PageAsync(shop, ReportService.Slow, new(Days: 60))).Rows;
        Assert.Equal(["BATAL", "CONTOH", "DIAM"], rows.Select(r => r.Item.Code));
        // The opening was counted yesterday by the clock in London, which can be two days ago in Jakarta.
        var counted = Shop.Today.DayNumber - DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)).DayNumber;
        Assert.All(rows, r => Assert.Equal((null, counted), (r.LastSale, r.DaysSinceArrival)));
        using (db.Clock.AheadBy(TimeSpan.FromDays(61)))
            Assert.Equal((9m, 61, counted + 61), (await PageAsync(shop, ReportService.Slow, new(Days: 60))).Rows.Single(r => r.Item.Code == "LAKU") is var sold ? (sold.OnHand, sold.DaysSinceSale, sold.DaysSinceArrival) : default);
    }

    [Fact]
    public async Task A_large_report_is_paged_on_screen_and_whole_in_the_file_while_the_shop_keeps_selling()
    {
        var shop = await Shop.OpenAsync(db);
        var job = (await db.Imports.UploadAsync(shop.Owner.Caller, shop.Id, System.Text.Encoding.UTF8.GetBytes("Kode,Qty,Satuan\n" + string.Join('\n', Enumerable.Range(1, 1100).Select(i => $"B-{i:D4},{i},pcs"))), "besar.csv", Shop.Today)).Result.Value.JobId;
        await db.Imports.MapAsync(shop.Owner.Caller, shop.Id, job, (await db.Imports.GetAsync(shop.Owner.Caller, shop.Id, job)).Result.Value.Suggested);
        await OkAsync(db.Imports.AddMissingItemsAsync(shop.Owner.Caller, shop.Id, job));
        await OkAsync(db.Imports.SaveAsync(shop.Owner.Caller, shop.Id, job, 3));
        await OkAsync(db.Imports.PostAsync(shop.Owner.Caller, shop.Id, job, Guid.NewGuid()));

        var (seen, after) = (new List<string>(), (string?)null);
        do
        {
            var page = await PageAsync(shop, ReportService.Stock, new(After: after));
            Assert.InRange(page.Rows.Count, 1, ReportService.PageSize);
            seen.AddRange(page.Rows.Select(r => r.Item.Code));
            after = page.NextAfter;
        } while (after is not null);
        Assert.Equal(Enumerable.Range(1, 1100).Select(i => $"B-{i:D4}"), seen);

        // Every total in the file is checked while it is written, so a change in the middle of it would stop the download.
        var selling = Task.Run(async () => { for (var i = 1; i <= 6; i++) await shop.IssueAsync(null, ($"B-{1100 - i:D4}", 1, "1")); });
        var files = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => DownloadAsync(shop, ReportService.Statement, new(), r => r.Item.Code, r => r.Start, r => r.Received, r => r.Out, r => r.End)));
        await selling;
        Assert.All(files, f => Assert.Equal((1100, "B-0001", "B-1100"), (f.Count, f[0][0], f[^1][0])));
        var left = await DownloadAsync(shop, ReportService.Changes, new(), r => r.Item.Code, r => r.Change);
        Assert.Equal(1106, left.Count);
        Assert.Equal(6, left.Count(r => r[1] == "-1"));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_file_keeps_codes_exact_runs_nothing_and_says_what_it_covers()
    {
        var shop = await Shop.OpenAsync(db);
        Assert.Null((await db.Items.AddAsync(shop.Owner.Caller, shop.Id, new("=HYPERLINK(\"http://jahat.example\";\"klik\")", "@SUM(1)", "001200", "kg", 3))).Result.Error);
        await OkAsync(db.Fields.SaveAsync(shop.Owner.Caller, shop.Id, null, new("Berat & <isi>", null, FieldType.Number, false, null)));
        await OkAsync(db.Items.DescribeAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync("001200"), new Dictionary<string, string> { ["berat_isi"] = "2,5" }));
        await shop.OpeningAsync("Kode,Qty,Satuan\n001200,\"1.250,125\",kg");

        await using var file = (await db.Reports.DownloadAsync(shop.Owner.Caller, shop.Id, ReportService.Stock, new(Find: "001200"), (cover, fields) => new SheetLayout<PlaceRow>("Stok: tempat/rak [1]",
            [new("Kode", r => r.Item.Code), new("Nama", r => r.Item.Name), new("Kategori", r => r.Item.Category), new("Ada", r => r.OnHand), .. fields.Select(f => new SheetColumn<PlaceRow>(f.Name("id"), r => r.Extras[0].Value)), new("Hari", _ => new DateOnly(2027, 1, 7)), new("Kosong", _ => null)],
            "Tentang", (rows, hidden) => [("Baris", rows), ("Dibaca", cover.MadeAt), ("Cari", cover.Find)]))).Result.Value;
        using var copy = new MemoryStream();
        await file.CopyToAsync(copy);

        using (var book = SpreadsheetDocument.Open(copy, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(book).Select(e => e.Description));
            Assert.Equal(["Stok tempatrak 1", "Tentang"], book.WorkbookPart!.Workbook!.Sheets!.Cast<DocumentFormat.OpenXml.Spreadsheet.Sheet>().Select(s => s.Name!.Value));
        }
        var sheet = SheetReader.Read(copy.ToArray(), "unduhan.xlsx").Value;
        Assert.Equal(["Kode", "Nama", "Kategori", "Ada", "Berat & <isi>", "Hari", "Kosong"], sheet.Headers);
        var row = Assert.Single(sheet.Rows);
        Assert.Equal(["001200", "=HYPERLINK(\"http://jahat.example\";\"klik\")", "@SUM(1)"], row.Cells.Take(3));
        Assert.DoesNotContain('f', row.Kinds);
        Assert.Equal("1250.125", row.Cells[3]);

        var entry = (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events[0];
        Assert.Equal(("report.downloaded", "stock", "Ani"), (entry.Action, entry.Subject, entry.Actor));
        Assert.Equal(("JKT", "001200", "1"), (entry.Details["site"], entry.Details["find"], entry.Details["rows"]));
    }

    [Fact]
    public async Task Reading_downloading_and_other_sites_are_separate_rights()
    {
        var (shop, bandung) = await BusyShopAsync();
        var sari = await db.JoinAsync(shop.Owner, shop.Id, "Sari", Roles.Clerk, bandung);
        var budi = await db.NewPersonAsync("Budi");
        Assert.Equal(bandung, (await db.Reports.PageAsync(sari.Caller, shop.Id, ReportService.Stock, new())).Result.Value.Cover.Site.Id);
        Expect.Fails(await db.Reports.PageAsync(sari.Caller, shop.Id, ReportService.Stock, new(shop.Site)), "not_found");
        Expect.Fails(await FileAsync(sari.Caller, shop, new()), "permission_needed");
        Expect.Fails(await FileAsync(sari.Caller, shop, new(shop.Site)), "not_found");
        Expect.Fails(await FileAsync(budi.Caller, shop, new()), "not_found");
        Expect.Fails(await FileAsync(shop.Owner.Caller with { SecondStep = false }, shop, new()), "second_step_required");
        Expect.Fails(await db.Exceptions.ListAsync(budi.Caller, shop.Id), "not_found");
        // A refused download leaves no trace of a file, neither in the history nor on the disk.
        Assert.DoesNotContain((await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events, e => e.Action == "report.downloaded");
    }

    [Fact]
    public async Task A_mistyped_period_is_put_right_and_named()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 5)]);
        var cover = (await PageAsync(shop, ReportService.Statement, new(From: Shop.Today, To: Shop.Today.AddDays(-3)))).Cover;
        Assert.Equal((Shop.Today.AddDays(-3), Shop.Today), (cover.From, cover.To));
        cover = (await PageAsync(shop, ReportService.Statement, new(From: Shop.Today.AddYears(3), To: Shop.Today.AddYears(4), Days: 7))).Cover;
        Assert.Equal((Shop.Today, Shop.Today, 30), (cover.From, cover.To, cover.Days));
        Expect.Fails(await db.Reports.PageAsync(shop.Owner.Caller, shop.Id, ReportService.Changes, new(ItemId: Guid.NewGuid())), "not_found");
    }

    [Fact]
    public async Task What_nobody_finished_is_listed_with_the_day_it_began()
    {
        var (shop, bandung) = await BusyShopAsync();
        var transfer = await SendAsync(shop, bandung, "4");
        await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"));
        Assert.Empty((await db.Exceptions.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows);
        using (db.Clock.AheadBy(TimeSpan.FromDays(9)))
        {
            var rows = (await db.Exceptions.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows;
            // Two pieces from the customer and five broken ones from the delivery wait for a decision.
            Assert.Equal([ExceptionKind.TransferLate, ExceptionKind.AsideWaiting, ExceptionKind.DraftOld], rows.Select(r => r.Kind));
            Assert.Equal((transfer, "BDG", 7), (rows[0].Id, rows[0].Detail, rows[0].Days));
            Assert.Equal(("2", 9), (rows[1].Detail, rows[1].Days));
            Assert.Equal(("Ani", 9, true), (rows[2].Detail, rows[2].Days, rows[2].MayOpen));
            var clerk = await db.JoinAsync(shop.Owner, shop.Id, "Sari", Roles.Clerk, shop.Site);
            Assert.False((await db.Exceptions.ListAsync(clerk.Caller, shop.Id)).Result.Value.Rows.Single(r => r.Kind == ExceptionKind.DraftOld).MayOpen);
        }
    }

    /// <summary>A day with one of everything: opening, delivery, broken goods, sales, a cancelled sale, a return, a transfer and a part that came home.</summary>
    private async Task<(Shop, Guid)> BusyShopAsync()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, 50)]);
        await shop.TurnOnAsync(Modules.Transfers, Modules.Returns);
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        var delivery = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko Sumber", "SJ-1"))).Result.Value.DocumentId;
        var typed = new Dictionary<Guid, string>();
        foreach (var (pack, amount, condition) in new[] { (12m, "1", Condition.Good), (1m, "7", Condition.Good), (1m, "5", Condition.Damaged) })
            typed[(await db.Work.AddPackAsync(shop.Owner.Caller, shop.Id, delivery, await shop.PackAsync("AA-01", pack), condition)).Result.Value.LineId!.Value] = amount;
        await OkAsync(db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, delivery, typed));
        Assert.Null((await shop.ConfirmAsync(delivery)).Error);
        var sale = await shop.IssueAsync(null, ("AA-01", 1, "10"));
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, await shop.IssueAsync(null, ("AA-01", 1, "5")), "Tidak jadi", Guid.NewGuid()));
        var broken = Assert.Single((await db.SetAside.ListAsync(shop.Owner.Caller, shop.Id)).Result.Value.Rows);
        await OkAsync(db.SetAside.DecideAsync(shop.Owner.Caller, shop.Id, broken.LineId, DocumentKind.WriteOff, "1", "Pecah", null, Guid.NewGuid()));
        var back = (await db.Returns.StartAsync(shop.Owner.Caller, shop.Id, sale, "Kebanyakan")).Result.Value;
        await shop.RetypeAsync(back, null, ("AA-01", "2"));
        Assert.Null((await shop.ConfirmAsync(back)).Error);
        var transfer = await SendAsync(shop, bandung, "18");
        await ArriveAsync(shop, transfer, bandung, "15");
        await ArriveAsync(shop, transfer, shop.Site, "3");
        return (shop, bandung);
    }

    private static async Task<Guid> SendAsync(Shop shop, Guid to, string amount)
    {
        var draft = await shop.DraftAsync(new(DocumentKind.Transfer, shop.Site, Shop.Today, ToSiteId: to, DueOn: Shop.Today.AddDays(2)), null, ("AA-01", 1, amount));
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        return draft;
    }

    private async Task ArriveAsync(Shop shop, Guid transfer, Guid at, string amount)
    {
        var arrival = (await db.Transfers.ReceiveAsync(shop.Owner.Caller, shop.Id, transfer, at, null)).Result.Value;
        await shop.RetypeAsync(arrival, null, ("AA-01", amount));
        Assert.Null((await shop.ConfirmAsync(arrival)).Error);
    }

    private async Task<ReportPage<T>> PageAsync<T>(Shop shop, Report<T> report, ReportFilter filter) => (await db.Reports.PageAsync(shop.Owner.Caller, shop.Id, report, filter with { SiteId = filter.SiteId ?? shop.Site })).Result.Value;
    private Task<Visit<Stream>> FileAsync(Caller caller, Shop shop, ReportFilter filter) => db.Reports.DownloadAsync(caller, shop.Id, ReportService.Stock, filter, (_, _) => new SheetLayout<PlaceRow>("Stok", [new("Kode", r => r.Item.Code)], "Tentang", (_, _) => []));

    private async Task<IReadOnlyList<string[]>> DownloadAsync<T>(Shop shop, Report<T> report, ReportFilter filter, params Func<T, object?>[] columns)
    {
        await using var file = (await db.Reports.DownloadAsync(shop.Owner.Caller, shop.Id, report, filter, (_, _) => new SheetLayout<T>("Laporan", [.. columns.Select((c, i) => new SheetColumn<T>($"K{i}", c))], "Tentang", (rows, _) => [("Baris", rows)]))).Result.Value;
        using var copy = new MemoryStream();
        await file.CopyToAsync(copy);
        return [.. SheetReader.Read(copy.ToArray(), "unduhan.xlsx").Value.Rows.Select(r => r.Cells)];
    }

    private static async Task OkAsync<T>(Task<Visit<T>> change) => Assert.Null((await change).Result.Error);
}
