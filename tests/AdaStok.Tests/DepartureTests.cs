using System.IO.Compression;
using System.Text;
using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

public sealed class DepartureTests(TestDatabase db)
{
    [Fact]
    public async Task A_paused_business_can_be_read_and_not_changed_by_any_way_in()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, 10)]);
        await shop.TurnOnAsync(Modules.Reservations);
        var hold = await shop.DraftAsync(new(DocumentKind.Hold, shop.Site, Shop.Today, Party: "Pak Joko", DueOn: Shop.Today), null, ("AA-01", 1, "2"));
        Assert.Null((await shop.ConfirmAsync(hold)).Error);
        var draft = await shop.DraftAsync(new(DocumentKind.Issue, shop.Site, Shop.Today, Reason: "sale"), null, ("AA-01", 1, "1"));
        var clerk = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk);
        var token = (await db.People.InviteAsync(shop.Owner.Caller, shop.Id, "eko@example.test", await db.RoleAsync(shop.Owner, shop.Id, Roles.Clerk), null)).Result.Value;
        var eko = await db.NewPersonAsync("Eko");
        Expect.Fails(await db.Departure.PauseAsync(clerk.Caller, shop.Id, true), "permission_needed");
        Assert.True((await db.Departure.PauseAsync(shop.Owner.Caller, shop.Id, true)).Result.Value);

        // Looking still works, for everybody.
        Assert.Equal(10, await shop.OnHandAsync("AA-01"));
        Assert.True((await db.Workspaces.TodayAsync(clerk.Caller, shop.Id, null)).Shell!.Paused);
        Assert.NotEmpty((await db.Reports.PageAsync(clerk.Caller, shop.Id, ReportService.Statement, new())).Result.Value.Rows);

        // One change from every part of the app. None of them asks about the pause itself.
        var sku = await shop.SkuAsync("AA-01");
        Assert.Equal("business_paused", (await shop.ConfirmAsync(draft)).Error?.Code);
        Expect.Fails(await db.Work.StartAsync(clerk.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Shop.Today, "Toko", "1")), "business_paused");
        Expect.Fails(await db.Work.DiscardAsync(shop.Owner.Caller, shop.Id, draft), "business_paused");
        Expect.Fails(await db.Items.RenameAsync(shop.Owner.Caller, shop.Id, sku, "Lain", null, "AA-01"), "business_paused");
        Expect.Fails(await db.Items.IssueCodeAsync(shop.Owner.Caller, shop.Id, sku, await shop.PackAsync("AA-01")), "business_paused");
        Expect.Fails(await db.Counts.StartAsync(shop.Owner.Caller, shop.Id, new(shop.Site, await db.MemberIdAsync(shop.Owner, shop.Id, clerk), CountWhat.InStock, null, true)), "business_paused");
        Expect.Fails(await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung"), "business_paused");
        Expect.Fails(await db.People.SetActiveAsync(shop.Owner.Caller, shop.Id, await db.MemberIdAsync(shop.Owner, shop.Id, clerk), false), "business_paused");
        Expect.Fails(await db.Imports.UploadAsync(shop.Owner.Caller, shop.Id, Encoding.UTF8.GetBytes("Kode,Qty\nAA-01,1"), "a.csv", Shop.Today), "business_paused");
        Assert.Equal("business_paused", (await db.People.AcceptAsync(token, eko.Caller.UserId, eko.Name, "eko@example.test")).Error?.Code);
        // The clock leaves it alone as well.
        using (db.Clock.AheadBy(TimeSpan.FromDays(3))) Assert.Equal("not_found", (await db.Reservations.ReleaseExpiredAsync(shop.Id)).Error?.Code);

        Assert.True((await db.Departure.PauseAsync(shop.Owner.Caller, shop.Id, false)).Result.Value);
        Assert.Null((await shop.ConfirmAsync(draft)).Error);
        Assert.Equal(["business.resumed", "business.paused"], (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events.Where(e => e.Action.StartsWith("business.") && e.Action != "business.created").Select(e => e.Action));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Leaving_takes_every_row_of_one_business_and_nothing_of_another_that_keeps_working()
    {
        var shop = await Shop.OpenAsync(db, items: [("001200", "Dus", 12, 24), ("USB-01", null, 0, 5)]);
        var other = await Shop.OpenAsync(db, items: [("RAHASIA-9", null, 0, 50)]);
        await db.Items.RenameAsync(shop.Owner.Caller, shop.Id, await shop.SkuAsync("001200"), "Kabel \"tipe C\", 1 m", null, "001200");
        await shop.IssueAsync(null, ("001200", 1, "4"));
        await db.Departure.PauseAsync(shop.Owner.Caller, shop.Id, true);

        var selling = Task.Run(async () => { for (var i = 0; i < 5; i++) await other.IssueAsync(null, ("RAHASIA-9", 1, "1")); });
        var visit = await db.Departure.TakeAlongAsync(shop.Owner.Caller, shop.Id, new("Baca ini", "berkas", "baris", "arti", t => $"Isi {t}"));
        await selling;
        Assert.Equal(45, await other.OnHandAsync("RAHASIA-9"));

        await using var stream = visit.Result.Value;
        using var zip = new ZipArchive(stream);
        string Read(string name) { using var reader = new StreamReader(zip.GetEntry(name)!.Open()); return reader.ReadToEnd(); }
        Sheet Table(string name) => SheetReader.Read(Encoding.UTF8.GetBytes(Read(name)), name).Value;
        foreach (var entry in zip.Entries) { Assert.DoesNotContain("RAHASIA", Read(entry.FullName)); Assert.DoesNotContain(other.Id.ToString(), Read(entry.FullName)); }

        var items = Table("skus.csv");
        Assert.Equal(["001200", "USB-01"], items.Rows.Select(r => r.Cells[Array.IndexOf(items.Headers, "code")]).Order());
        Assert.Contains("Kabel \"tipe C\", 1 m", Table("products.csv").Rows.SelectMany(r => r.Cells));
        var check = Table("check.csv");
        Assert.Equal(2, check.Rows.Count);
        Assert.All(check.Rows, r => Assert.Equal("t", r.Cells[^1]));
        Assert.Equal(20, decimal.Parse(check.Rows.Single(r => r.Cells[0] == "001200").Cells[Array.IndexOf(check.Headers, "on_hand")], System.Globalization.CultureInfo.InvariantCulture));

        // The list of contents tells the truth about each file, and every column is explained.
        var contents = Table("contents.csv");
        Assert.Equal(Departure.Exported.Count + 1, contents.Rows.Count);
        foreach (var row in contents.Rows.Where(r => r.Cells[1] != "0")) Assert.Equal(row.Cells[1], Table(row.Cells[0]).Rows.Count.ToString());
        Assert.Equal("2", contents.Rows.Single(r => r.Cells[0] == "documents.csv").Cells[1]);
        Assert.DoesNotContain("identity_user_id", Read("columns.csv"));
        Assert.DoesNotContain("secret_hash", Read("columns.csv"));
        Assert.Contains("documents.csv,site_id,\"uuid\",no,\"branches.id\"", Read("columns.csv"));
        Assert.Equal("business.taken_along", (await db.History.ListAsync(shop.Owner.Caller, shop.Id, null)).Result.Value.Events[0].Action);
    }

    [Fact]
    public async Task Only_an_owner_with_the_second_step_takes_the_data_and_a_closed_business_opens_for_nobody()
    {
        var shop = await Shop.OpenAsync(db, items: [("AA-01", null, 0, 1)]);
        var manager = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Manager);
        var text = new TakeAlongText("", "", "", "", t => t);
        Expect.Fails(await db.Departure.TakeAlongAsync(manager.Caller, shop.Id, text), "permission_needed");
        Expect.Fails(await db.Departure.TakeAlongAsync(shop.Owner.Caller with { SecondStep = false }, shop.Id, text), "second_step_required");
        Expect.Fails(await db.Departure.TakeAlongAsync((await db.NewPersonAsync("Budi")).Caller, shop.Id, text), "not_found");
        Assert.True((await db.Departure.CloseAsync(shop.Id)).Ok);
        Expect.Fails(await db.Workspaces.TodayAsync(shop.Owner.Caller, shop.Id, null), "business_closed");
        Expect.Fails(await db.Departure.PauseAsync(shop.Owner.Caller, shop.Id, false), "business_closed");
        Assert.DoesNotContain(shop.Id, await db.Gate.BusinessesAsync(default));
    }

    [Fact]
    public void Every_table_is_taken_along_or_left_out_on_purpose()
    {
        var known = typeof(TenantRow).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(TenantRow)) && !t.IsAbstract).ToHashSet();
        Assert.Equal(known.Select(t => t.Name).Order(), Departure.Exported.Concat(Departure.LeftOut).Select(t => t.Name).Order());
    }
}
