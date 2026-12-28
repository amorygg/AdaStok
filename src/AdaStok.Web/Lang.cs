using System.Globalization;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Imports;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Stock;

namespace AdaStok.Web;

/// <summary>
/// Interface text. Both languages sit side by side, so a missing translation cannot compile.
/// This is the reader's language, not the reporting language of the business.
/// </summary>
public static class Lang
{
    public static readonly IReadOnlyList<string> Supported = ["id", "en"];

    public static string Current => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "id" ? "id" : "en";

    public static string L(string en, string id) => Current == "id" ? id : en;

    public static string Role(string key) => key switch
    {
        Roles.Owner => L("Owner", "Pemilik"),
        Roles.Manager => L("Branch manager", "Kepala cabang"),
        Roles.Clerk => L("Stock clerk", "Petugas stok"),
        Roles.Counter => L("Counter staff", "Petugas kasir"),
        Roles.Buyer => L("Buyer", "Bagian pembelian"),
        Roles.Auditor => L("Auditor", "Auditor"),
        _ => key,
    };

    public static string RoleDuty(string key) => key switch
    {
        Roles.Owner => L("Runs the business account: people, sites, settings and every stock task.", "Mengelola akun usaha: orang, lokasi, pengaturan, dan semua tugas stok."),
        Roles.Manager => L("Reviews counts and corrections, and moves stock at assigned sites.", "Memeriksa hitungan dan koreksi, serta memindahkan stok di lokasinya."),
        Roles.Clerk => L("Receives, moves and counts stock, and prints labels.", "Menerima, memindahkan, dan menghitung stok, serta mencetak label."),
        Roles.Counter => L("Looks up stock, reserves and issues goods, and starts returns.", "Mencari stok, memesan dan mengeluarkan barang, serta mencatat retur."),
        Roles.Buyer => L("Manages suppliers and purchase orders, and sees supplier cost.", "Mengelola pemasok dan pesanan pembelian, serta melihat harga beli."),
        Roles.Auditor => L("Reads stock and history. Cannot change anything.", "Membaca stok dan riwayat. Tidak dapat mengubah apa pun."),
        _ => "",
    };

    public static string Template(string key) => key switch
    {
        "retail" => L("Single shop", "Satu toko"),
        "wholesale" => L("Wholesale or distributor", "Grosir atau distributor"),
        "clothing" => L("Clothing", "Pakaian"),
        _ => key,
    };

    public static string TemplateDuty(string key) => key switch
    {
        "retail" => L("Receive boxes, sell pieces, count and reorder in one shop.", "Terima per dus, jual per buah, hitung, dan pesan ulang di satu toko."),
        "wholesale" => L("Buy on orders, hold stock for customers and move it between a warehouse and shops.", "Beli lewat pesanan, simpan stok untuk pelanggan, dan pindahkan antara gudang dan toko."),
        "clothing" => L("Track each size and color, print labels and take returns.", "Lacak tiap ukuran dan warna, cetak label, dan terima retur."),
        _ => "",
    };

    public static string Module(string key) => key switch
    {
        Modules.Catalog => L("Product catalog", "Katalog barang"),
        Modules.Variants => L("Sizes and colors", "Ukuran dan warna"),
        Modules.Labels => L("Barcode labels", "Label barcode"),
        Modules.DirectReceipt => L("Receive without a purchase order", "Terima barang tanpa pesanan pembelian"),
        Modules.DirectIssue => L("Issue goods", "Keluarkan barang"),
        Modules.Counts => L("Stock counts", "Hitung stok (stok opname)"),
        Modules.Reorder => L("Low stock and reorder", "Stok menipis dan pesan ulang"),
        Modules.Purchasing => L("Purchase orders", "Pesanan pembelian"),
        Modules.Reservations => L("Reserve stock for customers", "Pesan stok untuk pelanggan"),
        Modules.Transfers => L("Transfers between sites", "Pindah barang antarlokasi"),
        Modules.Returns => L("Customer returns", "Retur pelanggan"),
        _ => key,
    };

    public static string Unit(string key, decimal amount = 2) => key switch
    {
        "piece" => amount == 1 ? L("piece", "buah") : L("pieces", "buah"),
        _ => key,
    };

    public static string UnitChoice(string key) => key switch
    {
        "piece" => L("Pieces", "Buah"),
        "g" => L("Grams (g)", "Gram (g)"),
        "kg" => L("Kilograms (kg)", "Kilogram (kg)"),
        "ml" => L("Milliliters (ml)", "Mililiter (ml)"),
        "l" => L("Liters (l)", "Liter (l)"),
        "cm" => L("Centimeters (cm)", "Sentimeter (cm)"),
        "m" => L("Meters (m)", "Meter (m)"),
        _ => key,
    };

    /// <summary>Always number and unit together, so a quantity is never read without knowing what it counts.</summary>
    public static string Quantity(decimal amount, string unit, string locale) => $"{Numbers.Format(amount, locale)} {Unit(unit, amount)}";

    public static string Signed(decimal change, string locale) => $"{(change < 0 ? "−" : "+")}{Numbers.Format(Math.Abs(change), locale)}";

    public static string IssueReason(string? key) => key switch
    {
        "sale" => L("Sale", "Penjualan"),
        "own_use" => L("Used in the shop", "Dipakai di toko"),
        "sample" => L("Sample or gift", "Contoh atau hadiah"),
        "other" => L("Another reason", "Alasan lain"),
        _ => key ?? "",
    };

    public static string Kind(DocumentKind kind) => kind switch
    {
        DocumentKind.Opening => L("Opening count", "Stok awal"),
        DocumentKind.Receipt => L("Delivery", "Penerimaan"),
        DocumentKind.Issue => L("Goods out", "Barang keluar"),
        DocumentKind.Adjustment => L("Correction", "Koreksi"),
        DocumentKind.Hold => L("Reservation", "Pesanan"),
        DocumentKind.Unhold => L("Goods given back", "Pesanan dilepas"),
        DocumentKind.Rehold => L("Reservation moved", "Pesanan dipindah"),
        DocumentKind.Move => L("Move", "Pemindahan"),
        DocumentKind.Return => L("Customer return", "Retur pelanggan"),
        DocumentKind.Transfer => L("Transfer", "Pengiriman antarlokasi"),
        DocumentKind.Arrival => L("Arrival", "Barang tiba"),
        DocumentKind.Restock => L("Back on sale", "Dijual lagi"),
        DocumentKind.SupplierReturn => L("Sent back to supplier", "Dikirim kembali ke pemasok"),
        DocumentKind.WriteOff => L("Written off", "Dihapus dari stok"),
        _ => L("Cancellation", "Pembatalan"),
    };

    /// <summary>Places every site has are named here, in the reader's language. The others keep the name the business gave them.</summary>
    public static string Place(PlaceView place) => place switch
    {
        { Kind: LocationKind.Transit } => L("On the way", "Dalam perjalanan"),
        { Kind: LocationKind.Quarantine } => L("Set aside", "Disisihkan"),
        { IsMain: true } => L("Main shelf", "Rak utama"),
        _ => place.Name ?? place.Code,
    };

    public static string ConditionOf(Condition condition) => condition switch
    {
        Condition.Damaged => L("Damaged, set aside", "Rusak, disisihkan"),
        Condition.Refused => L("Refused at the door", "Ditolak saat tiba"),
        _ => "",
    };

    public static string Axis(string key) => key switch
    {
        Axes.Size => L("Size", "Ukuran"),
        Axes.Color => L("Color", "Warna"),
        Axes.Material => L("Material", "Bahan"),
        _ => key,
    };

    public static string FieldName(ExtraField field) => field.Name(Current);

    public static string TypeName(FieldType type) => type switch
    {
        FieldType.Choice => L("Choice from a list", "Pilihan dari daftar"),
        FieldType.Number => L("Number", "Angka"),
        FieldType.Date => L("Date", "Tanggal"),
        FieldType.YesNo => L("Yes or no", "Ya atau tidak"),
        _ => L("Text", "Teks"),
    };

    public static string YesNo(string value) => value switch { "yes" => L("Yes", "Ya"), "no" => L("No", "Tidak"), _ => value };

    /// <summary>A stored value the way people write it. Empty when nobody filled it in.</summary>
    public static string ExtraText(ExtraValue extra, string locale) => extra switch
    {
        { Value: null } => "",
        { Field.Type: FieldType.Number } => Numbers.Format(decimal.Parse(extra.Value, CultureInfo.InvariantCulture), locale),
        { Field.Type: FieldType.Date } => Day(DateOnly.ParseExact(extra.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture)),
        { Field.Type: FieldType.YesNo } => YesNo(extra.Value),
        _ => extra.Value,
    };

    public static string Day(DateOnly day) => day.ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    public static string Column(string key) => key switch
    {
        Columns.Code => L("Item code (required)", "Kode barang (wajib)"),
        Columns.Name => L("Item name", "Nama barang"),
        Columns.Quantity => L("Quantity counted (required)", "Jumlah dihitung (wajib)"),
        Columns.Unit => L("Unit, for example pcs or box", "Satuan, misalnya pcs atau dus"),
        Columns.PerPack => L("Units inside one pack", "Isi per kemasan"),
        Columns.Site => L("Site or warehouse", "Lokasi atau gudang"),
        Columns.Line => L("Line number or ID", "Nomor atau ID baris"),
        _ => key,
    };

    public static string RowProblem(ReviewedRow row) => row.Problem switch
    {
        "code_missing" => L("The item code is empty.", "Kode barang kosong."),
        "item_unknown" => L($"No item uses the code {row.Code}.", $"Tidak ada barang dengan kode {row.Code}."),
        "item_archived" => L($"{row.Code} is archived. Restore it on the item page to count it.", $"{row.Code} diarsipkan. Aktifkan kembali di halaman barang untuk menghitungnya."),
        "site_missing" => L("The site is empty.", "Lokasi kosong."),
        "site_unknown" => L($"No open site is called {row.SiteText}.", $"Tidak ada lokasi buka bernama {row.SiteText}."),
        "quantity_missing" => L("The quantity is empty. Empty means not counted, so write 0 if none were found.", "Jumlah kosong. Kosong berarti belum dihitung, jadi tulis 0 jika memang tidak ada."),
        "quantity_unreadable" => L($"{row.QuantityText} is not a quantity in this file's number format.", $"{row.QuantityText} bukan jumlah dalam format angka berkas ini."),
        "quantity_fraction" => L($"{row.QuantityText} {row.UnitText} would leave a fraction this item cannot have.", $"{row.QuantityText} {row.UnitText} menyisakan pecahan yang tidak mungkin untuk barang ini."),
        "quantity_range" or "quantity_negative" => L("The quantity is out of range.", "Jumlah di luar batas."),
        "unit_missing" => L("The unit is missing. Choose what was counted.", "Satuan belum ada. Pilih yang dihitung."),
        "unit_unknown" => L($"{row.Item!.Code} has no pack called {row.UnitText}. Choose what was counted, or add the pack on the item page.", $"{row.Item!.Code} tidak punya kemasan {row.UnitText}. Pilih yang dihitung, atau tambahkan kemasannya di halaman barang."),
        "unit_ambiguous" => L($"{row.Item!.Code} has more than one size of {row.UnitText}. Look at the pack and choose.", $"{row.Item!.Code} punya lebih dari satu isi untuk {row.UnitText}. Lihat kemasannya dan pilih."),
        "pack_size_mismatch" => L($"{row.Item!.Code} has no pack with this size: {row.UnitText}.", $"{row.Item!.Code} tidak punya kemasan dengan isi ini: {row.UnitText}."),
        "line_repeated" => L($"Line {row.Line} appears more than once. Leave out the copy.", $"Baris {row.Line} muncul lebih dari sekali. Keluarkan salinannya."),
        "looks_repeated" => L("Another row says exactly the same. Was this counted separately?", "Ada baris lain yang sama persis. Apakah ini dihitung terpisah?"),
        "formula" => L("This row contains a formula. Enter the counted value.", "Baris ini berisi rumus. Isi nilai yang dihitung."),
        _ => "",
    };

    public static string Setting(string field) => field.StartsWith("module:") ? Module(field[7..]) : field switch
    {
        nameof(BusinessSettings.Currency) => L("Currency", "Mata uang"),
        nameof(BusinessSettings.TimeZone) => L("Time zone", "Zona waktu"),
        nameof(BusinessSettings.Locale) => L("Number and date format", "Format angka dan tanggal"),
        nameof(BusinessSettings.SeparateReviewer) => L("Second person approves corrections, losses and orders", "Koreksi, kehilangan, dan pembelian disetujui orang kedua"),
        _ => field,
    };

    public static string SettingValue(string value) => value switch
    {
        "on" => L("On", "Aktif"),
        "off" => L("Off", "Tidak aktif"),
        "id-ID" => L("Indonesian (1.250,5)", "Indonesia (1.250,5)"),
        "en" => L("English (1,250.5)", "Inggris (1,250.5)"),
        _ => Zone(value),
    };

    public static string Zone(string id) => id switch
    {
        "Asia/Jakarta" => "Jakarta (WIB)",
        "Asia/Makassar" => "Makassar (WITA)",
        "Asia/Jayapura" => "Jayapura (WIT)",
        "Asia/Kuala_Lumpur" => "Kuala Lumpur",
        "Asia/Singapore" => "Singapore",
        "Etc/UTC" => "UTC",
        _ => id,
    };

    public static string At(DateTimeOffset time, string zone)
    {
        var local = TimeZoneInfo.ConvertTime(time, TimeZoneInfo.FindSystemTimeZoneById(zone));
        var suffix = zone switch { "Asia/Jakarta" => "WIB", "Asia/Makassar" => "WITA", "Asia/Jayapura" => "WIT", _ => Zone(zone) };
        return $"{local.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture)} {suffix}";
    }

    public static string AuditAction(string action) => action switch
    {
        "business.created" => L("Created the business", "Membuat usaha"),
        "site.added" => L("Added a site", "Menambah lokasi"),
        "site.closed" => L("Closed a site", "Menutup lokasi"),
        "site.reopened" => L("Reopened a site", "Membuka kembali lokasi"),
        "person.invited" => L("Invited a person", "Mengundang orang"),
        "person.joined" => L("Joined the business", "Bergabung dengan usaha"),
        "person.suspended" => L("Suspended a person", "Menonaktifkan orang"),
        "person.reactivated" => L("Restored a person", "Mengaktifkan kembali orang"),
        "invitation.revoked" => L("Withdrew an invitation", "Membatalkan undangan"),
        "role.granted" => L("Gave a role", "Memberi peran"),
        "role.ended" => L("Removed a role", "Mencabut peran"),
        "settings.published" => L("Published settings", "Menerbitkan pengaturan"),
        "import.started" => L("Uploaded an opening count", "Mengunggah hitungan stok awal"),
        "import.row_fix" => L("Corrected an import row", "Memperbaiki baris impor"),
        "import.row_exclude" => L("Left out import rows", "Mengeluarkan baris impor"),
        "import.row_undo" => L("Undid a decision on an import row", "Membatalkan keputusan baris impor"),
        "import.row_confirm" => L("Kept an equal import row", "Mempertahankan baris impor yang sama"),
        "stock.received" => L("Received a delivery", "Menerima barang"),
        "stock.issued" => L("Took goods out", "Mengeluarkan barang"),
        "stock.reserved" => L("Reserved goods for a customer", "Menyimpan barang untuk pelanggan"),
        "hold.released" => L("Gave reserved goods back", "Melepas barang pesanan"),
        "hold.moved" => L("Moved a reservation to another place", "Memindahkan pesanan ke tempat lain"),
        "stock.moved" => L("Moved goods", "Memindahkan barang"),
        "order.started" => L("Started an order", "Memulai pembelian"),
        "order.submitted" => L("Asked for approval of an order", "Meminta persetujuan pembelian"),
        "order.approved" => L("Approved an order", "Menyetujui pembelian"),
        "order.rejected" => L("Sent an order back to the buyer", "Mengembalikan pembelian"),
        "order.sent" => L("Sent an order to the supplier", "Mengirim pembelian ke pemasok"),
        "order.revised" => L("Opened an order for changes", "Membuka pembelian untuk diubah"),
        "order.rescheduled" => L("Changed the expected delivery", "Mengubah perkiraan tiba"),
        "order.cancelled" => L("Cancelled an order", "Membatalkan pembelian"),
        "order.closed_short" => L("Stopped waiting for part of an order", "Berhenti menunggu sebagian pembelian"),
        "reorder.set" => L("Set low-stock limits", "Mengatur batas stok"),
        "reorder.off" => L("Switched low-stock limits off", "Mematikan batas stok"),
        "reorder.ordered" => L("Put a low item on an order", "Memasukkan barang menipis ke pembelian"),
        "reorder.moved" => L("Planned a transfer for a low item", "Merencanakan pemindahan untuk barang menipis"),
        "reorder.wait" => L("Decided to wait with a low item", "Menunda pembelian barang menipis"),
        "supplier.saved" => L("Saved a supplier", "Menyimpan pemasok"),
        "stock.returned" => L("Took goods back from a customer", "Menerima retur pelanggan"),
        "exchange.started" => L("Started an exchange", "Memulai penukaran"),
        "exchange.closed" => L("Closed an exchange", "Menutup penukaran"),
        "transfer.sent" => L("Sent goods to another site", "Mengirim barang ke lokasi lain"),
        "transfer.arrived" => L("Received goods from another site", "Menerima barang dari lokasi lain"),
        "transfer.lost" => L("Wrote off goods lost on the way", "Menghapus barang yang hilang di perjalanan"),
        "aside.restocked" => L("Put goods back on sale", "Menjual lagi barang yang disisihkan"),
        "aside.sent_back" => L("Sent goods back to the supplier", "Mengirim barang kembali ke pemasok"),
        "aside.written_off" => L("Wrote goods off", "Menghapus barang dari stok"),
        "place.added" => L("Added a storage place", "Menambah tempat simpan"),
        "place.closed" => L("Closed a storage place", "Menutup tempat simpan"),
        "place.reopened" => L("Reopened a storage place", "Membuka kembali tempat simpan"),
        "hold.expired" => L("Released a reservation after its last day", "Melepas pesanan setelah hari terakhirnya"),
        "hold.extended" => L("Changed the last day of a reservation", "Mengubah hari terakhir pesanan"),
        "stock.cancelled" => L("Cancelled a document", "Membatalkan dokumen"),
        "stock.corrected" => L("Corrected stock directly", "Mengoreksi stok langsung"),
        "count.started" => L("Started a count", "Memulai hitungan"),
        "count.submitted" => L("Handed in a count", "Menyerahkan hitungan"),
        "count.shortage" => L("Found fewer goods than were promised", "Menemukan barang lebih sedikit dari yang dijanjikan"),
        "count.agreed" => L("Finished a count without differences", "Menyelesaikan hitungan tanpa selisih"),
        "count.approved" => L("Approved a count", "Menyetujui hitungan"),
        "count.moved" => L("Stock moved during a count", "Stok berubah selama hitungan"),
        "count.sent_back" => L("Asked for another count", "Meminta hitung ulang"),
        "count.taken_over" => L("Took over a count", "Mengambil alih hitungan"),
        "count.discarded" => L("Discarded a count", "Membuang hitungan"),
        "work.discarded" => L("Discarded a draft", "Membuang draf"),
        "work.taken_over" => L("Took over a draft", "Mengambil alih draf"),
        "stock.opening" => L("Added an opening count to stock", "Memasukkan stok awal ke stok"),
        "import.saved" => L("Saved an opening count", "Menyimpan stok awal"),
        "import.reopened" => L("Reopened an opening count", "Membuka lagi stok awal"),
        "import.discarded" => L("Discarded an import", "Membuang impor"),
        "import.taken_over" => L("Took over an import", "Mengambil alih impor"),
        "item.added" => L("Added an item", "Menambah barang"),
        "item.renamed" => L("Changed item details", "Mengubah data barang"),
        "business.paused" => L("Paused the business", "Menjeda usaha"),
        "business.resumed" => L("Resumed the business", "Melanjutkan usaha"),
        "business.taken_along" => L("Downloaded everything", "Mengunduh semua data"),
        "ledger.disputed" => L("Found stock that disagrees with its history", "Menemukan stok yang tidak cocok dengan riwayatnya"),
        "ledger.settled" => L("Found stock and history in agreement again", "Stok dan riwayat sudah cocok lagi"),
        "report.downloaded" => L("Downloaded a report", "Mengunduh laporan"),
        "item.described" => L("Changed extra details", "Mengubah isian tambahan"),
        "field.added" => L("Added an extra field", "Menambah data tambahan"),
        "field.changed" => L("Changed an extra field", "Mengubah data tambahan"),
        "field.hidden" => L("Hid an extra field", "Menyembunyikan data tambahan"),
        "field.shown" => L("Showed an extra field again", "Menampilkan lagi data tambahan"),
        "item.archived" => L("Archived an item", "Mengarsipkan barang"),
        "item.restored" => L("Restored an item", "Mengaktifkan kembali barang"),
        "pack.added" => L("Added a pack", "Menambah kemasan"),
        "pack.resized" => L("Changed a pack size", "Mengubah isi kemasan"),
        "pack.retired" => L("Stopped buying a pack", "Berhenti membeli kemasan"),
        "code.added" => L("Added a printed code", "Menambah kode cetak"),
        "code.issued" => L("Made a label code", "Membuat kode label"),
        "code.ended" => L("Stopped using a code", "Berhenti memakai kode"),
        _ => action,
    };

    public static string AuditSubject(string action, string subject) => action == "report.downloaded" ? ReportText.Name(subject) : subject;

    public static string AuditDetail(string key, string value) => key switch
    {
        "role" => $"{L("Role", "Peran")}: {Role(value)}",
        "site" => $"{L("Site", "Lokasi")}: {(value == "*" ? L("all sites", "semua lokasi") : value)}",
        "template" => $"{L("Template", "Templat")}: {Template(value)}",
        "name" => $"{L("Name", "Nama")}: {value}",
        "row" => $"{L("Row", "Baris")}: {value}",
        "rows" => $"{L("Rows", "Jumlah baris")}: {value}",
        "positions" => $"{L("Opening quantities", "Jumlah stok awal")}: {value}",
        "note" => $"{L("Reason", "Alasan")}: {value}",
        "by" => $"{L("Document", "Dokumen")}: {value}",
        "counter" => $"{L("Counter", "Penghitung")}: {value}",
        "review" => value == "direct" ? L("Decided alone, no second person", "Diputuskan sendiri, tanpa orang kedua") : L("Checked by a second person", "Diperiksa orang kedua"),
        "from" => $"{L("Taken from", "Diambil dari")}: {value}",
        "version" => $"{L("Version", "Versi")}: {value}",
        "size" => $"{L("Contents", "Isi")}: {value.Replace(" > ", L(" to ", " menjadi "))}",
        "code" => $"{L("Code", "Kode")}: {value}",
        "unit" => $"{L("Counted in", "Dihitung dalam")}: {Unit(value)}",
        "before" => $"{L("Before", "Sebelumnya")}: {value}",
        "item" => $"{L("Item", "Barang")}: {value}",
        "limits" => $"{L("Lowest and target", "Batas dan target")}: {value.Replace(" > ", L(" to ", " sampai "))}",
        "found" => $"{L("Found", "Ditemukan")}: {value}",
        "promised" => $"{L("Promised", "Dijanjikan")}: {value}",
        "amount" => $"{L("Units", "Satuan")}: {value}",
        "until" => $"{L("Day", "Hari")}: {string.Join(L(" to ", " menjadi "), value.Split(" > ").Select(d => Day(DateOnly.ParseExact(d, "yyyy-MM-dd"))))}",
        "period" => $"{L("Days", "Hari")}: {string.Join(L(" to ", " sampai "), value.Split(" > ").Select(d => Day(DateOnly.ParseExact(d, "yyyy-MM-dd"))))}",
        "find" => $"{L("Search", "Pencarian")}: {value}",
        "required" => value == "on" ? L("Must be filled in", "Wajib diisi") : L("Optional", "Opsional"),
        _ when key.StartsWith(ExtraFields.Prefix) && value.Split('\n') is [var was, var now] =>
            $"{key[ExtraFields.Prefix.Length..]}: {(was.Length == 0 ? "" : $"{YesNo(was)} {L("to", "menjadi")} ")}{(now.Length == 0 ? L("empty", "kosong") : YesNo(now))}",
        _ when value.Split(" > ") is [var before, var after] => $"{Setting(key)}: {SettingValue(before)} {L("to", "menjadi")} {SettingValue(after)}",
        _ => $"{key}: {value}",
    };

    public static string Message(Error error) => error.Code switch
    {
        "last_owner" => L("This business needs at least one active owner. Give another person the owner role first.", "Usaha ini perlu paling sedikit satu pemilik aktif. Beri peran pemilik kepada orang lain dulu."),
        "reviewers_needed" => L("Approval by a second person needs two active people who can approve corrections. Invite or keep a second one first.", "Persetujuan orang kedua memerlukan dua orang aktif yang bisa menyetujui koreksi. Undang atau pertahankan orang kedua dulu."),
        "incompatible_duties" => L($"One person cannot both count stock and approve the correction: {Names(error)}. Remove one of the two roles.", $"Satu orang tidak boleh menghitung stok sekaligus menyetujui koreksinya: {Names(error)}. Cabut salah satu perannya."),
        "last_site" => L("This is the only open site. Add or reopen another one before you close it.", "Ini satu-satunya lokasi yang buka. Tambah atau buka lokasi lain sebelum menutupnya."),
        "site_has_stock" => L("This site still has stock. Bring it to zero with a count or move it before you close the site.", "Lokasi ini masih punya stok. Nolkan lewat hitungan atau pindahkan dulu sebelum menutupnya."),
        "site_has_work" => L($"Finish or discard this work at the site first: {Names(error)}.", $"Selesaikan atau buang dulu pekerjaan di lokasi ini: {Names(error)}."),
        "site_code_taken" => L("Another site already uses this code. Choose a different one.", "Kode ini sudah dipakai lokasi lain. Pilih kode yang berbeda."),
        "site_code_format" => L("Use 1 to 12 letters, digits or hyphens, for example JKT or GUDANG-2.", "Gunakan 1 sampai 12 huruf, angka, atau tanda hubung, misalnya JKT atau GUDANG-2."),
        "name_required" => L("Enter a name of up to 100 characters.", "Isi nama, paling banyak 100 karakter."),
        "email_invalid" => L("Enter a full email address, for example name@example.com.", "Isi alamat email lengkap, misalnya nama@example.com."),
        "role_required" => L("Choose a role.", "Pilih peran."),
        "site_required" => L("Choose a site, or choose all sites.", "Pilih lokasi, atau pilih semua lokasi."),
        "role_needs_all_sites" => L("This role covers the whole business. Choose all sites.", "Peran ini berlaku untuk seluruh usaha. Pilih semua lokasi."),
        "already_has_role" => L("This person already has that role there.", "Orang ini sudah punya peran itu di sana."),
        "settings_changed" => L("Someone published other settings while you were editing. Check the current settings, then make your change again.", "Ada orang lain yang menerbitkan pengaturan saat Anda mengubahnya. Periksa pengaturan terbaru, lalu ulangi perubahan Anda."),
        "catalog_required" => L("The product catalog must stay on.", "Katalog barang harus tetap aktif."),
        "reservations_need_issue" => L("Reserving stock needs the issue goods feature. Turn both on, or turn reservations off.", "Pemesanan stok memerlukan fitur keluarkan barang. Aktifkan keduanya, atau matikan pemesanan."),
        "returns_need_issue" => L("Customer returns need the issue goods feature. Turn both on, or turn returns off.", "Retur pelanggan memerlukan fitur keluarkan barang. Aktifkan keduanya, atau matikan retur."),
        "unknown_currency" or "unknown_locale" or "unknown_time_zone" or "unknown_module" or "unknown_template" => L("Choose one of the listed options.", "Pilih salah satu pilihan yang tersedia."),
        "invitation_gone" => L("This invitation link no longer works. It may have expired, been used or been withdrawn. Ask the person who invited you for a new one.", "Tautan undangan ini tidak berlaku lagi. Mungkin sudah kedaluwarsa, terpakai, atau dibatalkan. Minta tautan baru kepada orang yang mengundang Anda."),
        "invitation_other_email" => L("This invitation is for a different email address. Sign in with the invited address.", "Undangan ini untuk alamat email lain. Masuk dengan alamat yang diundang."),
        "membership_suspended" => L("Your access to this business is suspended. Ask an owner to restore it.", "Akses Anda ke usaha ini dinonaktifkan. Minta pemilik untuk mengaktifkannya kembali."),
        "business_paused" => L("This business is paused, so nothing can be changed. An owner can resume it in settings. What you typed was not saved.", "Usaha ini sedang dijeda, jadi tidak ada yang bisa diubah. Pemilik bisa melanjutkannya di pengaturan. Yang Anda ketik belum tersimpan."),
        "business_closed" => L("This business account is suspended or closed.", "Akun usaha ini dinonaktifkan atau ditutup."),
        "permission_needed" => L("Your role does not include this page.", "Peran Anda tidak mencakup halaman ini."),
        "module_off" => L($"This business does not use this feature: {Module(error.Field!)}. An owner can turn it on in settings.", $"Usaha ini tidak memakai fitur ini: {Module(error.Field!)}. Pemilik bisa mengaktifkannya di pengaturan."),
        "item_name_required" => L("Enter the item name, up to 200 characters.", "Isi nama barang, paling banyak 200 karakter."),
        "extra_name" => L("Enter a name of up to 60 characters in at least one language.", "Isi nama, paling banyak 60 karakter, paling sedikit dalam satu bahasa."),
        "extra_name_taken" => L("Another extra field already has this name.", "Data tambahan lain sudah memakai nama ini."),
        "extra_choices" => L("Enter 2 to 50 choices separated by commas, each up to 60 characters.", "Isi 2 sampai 50 pilihan, dipisahkan koma, masing-masing paling banyak 60 karakter."),
        "extra_choice_used" => L($"Items still use: {Names(error)}. Give those items another choice first.", $"Masih dipakai barang: {Names(error)}. Ganti dulu pilihan di barang itu."),
        "extra_full" => L("A business can have up to 20 extra fields, hidden ones included.", "Satu usaha bisa punya paling banyak 20 data tambahan, termasuk yang disembunyikan."),
        "extra_required" => L($"Fill in {Extra(error)}.", $"Isi {Extra(error)}."),
        "extra_choice" => L($"Choose one of the listed options for {Extra(error)}.", $"Pilih salah satu pilihan untuk {Extra(error)}."),
        "extra_number" => L($"Enter a smaller number with up to six decimals for {Extra(error)}.", $"Isi angka yang lebih kecil, paling banyak enam desimal, untuk {Extra(error)}."),
        "extra_date" => L($"Choose a full date for {Extra(error)}.", $"Pilih tanggal lengkap untuk {Extra(error)}."),
        "extra_long" => L($"Keep {Extra(error)} under 200 characters.", $"{Extra(error)} paling banyak 200 karakter."),
        "extra_first" => L($"Fill in {Extra(error)} under Edit extra details first.", $"Isi {Extra(error)} di Ubah isian tambahan dulu."),
        "extra_nothing" => L("Fill in at least one row.", "Isi paling sedikit satu baris."),
        "unit_required" => L("Choose the unit you count this item in.", "Pilih satuan untuk menghitung barang ini."),
        "scale_range" => L("Pieces are counted whole. Choose fewer decimals for this unit.", "Buah dihitung utuh. Pilih lebih sedikit desimal untuk satuan ini."),
        "sku_format" => L("Use letters A to Z, digits, spaces and . _ / + - for the item code, up to 60 characters.", "Gunakan huruf A sampai Z, angka, spasi, dan . _ / + - untuk kode barang, paling banyak 60 karakter."),
        "sku_taken" => L($"Another item already uses this code: {Names(error)}.", $"Kode ini sudah dipakai barang lain: {Names(error)}."),
        "variants_off" => L("Turn on sizes and colors in settings first.", "Aktifkan ukuran dan warna di pengaturan dulu."),
        "too_many_variants" => L("This makes more than 100 combinations. Add them in smaller groups.", "Ini menghasilkan lebih dari 100 kombinasi. Tambahkan dalam kelompok yang lebih kecil."),
        "option_long" => L("Keep each size, color or material under 60 characters.", "Setiap ukuran, warna, atau bahan paling banyak 60 karakter."),
        "option_required" => L($"Enter at least one value for: {Axis(error.Field!)}.", $"Isi paling sedikit satu nilai untuk: {Axis(error.Field!)}."),
        "no_variants" => L("This item was added without sizes or colors. Add a new item for the variants.", "Barang ini ditambahkan tanpa ukuran atau warna. Tambahkan barang baru untuk variannya."),
        "variants_exist" => L("All of these combinations already exist.", "Semua kombinasi ini sudah ada."),
        "variant_exists" => L("Another active item already has the same size and color. Archive that one first.", "Barang aktif lain sudah punya ukuran dan warna yang sama. Arsipkan barang itu dulu."),
        "pack_label_required" => L("Enter a pack name of up to 40 characters, for example Box.", "Isi nama kemasan, paling banyak 40 karakter, misalnya Dus."),
        "pack_label_taken" => L("This item already has a pack with that name. To change what is inside it, use Change contents.", "Barang ini sudah punya kemasan dengan nama itu. Untuk mengubah isinya, gunakan Ubah isi."),
        "pack_fixed" => L("This pack can no longer be changed.", "Kemasan ini tidak bisa diubah lagi."),
        "factor_range" => L("Enter how much is inside one pack, as a number above zero.", "Isi jumlah di dalam satu kemasan, berupa angka lebih dari nol."),
        "factor_fraction" => L("This size would leave a fraction that the item cannot be counted in. Enter a whole number, or allow fewer decimals.", "Isi ini menyisakan pecahan yang tidak bisa dihitung untuk barang ini. Isi angka bulat, atau kurangi desimalnya."),
        "factor_same" => L("The pack already has these contents.", "Isi kemasan ini memang sudah sebanyak itu."),
        "number_format" => error.Names is ["id-ID"] ? L("Write the number as 1250 or 1.250,5. This business uses a comma for decimals.", "Tulis angkanya seperti 1250 atau 1.250,5. Usaha ini memakai koma untuk desimal.") : L("Write the number as 1250 or 1,250.5. This business uses a point for decimals.", "Tulis angkanya seperti 1250 atau 1,250.5. Usaha ini memakai titik untuk desimal."),
        "file_empty" => L("Choose a file with column names in the first row and at least one row below.", "Pilih berkas dengan nama kolom di baris pertama dan paling sedikit satu baris di bawahnya."),
        "file_large" => L("This file is too large. The limit is 5 MB.", "Berkas ini terlalu besar. Batasnya 5 MB."),
        "file_type" => L("Choose a .csv or .xlsx file. Save an older .xls file as .xlsx first.", "Pilih berkas .csv atau .xlsx. Simpan berkas .xls lama sebagai .xlsx dulu."),
        "file_unreadable" => L("This file is damaged or incomplete. Open it in your spreadsheet program, save it again and retry.", "Berkas ini rusak atau tidak lengkap. Buka di program spreadsheet Anda, simpan lagi, lalu coba ulang."),
        "file_macros" => L("This workbook contains macros. Save it as .xlsx or .csv and retry.", "Berkas ini berisi makro. Simpan sebagai .xlsx atau .csv lalu coba ulang."),
        "file_rows" => L("This file has more than 10,000 rows. Split it, for example by site.", "Berkas ini punya lebih dari 10.000 baris. Bagi berkasnya, misalnya per lokasi."),
        "file_columns" => L("This file has more than 40 columns. Keep only the columns you need.", "Berkas ini punya lebih dari 40 kolom. Sisakan kolom yang diperlukan saja."),
        "file_text" => L("A cell in this file is longer than 500 characters.", "Ada sel di berkas ini yang lebih dari 500 karakter."),
        "counted_on" => L("Choose the day of the count, up to one year ago and not in the future.", "Pilih tanggal hitungan, paling lama setahun lalu dan bukan di masa depan."),
        "column_code" => L("Choose the column that holds the item code.", "Pilih kolom yang berisi kode barang."),
        "column_quantity" => L("Choose the column that holds the quantity.", "Pilih kolom yang berisi jumlah."),
        "column_site" => L("Choose the site column, or the one site where everything was counted.", "Pilih kolom lokasi, atau satu lokasi tempat semuanya dihitung."),
        "column_unit" => L("Choose a unit column, or tick the box that says every quantity counts single units. Not both.", "Pilih kolom satuan, atau centang kotak bahwa semua jumlah dihitung per satuan. Jangan keduanya."),
        "column_twice" => L("Each column can be used only once.", "Setiap kolom hanya bisa dipakai sekali."),
        "note_required" => L("Write how you checked this, so others can follow it later.", "Tulis cara Anda memeriksanya, supaya orang lain bisa menelusurinya nanti."),
        "note_long" => L("Keep the note under 300 characters.", "Catatan paling banyak 300 karakter."),
        "fix_empty" => L("Choose or enter the corrected value.", "Pilih atau isi nilai yang benar."),
        "quantity_range" => L("Enter a quantity of zero or more.", "Isi jumlah nol atau lebih."),
        "unit_unknown" => L("Choose a pack of this item.", "Pilih kemasan dari barang ini."),
        "opening_too_late" => L($"These items already moved at this site: {Names(error)}. Reopen this count, leave them out, and count them as a normal stock count instead.", $"Barang ini sudah bergerak di lokasi ini: {Names(error)}. Buka lagi hitungan ini, keluarkan barangnya, lalu hitung lewat hitungan stok biasa."),
        "counting_now" => L($"You are counting these items: {Names(error)}. Hand in the count before you move them, or ask someone else to save this.", $"Anda sedang menghitung barang ini: {Names(error)}. Serahkan hitungannya sebelum memindahkan barang, atau minta orang lain menyimpannya."),
        "counter_required" => L("Choose someone who may count at this site.", "Pilih orang yang boleh menghitung di lokasi ini."),
        "count_large" => L("One count holds up to 200 items. Count one category at a time.", "Satu hitungan memuat paling banyak 200 barang. Hitung satu kategori setiap kali."),
        "count_nothing" => L("There is nothing to count with this choice. Choose to scan items instead.", "Tidak ada yang dihitung dengan pilihan ini. Pilih memindai barang saja."),
        "count_empty" => L("Scan at least one item before you hand in the count.", "Pindai paling sedikit satu barang sebelum menyerahkan hitungan."),
        "count_closed" => L("This count already moved on.", "Hitungan ini sudah berlanjut."),
        "count_changed" => L("This count changed after you opened the page. Check it again.", "Hitungan ini berubah setelah Anda membuka halaman. Periksa lagi."),
        "count_not_yours" => L("Only the person who started this count or an approver can discard it.", "Hanya orang yang memulai hitungan ini atau penyetuju yang bisa membuangnya."),
        "stock_moved" => L("Stock changed after you opened this page. Count this item again.", "Stok berubah setelah Anda membuka halaman ini. Hitung ulang barang ini."),
        "no_difference" => L("That is the quantity AdaStok already has. Nothing to correct.", "Jumlah itu sudah sama dengan AdaStok. Tidak ada yang perlu dikoreksi."),
        "stock_disputed" => L($"Stock and history disagree for: {Names(error)}. These items cannot move until the person who runs the AdaStok server has repaired it. Nothing was changed.", $"Stok dan riwayat tidak cocok untuk: {Names(error)}. Barang ini tidak bisa bergerak sampai pengelola server AdaStok memperbaikinya. Tidak ada yang berubah."),
        "goods_gone" => L($"Part of these goods already left: {Names(error)}. Cancel the later document first, or correct the difference with a stock count.", $"Sebagian barang ini sudah keluar: {Names(error)}. Batalkan dokumen yang lebih baru dulu, atau perbaiki selisihnya lewat hitungan stok."),
        "already_cancelled" => L("This document was already cancelled.", "Dokumen ini sudah dibatalkan."),
        "cannot_cancel" => L("This kind of document cannot be cancelled.", "Dokumen jenis ini tidak bisa dibatalkan."),
        "cannot_replace" => L("Cancel the document before you enter it again.", "Batalkan dokumennya dulu sebelum memasukkannya lagi."),
        "other_person_needed" => L("This business requires a second person. Ask someone else who can approve corrections to cancel it.", "Usaha ini mewajibkan orang kedua. Minta orang lain yang bisa menyetujui koreksi untuk membatalkannya."),
        "slip_taken" => L($"This slip number is now used by {Names(error)}.", $"Nomor surat jalan ini sekarang dipakai oleh {Names(error)}."),
        "work_date" => L("Choose a date within the last 60 days, not in the future.", "Pilih tanggal dalam 60 hari terakhir, bukan di masa depan."),
        "supplier_required" => L("Enter the supplier's name.", "Isi nama pemasok."),
        "slip_required" => L("Copy the number from the slip, or tick that the delivery came without one.", "Salin nomor dari surat jalan, atau centang bahwa kiriman datang tanpa surat jalan."),
        "slip_both" => L("You entered a slip number and also ticked that there is none. Keep one of them.", "Anda mengisi nomor surat jalan dan juga mencentang tanpa surat jalan. Pilih salah satu."),
        "slip_long" => L("The slip number can have up to 60 characters.", "Nomor surat jalan paling banyak 60 karakter."),
        "issue_reason" => L("Choose why the goods are leaving.", "Pilih mengapa barang keluar."),
        "issue_note" => L("Describe the other reason in the note.", "Jelaskan alasan lain itu di catatan."),
        "item_not_received" => L($"{Names(error)} is archived, so it cannot be received. Restore it first.", $"{Names(error)} diarsipkan, jadi tidak bisa diterima. Aktifkan kembali dulu."),
        "quantity_is_code" => L($"{Names(error)} looks like a barcode, not a quantity. Nothing was saved. Scan it in the scan field, and type the number of packs here.", $"{Names(error)} tampak seperti barcode, bukan jumlah. Tidak ada yang tersimpan. Pindai di kolom pindai, dan ketik jumlah kemasan di sini."),
        "line_fraction" => L("This pack is counted whole. Enter a whole number, or add the loose units as their own line.", "Kemasan ini dihitung utuh. Isi angka bulat, atau tambahkan satuan lepas sebagai baris sendiri."),
        "looks_received" => L($"A delivery with the same goods is already saved: {Names(error)}. Say how you know this is another one.", $"Kiriman dengan barang yang sama sudah tersimpan: {Names(error)}. Tulis bagaimana Anda tahu ini kiriman lain."),
        "work_empty" or "work_blank" => L("Enter every quantity before you confirm. Nothing was saved to stock.", "Isi semua jumlah sebelum mengonfirmasi. Tidak ada yang masuk ke stok."),
        "work_changed" => L("The draft changed after you opened this page. Check the quantities again.", "Draf berubah setelah Anda membuka halaman ini. Periksa jumlahnya lagi."),
        "work_closed" => L("This draft is already finished.", "Draf ini sudah selesai."),
        "work_full" => L("A document holds up to 200 lines. Save this one and start another.", "Satu dokumen memuat paling banyak 200 baris. Simpan yang ini dan mulai yang baru."),
        "work_held" => L($"{Names(error)} is working on this draft. Take it over first.", $"{Names(error)} sedang mengerjakan draf ini. Ambil alih dulu."),
        "open_work" => L($"Finish or discard these drafts before you switch the feature off: {Names(error)}.", $"Selesaikan atau buang draf ini sebelum mematikan fiturnya: {Names(error)}."),
        "only_reserved_left" => L($"Part of this stock is reserved for customers: {Names(error)}. Take less, or give a reservation back first. Nothing was changed.", $"Sebagian stok ini sudah dipesan pelanggan: {Names(error)}. Kurangi jumlahnya, atau lepaskan pesanan dulu. Tidak ada yang berubah."),
        "hold_changed" => L($"The reservation has less left than that: {Names(error)}. Check what is left. Nothing was changed.", $"Sisa pesanan lebih sedikit dari itu: {Names(error)}. Periksa sisanya. Tidak ada yang berubah."),
        "not_free_there" => L($"That place does not have enough free pieces of {Names(error)}. Choose another place or move goods there first.", $"Tempat itu tidak punya cukup {Names(error)} yang bebas. Pilih tempat lain atau pindahkan barang ke sana dulu."),
        "order_date" => L("Choose the expected day, from today up to one year ahead.", "Pilih perkiraan hari tiba, mulai hari ini sampai setahun ke depan."),
        "order_changed" => L("This order changed after you opened the page. Check it again.", "Pembelian ini berubah setelah Anda membuka halaman. Periksa lagi."),
        "order_empty" => L("Add at least one item first.", "Tambahkan paling sedikit satu barang dulu."),
        "order_blank" => L("Enter an amount for every item, or remove it.", "Isi jumlah setiap barang, atau hapus barangnya."),
        "order_needs_approval" => L("This business requires a second person. Ask for approval first.", "Usaha ini mewajibkan orang kedua. Minta persetujuan dulu."),
        "order_not_sent" => L($"Order {Names(error)} is not open for deliveries. The buyer has to finish the change and send it again. Your draft is kept.", $"Pembelian {Names(error)} belum terbuka untuk kiriman. Bagian pembelian harus menyelesaikan perubahan dan mengirimnya lagi. Draf Anda tetap tersimpan."),
        "order_done" => L($"Nothing is due on order {Names(error)} anymore.", $"Tidak ada lagi yang ditunggu pada pembelian {Names(error)}."),
        "order_site" => L("This order is for another site.", "Pembelian ini untuk lokasi lain."),
        "order_has_deliveries" => L($"Deliveries are booked on this order: {Names(error)}. Close the rest short instead.", $"Ada kiriman pada pembelian ini: {Names(error)}. Hentikan menunggu sisanya saja."),
        "not_on_order" => L($"{Names(error)} is not on the order. Ask the buyer to add it, or remove the line. Your draft is kept.", $"{Names(error)} tidak ada di pembelian. Minta bagian pembelian menambahkannya, atau hapus barisnya. Draf Anda tetap tersimpan."),
        "over_order" => L($"More arrived than the order still expects: {Names(error)}. Check the pack, or ask the buyer to change the order. Your draft is kept.", $"Yang datang lebih banyak dari yang ditunggu: {Names(error)}. Periksa kemasannya, atau minta bagian pembelian mengubah jumlahnya. Draf Anda tetap tersimpan."),
        "below_received" => L($"Part of this was already delivered or closed: {Names(error)}. The amount cannot be lower than that.", $"Sebagian sudah dikirim atau ditutup: {Names(error)}. Jumlahnya tidak bisa lebih kecil dari itu."),
        "replacement_came" => L("The supplier already replaced these goods, so this can no longer be cancelled.", "Pemasok sudah mengganti barang ini, jadi tidak bisa dibatalkan lagi."),
        "pack_not_bought" => L($"{Names(error)} is no longer bought. Choose the current pack.", $"{Names(error)} tidak dibeli lagi. Pilih kemasan yang sekarang."),
        "price_range" => L("Enter a price of zero or more, with up to four decimals.", "Isi harga nol atau lebih, paling banyak empat desimal."),
        "contact_long" => L("Keep the contact details under 200 characters.", "Kontak paling banyak 200 karakter."),
        "lead_days" => L("Enter a whole number of days from 0 to 365.", "Isi jumlah hari bulat dari 0 sampai 365."),
        "supplier_taken" => L("Another supplier already has this name.", "Pemasok lain sudah memakai nama ini."),
        "return_reason" => L("Write why the customer brought it back, so the next person knows what to check.", "Tulis alasan pelanggan mengembalikannya, supaya orang berikutnya tahu yang harus diperiksa."),
        "return_done" => L("Everything from this sale already came back.", "Semua barang dari penjualan ini sudah kembali."),
        "exchange_item" => L($"No active item is called {Names(error)}. Scan it, or type its item code with the size and color.", $"Tidak ada barang aktif bernama {Names(error)}. Pindai barangnya, atau ketik kode barang dengan ukuran dan warnanya."),
        "exchange_done" => L("This exchange is already finished.", "Penukaran ini sudah selesai."),
        "exchange_open" => L($"Finish or discard these first: {Names(error)}.", $"Selesaikan atau buang dulu: {Names(error)}."),
        "aside_delivery" => L("Choose the delivery these goods came from.", "Pilih kiriman asal barang ini."),
        "more_than_delivered" => L($"Delivery {Names(error)} did not have that many left. Lower the amount or choose another delivery.", $"Sisa di kiriman {Names(error)} tidak sebanyak itu. Kurangi jumlahnya atau pilih kiriman lain."),
        "sales_stopped" => L($"Sales are stopped for: {Names(error)}. A count found fewer pieces than were promised to customers. A manager has to settle it first. Nothing was changed.", $"Penjualan dihentikan untuk: {Names(error)}. Hitungan menemukan lebih sedikit dari yang dijanjikan ke pelanggan. Kepala cabang harus menyelesaikannya dulu. Tidak ada yang berubah."),
        "promised_more" => L($"Customers were promised more than was counted: {Names(error)}. Settle the reservations first, then count again.", $"Pelanggan dijanjikan lebih banyak dari yang dihitung: {Names(error)}. Selesaikan pesanannya dulu, lalu hitung ulang."),
        "correct_below_promised" => L($"{Names(error)} are promised to customers. Give reservations back first, or start a stock count, which stops sales until this is settled.", $"{Names(error)} sudah dijanjikan ke pelanggan. Lepaskan pesanan dulu, atau mulai hitungan stok, yang menghentikan penjualan sampai masalahnya selesai."),
        "count_stops_sales" => L("This count found fewer goods than were promised, so only someone who can approve corrections can discard it.", "Hitungan ini menemukan barang lebih sedikit dari yang dijanjikan, jadi hanya orang yang bisa menyetujui koreksi yang bisa membuangnya."),
        "reorder_target" => L("The amount to buy up to must be above zero and not below the limit.", "Jumlah tujuan harus lebih dari nol dan tidak di bawah batasnya."),
        "reorder_supplier" => L("Choose a supplier for this item first.", "Pilih pemasok untuk barang ini dulu."),
        "reorder_enough" => L("There is enough of this item again. The list below is up to date.", "Barang ini sudah cukup lagi. Daftar di bawah sudah terbaru."),
        "reorder_no_spare" => L("That site has nothing to spare anymore, or you may not move goods from there.", "Lokasi itu tidak punya sisa lagi, atau Anda tidak boleh memindahkan barang dari sana."),
        "arrival_date" => L("Choose the day the goods should arrive, up to 90 days ahead.", "Pilih perkiraan hari tiba, paling lama 90 hari ke depan."),
        "transfer_done" => L("Nothing of this transfer is on the way anymore.", "Tidak ada lagi barang pemindahan ini di perjalanan."),
        "site_expects" => L($"Goods are still on the way to this site: {Names(error)}. Receive or settle them first.", $"Masih ada barang menuju lokasi ini: {Names(error)}. Terima atau selesaikan dulu."),
        "move_to" => L("Choose where the goods go.", "Pilih tujuan barang."),
        "move_same" => L("Choose a different place. The goods are already there.", "Pilih tempat yang berbeda. Barangnya sudah ada di sana."),
        "aside_note" => L("Write what is wrong with the goods, so the next person can decide.", "Tulis apa yang rusak, supaya orang berikutnya bisa memutuskan."),
        "aside_choice" => L("Choose what happens to the goods.", "Pilih apa yang dilakukan dengan barangnya."),
        "aside_done" => L("Someone already decided about these goods. The list below is up to date.", "Barang ini sudah diputuskan orang lain. Daftar di bawah sudah terbaru."),
        "aside_nothing" => L("Nothing of this delivery is left to set aside.", "Tidak ada lagi barang dari kiriman ini yang bisa disisihkan."),
        "other_person_decides" => L("This business requires a second person. Someone who did not set these goods aside has to decide.", "Usaha ini mewajibkan orang kedua. Orang yang tidak menyisihkan barang ini harus memutuskan."),
        "no_supplier" => L("AdaStok does not know which delivery these came from. Set goods aside from the delivery's own page to send them back.", "AdaStok tidak tahu barang ini dari kiriman mana. Sisihkan barang dari halaman kirimannya untuk mengirimnya kembali."),
        "more_than_left" => L($"That is more than is left: {Names(error)}. Nothing was changed.", $"Itu lebih banyak dari sisanya: {Names(error)}. Tidak ada yang berubah."),
        "later_documents" => L($"Later documents build on this one: {Names(error)}. Cancel those first.", $"Ada dokumen lanjutan dari dokumen ini: {Names(error)}. Batalkan itu dulu."),
        "place_code_format" => L("Use 1 to 12 letters, digits or hyphens, for example BACK or RAK-2.", "Gunakan 1 sampai 12 huruf, angka, atau tanda hubung, misalnya GUDANG atau RAK-2."),
        "place_code_taken" => L("This site already has a place with that code.", "Lokasi ini sudah punya tempat dengan kode itu."),
        "place_name" => L("Enter a name of up to 60 characters.", "Isi nama, paling banyak 60 karakter."),
        "place_has_stock" => L("This place still holds goods. Move them before you close it.", "Tempat ini masih berisi barang. Pindahkan dulu sebelum menutupnya."),
        "hold_empty" => L("Nothing is left on this reservation.", "Tidak ada sisa pada pesanan ini."),
        "hold_date" => L("Choose a last day from today up to one year ahead.", "Pilih hari terakhir mulai hari ini sampai setahun ke depan."),
        "party_long" => L("Keep the customer name or order number under 100 characters.", "Nama pelanggan atau nomor pesanan paling banyak 100 karakter."),
        "release_nothing" => L("Enter how much to give back.", "Isi jumlah yang dilepas."),
        "not_on_source" => L($"{Names(error)} is not part of this document. Nothing was added.", $"{Names(error)} bukan bagian dari dokumen ini. Tidak ada yang ditambahkan."),
        "not_enough" => L($"There is not enough stock of: {Names(error)}. Nothing was changed.", $"Stok tidak cukup untuk: {Names(error)}. Tidak ada yang berubah."),
        "command_reused" => L("This form was already used for something else. Open the page again.", "Formulir ini sudah dipakai untuk hal lain. Buka lagi halamannya."),
        "import_unresolved" => L("Some rows still need a decision. Nothing was saved.", "Masih ada baris yang perlu diputuskan. Tidak ada yang tersimpan."),
        "import_changed" => L("This import changed after you opened the page. Check the totals again.", "Impor ini berubah setelah Anda membuka halaman. Periksa totalnya lagi."),
        "import_closed" => L("This import is already saved or discarded, so it was not changed.", "Impor ini sudah tersimpan atau dibuang, jadi tidak diubah."),
        "import_held" => L($"{Names(error)} is working on this import. Take it over first.", $"{Names(error)} sedang mengerjakan impor ini. Ambil alih dulu."),
        "code_required" => L("Enter the code exactly as printed, up to 64 characters.", "Isi kode persis seperti yang tercetak, paling banyak 64 karakter."),
        "code_already_here" => L("This pack already has that code.", "Kemasan ini sudah punya kode itu."),
        "code_is_internal" => L($"This code is on a label made by your business for: {Names(error)}. It cannot mean two things.", $"Kode ini ada di label buatan usaha Anda untuk: {Names(error)}. Kode itu tidak boleh berarti dua hal."),
        "code_shared" => L($"This code already belongs to: {Names(error)}. If the supplier really prints it on both, tick the box below and staff will be asked to choose at every scan.", $"Kode ini sudah dipakai untuk: {Names(error)}. Jika pemasok memang mencetaknya di keduanya, centang kotak di bawah dan petugas akan diminta memilih setiap kali memindai."),
        "try_again" => L("The business was not created. Submit the form again.", "Usaha belum dibuat. Kirim formulir ini lagi."),
        "sign_in_failed" => L("The email or password is wrong, or the email is not confirmed yet. After five misses an account rests for 5 minutes.", "Email atau kata sandi salah, atau email belum dikonfirmasi. Setelah lima kali salah, akun beristirahat 5 menit."),
        "locked_out" => L("Too many attempts. Wait 5 minutes, then try again.", "Terlalu banyak percobaan. Tunggu 5 menit, lalu coba lagi."),
        "code_wrong" => L("That code is not correct. Enter the newest code from your authenticator app.", "Kode itu salah. Masukkan kode terbaru dari aplikasi autentikator."),
        "recovery_code_wrong" => L("That recovery code is not correct or was already used.", "Kode pemulihan itu salah atau sudah dipakai."),
        "password_wrong" => L("The password is wrong.", "Kata sandi salah."),
        "password_common" => L("This password is easy to guess. Do not use only digits, a common word, your name or your email. Several words work well.", "Kata sandi ini mudah ditebak. Jangan hanya angka, kata umum, nama, atau email Anda. Beberapa kata sekaligus lebih baik."),
        "name_link" => L("Leave web addresses out of the name.", "Jangan memakai alamat web di dalam nama."),
        "invite_many" => L("This business already sent 50 invitations today. Try again tomorrow.", "Usaha ini sudah mengirim 50 undangan hari ini. Coba lagi besok."),
        "business_many" => L("One account can belong to up to 20 businesses.", "Satu akun bisa tergabung di paling banyak 20 usaha."),
        "password_short" => L("Use a password of at least 10 characters.", "Gunakan kata sandi paling sedikit 10 karakter."),
        "link_expired" => L("This link has expired or was already used. Ask for a new one.", "Tautan ini sudah kedaluwarsa atau terpakai. Minta tautan baru."),
        _ => L("Something went wrong. Nothing was changed. Try again.", "Terjadi kesalahan. Tidak ada yang berubah. Coba lagi."),
    };

    /// <summary>An extra field is named in both languages, Indonesian first.</summary>
    private static string Extra(Error error) => error.Names![Current == "id" ? 0 : 1];

    private static string Names(Error error) => string.Join(", ", error.Names ?? []);
}
