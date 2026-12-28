using System.Text;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Imports;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;

namespace AdaStok.Tests;

/// <summary>
/// Two clients that differ in everything a business can choose start on the same build, side by side, and go live. No
/// line of code knows which one it serves.
/// </summary>
public sealed class RehearsalTests(TestDatabase db)
{
    [Fact]
    public async Task A_small_shop_and_a_distributor_go_live_on_the_same_build()
    {
        await Task.WhenAll(ShopAsync(), DistributorAsync());
    }

    /// <summary>One owner, one site, an Indonesian file with a missing unit, a copied row and a unit nobody defined.</summary>
    private async Task ShopAsync()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        async Task Item(string code, string name, string? box, decimal? size) => Assert.Null((await db.Items.AddAsync(ani.Caller, shop, new(name, null, code, "piece", 0, null, box, size))).Result.Error);
        await Item("AA-01", "Baterai AA", "Box", 12);
        await Item("USB-01", "Kabel USB", null, null);
        await Item("NOTE-01", "Buku catatan", "Box", 10);

        var job = await UploadAsync(ani, shop, "SourceLine,Kode,Nama Barang,Gudang,Qty,Satuan\nA-01,AA-01,Baterai AA,JKT,10,\nA-02,USB-01,Kabel USB,JKT,8,pcs\nA-02,USB-01,Kabel USB,JKT,8,pcs\nA-03,NOTE-01,Buku catatan,JKT,3,box\n");
        async Task<JobView> ViewAsync() => (await db.Imports.GetAsync(ani.Caller, shop, job)).Result.Value;
        var blocked = (await ViewAsync()).Review!.Blocked;
        Assert.Equal(["unit_missing", "line_repeated"], blocked.Select(b => b.Problem).Distinct());
        Expect.Fails(await db.Imports.SaveAsync(ani.Caller, shop, job, (await ViewAsync()).Version), "import_unresolved");
        var box = blocked.Single(b => b.Problem == "unit_missing").Item!.Packs.Single(p => !p.IsBase).Id;
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, job, 2, new(RowDecision.Fix, PackId: box, Note: "10 dus dihitung ulang")));
        await OkAsync(db.Imports.DecideAsync(ani.Caller, shop, job, 4, new(RowDecision.Exclude, Note: "Baris tersalin")));
        await OkAsync(db.Imports.SaveAsync(ani.Caller, shop, job, (await ViewAsync()).Version));
        var key = Guid.NewGuid();
        await OkAsync(db.Imports.PostAsync(ani.Caller, shop, job, key));
        await OkAsync(db.Imports.PostAsync(ani.Caller, shop, job, key));

        var signed = (await db.Reports.PageAsync(ani.Caller, shop, ReportService.Stock, new())).Result.Value.Rows;
        Assert.Equal([("AA-01", 120m), ("NOTE-01", 30m), ("USB-01", 8m)], signed.Select(r => (r.Item.Code, r.OnHand)));
        // The same count again, with its rows in another order, cannot become a second opening.
        var again = await UploadAsync(ani, shop, "SourceLine,Kode,Nama Barang,Gudang,Qty,Satuan\nA-03,NOTE-01,Buku catatan,JKT,3,box\nA-02,USB-01,Kabel USB,JKT,9,pcs\n");
        Assert.False((await db.Imports.GetAsync(ani.Caller, shop, again)).Result.Value.Review!.CanSave);
        Assert.Empty((await db.Stock.CheckAsync(ani.Caller, shop)).Result.Value.Differences);
    }

    /// <summary>Two sites, cartons of 24 in an English file, a route every item needs, a second person for corrections, orders, reservations and transfers.</summary>
    private async Task DistributorAsync()
    {
        var budi = await db.NewPersonAsync("Budi");
        var trade = await db.NewBusinessAsync(budi, "Distributor Uji", "wholesale");
        var bandung = (await db.Sites.AddAsync(budi.Caller, trade, "BDG", "Bandung")).Result.Value;
        var jakarta = (await db.Sites.ListAsync(budi.Caller, trade)).Result.Value.Sites.Single(s => s.Code == "JKT").Id;
        await db.JoinAsync(budi, trade, "Dewi", Roles.Manager);
        var now = (await db.Settings.GetAsync(budi.Caller, trade)).Result.Value;
        await OkAsync(db.Settings.PublishAsync(budi.Caller, trade, now.Revision, now.Current with { Locale = "en", SeparateReviewer = true }));
        await OkAsync(db.Fields.SaveAsync(budi.Caller, trade, null, new(null, "Route group", FieldType.Choice, true, "North, South")));
        Expect.Fails(await db.Items.AddAsync(budi.Caller, trade, new("AA battery", null, "AA-01", "piece", 0, null, "Carton", 24, "001200")), "extra_required");
        await OkAsync(db.Items.AddAsync(budi.Caller, trade, new("AA battery", null, "AA-01", "piece", 0, null, "Carton", 24, "001200", new Dictionary<string, string> { ["route_group"] = "North" })));

        var job = await UploadAsync(budi, trade, "Description,SKU,Cases,UnitsPerCase,Warehouse\nAA battery,AA-01,2,24,JKT\nAA battery,AA-01,1,8,BDG\n");
        // A case of 8 does not exist for this item, so nobody may guess what was counted.
        var review = (await db.Imports.GetAsync(budi.Caller, trade, job)).Result.Value.Review!;
        var odd = Assert.Single(review.Blocked);
        Assert.Equal("pack_size_mismatch", odd.Problem);
        await OkAsync(db.Imports.DecideAsync(budi.Caller, trade, job, odd.Row.RowNo, new(RowDecision.Fix, PackId: odd.Item!.Packs.Single(p => p.IsBase).Id, Quantity: 8, Note: "8 loose pieces on the shelf")));
        await OkAsync(db.Imports.SaveAsync(budi.Caller, trade, job, (await db.Imports.GetAsync(budi.Caller, trade, job)).Result.Value.Version));
        await OkAsync(db.Imports.PostAsync(budi.Caller, trade, job, Guid.NewGuid()));

        // The same 56 pieces all the way: physical and held in Jakarta, on the way, and in Bandung.
        var shop = new Shop(db, budi, trade, jakarta);
        async Task At(decimal there, decimal held, decimal available, decimal onTheWay, decimal bandungHas)
        {
            var (here, over) = (await shop.StockAsync("AA-01"), await shop.StockAsync("AA-01", bandung));
            Assert.Equal((there, held, available, onTheWay, bandungHas), (here.Stock!.Value.OnHand, here.Stock.Value.Reserved, here.Stock.Value.Available, over.Incoming.Sum(i => i.Quantity), over.Stock!.Value.OnHand));
            Assert.Equal(56, there + onTheWay + bandungHas);
        }
        await At(48, 0, 48, 0, 8);
        var hold = await shop.DraftAsync(new(DocumentKind.Hold, jakarta, Shop.Today, Party: "Toko Joko", DueOn: Shop.Today.AddDays(2)), null, ("AA-01", 1, "6"));
        Assert.Null((await shop.ConfirmAsync(hold)).Error);
        await At(48, 6, 42, 0, 8);
        var transfer = await shop.DraftAsync(new(DocumentKind.Transfer, jakarta, Shop.Today, ToSiteId: bandung, DueOn: Shop.Today.AddDays(1)), null, ("AA-01", 1, "20"));
        Assert.Null((await shop.ConfirmAsync(transfer)).Error);
        await At(28, 6, 22, 20, 8);
        await ArriveAsync("18");
        await At(28, 6, 22, 2, 26);
        var last = await ArriveAsync("2");
        await At(28, 6, 22, 0, 28);
        // The last confirmation arrives twice.
        Assert.Equal(last, (await db.Work.ConfirmAsync(budi.Caller, trade, last, 1, Guid.NewGuid())).Result is { Error.Code: "work_closed" } ? last : Guid.Empty);
        await At(28, 6, 22, 0, 28);
        await shop.HealthyAsync();

        async Task<Guid> ArriveAsync(string amount)
        {
            var arrival = (await db.Transfers.ReceiveAsync(budi.Caller, trade, transfer, bandung, null)).Result.Value;
            await shop.RetypeAsync(arrival, null, ("AA-01", amount));
            Assert.Null((await shop.ConfirmAsync(arrival)).Error);
            return arrival;
        }
    }

    private async Task<Guid> UploadAsync(Person who, Guid business, string file)
    {
        var job = (await db.Imports.UploadAsync(who.Caller, business, Encoding.UTF8.GetBytes(file), "opening.csv", Shop.Today)).Result.Value.JobId;
        await OkAsync(db.Imports.MapAsync(who.Caller, business, job, (await db.Imports.GetAsync(who.Caller, business, job)).Result.Value.Suggested));
        return job;
    }

    private static async Task OkAsync<T>(Task<Infrastructure.Tenancy.Visit<T>> change) => Assert.Null((await change).Result.Error);
}
