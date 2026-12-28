using AdaStok.Core;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Web.Pages;
using static AdaStok.Web.Lang;

namespace AdaStok.Web;

/// <summary>The words of every report, and how it looks as a spreadsheet.</summary>
internal static class ReportText
{
    public const string Exceptions = "exceptions";
    public static readonly IReadOnlyList<string> All = ["stock", "statement", "slow", "deliveries", "corrections", Exceptions];

    public static string Name(string key) => key switch
    {
        "stock" => L("Stock by place", "Stok per tempat"),
        "statement" => L("Stock statement", "Mutasi stok"),
        "changes" => L("Every change", "Rincian mutasi"),
        "slow" => L("Not sold lately", "Lama tidak terjual"),
        "deliveries" => L("Deliveries", "Penerimaan"),
        "corrections" => L("Corrections and cancellations", "Koreksi dan pembatalan"),
        _ => L("Waiting too long", "Terlalu lama menunggu"),
    };

    public static string Question(string key) => key switch
    {
        "stock" => L("What is where, and how much of it can be promised now?", "Barang apa ada di mana, dan berapa yang bisa dijanjikan sekarang?"),
        "statement" => L("What was there, what came and went, and what is left?", "Berapa stok awalnya, apa yang masuk dan keluar, dan berapa sisanya?"),
        "changes" => L("Which document changed the stock, and who saved it?", "Dokumen mana yang mengubah stok, dan siapa yang menyimpannya?"),
        "slow" => L("Which goods are on the shelf but have not been sold for a while?", "Barang mana yang ada di rak tetapi sudah lama tidak terjual?"),
        "deliveries" => L("What did suppliers bring, and what was accepted, set aside or refused?", "Apa yang dikirim pemasok, dan apa yang diterima, disisihkan, atau ditolak?"),
        "corrections" => L("Who corrected, wrote off or cancelled something, and who approved it?", "Siapa yang mengoreksi, menghapus, atau membatalkan, dan siapa yang menyetujuinya?"),
        _ => L("What was started or expected, but nobody finished?", "Apa yang sudah dimulai atau ditunggu, tetapi belum diselesaikan?"),
    };

    public static bool HasPeriod(string key) => key is "statement" or "changes" or "deliveries" or "corrections";

    public static string Period(ReportCover cover) => cover.From == cover.To ? Day(cover.From) : L($"{Day(cover.From)} to {Day(cover.To)}", $"{Day(cover.From)} sampai {Day(cover.To)}");
    public static string Idle(int days) => L($"No sale for {days} days", $"Tidak terjual {days} hari");
    public static string Hidden(int items) => L(items == 1 ? "1 item is left out, because you are counting it now." : $"{items} items are left out, because you are counting them now.", $"{items} barang tidak ditampilkan, karena sedang Anda hitung.");
    public static string UnitNote => L("Every amount is in the item's own counting unit. Do not add up pieces and grams.", "Setiap jumlah memakai satuan hitung barangnya. Jangan menjumlahkan buah dengan gram.");

    public static SheetLayout<PlaceRow> Stock(ReportCover cover, IReadOnlyList<ExtraField> fields, string zone) => Layout<PlaceRow>("stock", cover, zone,
    [
        .. Item<PlaceRow>(r => r.Item), new(L("Category", "Kategori"), r => r.Item.Category, 18), new(L("Place", "Tempat"), r => Place(r.Place), 18), new(L("There", "Ada"), r => r.OnHand),
        new(L("Reserved", "Dipesan"), r => r.Reserved), new(L("Available", "Siap jual"), r => r.Available), new(L("Unit", "Satuan"), r => Unit(r.Item.BaseUnit), 10),
        .. fields.Select(f => new SheetColumn<PlaceRow>(FieldName(f), r => r.Extras.FirstOrDefault(e => e.Field.Key == f.Key)?.Value is { } value ? Cell(f, value) : null, 18)),
    ]);

    public static SheetLayout<StatementRow> Statement(ReportCover cover, IReadOnlyList<ExtraField> fields, string zone) => Layout<StatementRow>("statement", cover, zone,
    [
        .. Item<StatementRow>(r => r.Item), new(L("At the start", "Awal"), r => r.Start), new(Received, r => r.Received), new(Out, r => r.Out), new(Returned, r => r.Returned), new(Moved, r => r.Moved), new(Corrected, r => r.Corrected),
        new(L("At the end", "Akhir"), r => r.End), new(L("Unit", "Satuan"), r => Unit(r.Item.BaseUnit), 10),
    ]);

    public static SheetLayout<ChangeRow> Changes(ReportCover cover, IReadOnlyList<ExtraField> fields, string zone) => Layout<ChangeRow>("changes", cover, zone,
    [
        new(L("Saved", "Disimpan"), r => r.At, 19), new(L("Day it happened", "Hari kejadian"), r => r.Day, 15), new(L("What happened", "Yang terjadi"), r => Kind(r.Document.Kind), 20), new(L("Document", "Dokumen"), r => r.Document.Number, 12),
        .. Item<ChangeRow>(r => r.Item), new(L("Place", "Tempat"), r => Place(r.Place), 18), new(L("Change", "Perubahan"), r => r.Change), new(L("Left there", "Sisa di sana"), r => r.After), new(L("Unit", "Satuan"), r => Unit(r.Item.BaseUnit), 10),
        new(L("Customer", "Pelanggan"), r => r.Party, 20), new(L("Reason", "Alasan"), r => WorkText.Reason(r.Document.Kind, r.Reason), 28), new(L("Who", "Siapa"), r => r.By, 18),
    ]);

    public static SheetLayout<SlowRow> Slow(ReportCover cover, IReadOnlyList<ExtraField> fields, string zone) => Layout<SlowRow>("slow", cover, zone,
    [
        .. Item<SlowRow>(r => r.Item), new(L("Category", "Kategori"), r => r.Item.Category, 18), new(L("On the shelf", "Di rak"), r => r.OnHand), new(L("Unit", "Satuan"), r => Unit(r.Item.BaseUnit), 10),
        new(L("Last sale", "Terakhir terjual"), r => r.LastSale, 16), new(L("Days since the sale", "Hari sejak terjual"), r => r.DaysSinceSale, 18), new(L("Last arrival", "Terakhir masuk"), r => r.LastArrival, 16), new(L("Days since the arrival", "Hari sejak masuk"), r => r.DaysSinceArrival, 20),
    ]);

    public static SheetLayout<DeliveryRow> Deliveries(ReportCover cover, IReadOnlyList<ExtraField> fields, string zone) => Layout<DeliveryRow>("deliveries", cover, zone,
    [
        new(L("Day", "Hari"), r => r.Day), new(L("Delivery", "Penerimaan"), r => r.Document.Number, 12), new(L("Supplier", "Pemasok"), r => r.Supplier, 24), new(L("Slip", "Surat jalan"), r => r.SlipNo, 16), new(L("Order", "Pembelian"), r => r.Order, 12),
        .. Item<DeliveryRow>(r => r.Item), new(L("Entered", "Diisi"), r => r.Entered), new(L("Pack", "Kemasan"), r => r.IsBase ? Unit(r.Item.BaseUnit) : r.Pack), new(L("In one pack", "Isi per kemasan"), r => r.Factor, 16),
        new(L("Accepted", "Diterima"), r => r.Accepted), new(L("Set aside", "Disisihkan"), r => r.SetAside), new(L("Refused", "Ditolak"), r => r.Refused), new(L("Still due on the order", "Masih ditunggu"), r => r.Due, 20), new(L("Unit", "Satuan"), r => Unit(r.Item.BaseUnit), 10),
        new(L("Who", "Siapa"), r => r.By, 18), new(L("Cancelled", "Dibatalkan"), r => r.Cancelled ? L("Yes", "Ya") : null),
    ]);

    public static SheetLayout<CorrectionRow> Corrections(ReportCover cover, IReadOnlyList<ExtraField> fields, string zone) => Layout<CorrectionRow>("corrections", cover, zone,
    [
        new(L("Saved", "Disimpan"), r => r.At, 19), new(L("What happened", "Yang terjadi"), r => Kind(r.Document.Kind), 18), new(L("Document", "Dokumen"), r => r.Document.Number, 12), new(L("About", "Tentang"), r => r.About?.Number, 12),
        .. Item<CorrectionRow>(r => r.Item), new(L("Change", "Perubahan"), r => r.Change), new(L("Unit", "Satuan"), r => Unit(r.Item.BaseUnit), 10), new(L("Reason", "Alasan"), r => r.Reason, 32),
        new(L("Found by", "Ditemukan oleh"), r => r.Found, 18), new(L("Decided by", "Diputuskan oleh"), r => r.Decided, 18),
    ]);

    public static string Received => L("Received", "Masuk");
    public static string Out => L("Taken out", "Keluar");
    public static string Returned => L("Came back", "Kembali");
    public static string Moved => L("Moved", "Pindah");
    public static string Corrected => L("Corrected", "Koreksi");

    public static string FileName(string key, ReportCover cover) =>
        $"{Name(key).ToLowerInvariant().Replace(' ', '-')}-{cover.Site.Code.ToLowerInvariant()}-{(HasPeriod(key) ? $"{cover.From:yyyy-MM-dd}-{cover.To:yyyy-MM-dd}" : $"{cover.To:yyyy-MM-dd}")}.xlsx";

    private static SheetColumn<T>[] Item<T>(Func<T, ItemRow> item) => [new(L("Item code", "Kode barang"), r => item(r).Code, 18), new(L("Item", "Barang"), r => ItemLine.Name(item(r)), 34)];

    /// <summary>Numbers and dates stay numbers and dates, so the spreadsheet can sort them.</summary>
    private static object Cell(ExtraField field, string value) => field.Type switch
    {
        FieldType.Number => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
        FieldType.Date => DateOnly.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        FieldType.YesNo => YesNo(value),
        _ => value,
    };

    private static SheetLayout<T> Layout<T>(string key, ReportCover cover, string zone, IReadOnlyList<SheetColumn<T>> columns) => new(Name(key), columns, L("About this file", "Tentang berkas ini"), (rows, hidden) =>
    [
        (L("Report", "Laporan"), Name(key)), (L("Business", "Usaha"), cover.Business), (L("Site", "Lokasi"), $"{cover.Site.Code} · {cover.Site.Name}"),
        .. HasPeriod(key) ? new (string, object?)[] { (L("Period", "Periode"), Period(cover)) } : [],
        .. cover.Find is null ? new (string, object?)[] { } : [(L("Search", "Pencarian"), cover.Find)],
        .. cover.Item is null ? new (string, object?)[] { } : [(L("Item", "Barang"), $"{cover.Item.Code} {ItemLine.Name(cover.Item)}")],
        .. key == "slow" ? new (string, object?)[] { (L("Chosen", "Pilihan"), Idle(cover.Days)) } : [],
        (L("Read at", "Dibaca pada"), At(cover.MadeAt, zone)), (L("Downloaded by", "Diunduh oleh"), cover.MadeBy), (L("Rows", "Jumlah baris"), rows),
        .. hidden == 0 ? new (string, object?)[] { } : [(L("Left out", "Tidak ditampilkan"), Hidden(hidden))],
        (L("Units", "Satuan"), UnitNote),
    ]);
}
