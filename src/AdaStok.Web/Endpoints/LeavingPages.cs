using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;
using static AdaStok.Web.Lang;

namespace AdaStok.Web.Endpoints;

/// <summary>Pausing a business and taking its data along.</summary>
internal static class LeavingPages
{
    public static void MapLeaving(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}/leaving").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}/leaving").RequireAuthorization();

        pages.MapGet("", async (Guid tenant, string? done, HttpContext http, Departure departure, CancellationToken cancel) =>
        {
            var visit = await departure.GetAsync(http.User.Caller(), tenant, cancel);
            return Reply.Show(http, visit, view => Reply.Page<LeavingPage>(new { visit.Shell, View = view, Done = done }));
        });
        changes.MapPost("/{change:regex(^(pause|resume)$)}", async (Guid tenant, string change, HttpContext http, Departure departure, CancellationToken cancel) =>
            Reply.Show(http, await departure.PauseAsync(http.User.Caller(), tenant, change == "pause", cancel), _ => Results.LocalRedirect($"/b/{tenant}/leaving?done=business_{change}")));
        changes.MapPost("/download", async (Guid tenant, HttpContext http, Departure departure, TimeProvider clock, CancellationToken cancel) =>
        {
            var now = clock.GetUtcNow();
            var visit = await departure.TakeAlongAsync(http.User.Caller(), tenant, new(ReadMe(now), L("file", "berkas"), L("rows", "jumlah baris"), L("meaning", "arti"), Meaning), cancel);
            http.Response.Headers.CacheControl = "no-store";
            return Reply.Show(http, visit, file => Results.File(file, "application/zip", $"adastok-{now:yyyy-MM-dd}.zip"));
        }).RequireRateLimiting(ReportPages.HeavyLimit);
    }

    private static string ReadMe(DateTimeOffset now) => ReadMe(now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));

    private static string ReadMe(string now) => L($"""
        Everything this business has in AdaStok, as of {now} UTC.

        contents.csv   Every file, how many rows it has and what it is.
        columns.csv    Every column, its type and the column in another file it points to.
        check.csv      All stock next to the sum of its changes. "agrees" must say t in every row.

        How to read the files
        - UTF-8, comma between columns, line break after each row. An empty value was never filled in. "" is an empty text.
        - Decimal point, no thousands separator. Quantities are in the counting unit of the item (base_unit in skus.csv).
        - Times have their offset from UTC. Days are days at the business, in the time zone of settings_versions.csv.
        - Stock changes only through movements.csv. balance_version puts the movements of one item at one place in order.
        - Open codes as text. A spreadsheet that reads 001200 as a number loses the zeros, and one that finds a text starting
          with = may take it for a formula.
        """, $"""
        Semua data usaha ini di AdaStok, per {now} UTC.

        contents.csv   Semua berkas, jumlah barisnya, dan isinya.
        columns.csv    Semua kolom, jenisnya, dan kolom di berkas lain yang dirujuknya.
        check.csv      Semua stok di samping jumlah perubahannya. "agrees" harus berisi t di setiap baris.

        Cara membaca berkas
        - UTF-8, koma di antara kolom, baris baru setelah setiap baris. Nilai kosong berarti belum pernah diisi. "" adalah teks kosong.
        - Titik untuk desimal, tanpa pemisah ribuan. Jumlah memakai satuan hitung barang (base_unit di skus.csv).
        - Waktu mencantumkan selisihnya dari UTC. Hari adalah hari di usaha, menurut zona waktu di settings_versions.csv.
        - Stok hanya berubah lewat movements.csv. balance_version mengurutkan perubahan satu barang di satu tempat.
        - Buka kode sebagai teks. Spreadsheet yang membaca 001200 sebagai angka menghilangkan nolnya, dan teks yang diawali
          = bisa dianggap rumus.
        """);

    private static string Meaning(string table) => table switch
    {
        "businesses" => L("The business", "Usahanya"),
        "settings_versions" => L("Settings, one row for every published revision", "Pengaturan, satu baris untuk setiap revisi yang diterbitkan"),
        "branches" => L("Sites", "Lokasi"),
        "locations" => L("Storage places inside the sites. Goods on the way between sites have a place of their own", "Tempat simpan di dalam lokasi. Barang dalam perjalanan antarlokasi punya tempat sendiri"),
        "memberships" => L("People. AdaStok itself is the automatic one", "Orang. Yang otomatis adalah AdaStok sendiri"),
        "roles" => L("Roles", "Peran"),
        "role_permissions" => L("What each role may do", "Yang boleh dilakukan setiap peran"),
        "assignments" => L("Who has which role, where and since when", "Siapa punya peran apa, di mana, dan sejak kapan"),
        "invitations" => L("Invitations", "Undangan"),
        "field_definitions" => L("Extra fields the business defined for its items", "Data tambahan yang dibuat usaha ini untuk barangnya"),
        "products" => L("Products. One product can have several items, one for each size or color", "Produk. Satu produk bisa punya beberapa barang, satu untuk setiap ukuran atau warna"),
        "skus" => L("Items with their code, unit and extra fields", "Barang dengan kode, satuan, dan data tambahannya"),
        "packs" => L("Packs. factor is how many counting units are inside", "Kemasan. factor adalah isi dalam satuan hitung"),
        "item_codes" => L("Barcodes and the pack each one belongs to", "Barcode dan kemasannya"),
        "suppliers" => L("Suppliers", "Pemasok"),
        "import_jobs" => L("Opening counts that were uploaded", "Hitungan stok awal yang diunggah"),
        "import_rows" => L("Rows of those files and what was decided about them", "Baris berkas itu dan keputusannya"),
        "opening_positions" => L("Opening quantity of each item at each site", "Stok awal setiap barang di setiap lokasi"),
        "purchase_orders" => L("Purchase orders", "Pesanan pembelian"),
        "purchase_lines" => L("Items on the purchase orders", "Barang pada pesanan pembelian"),
        "documents" => L("Deliveries, sales, reservations, transfers, returns and corrections", "Penerimaan, penjualan, pesanan pelanggan, pemindahan, retur, dan koreksi"),
        "document_lines" => L("Items on those documents, as they were entered", "Barang pada dokumen itu, seperti saat diisi"),
        "postings" => L("When a document changed stock, and who saved it", "Kapan dokumen mengubah stok, dan siapa yang menyimpannya"),
        "movements" => L("Every change to stock and reservations", "Setiap perubahan stok dan pesanan"),
        "balances" => L("Stock now, for each item and place", "Stok sekarang, untuk setiap barang dan tempat"),
        "holds" => L("Goods reserved for customers", "Barang yang dipesan pelanggan"),
        "exchanges" => L("Returned goods that a customer wants replaced", "Barang retur yang ingin ditukar pelanggan"),
        "supplier_slip_claims" => L("Slip numbers that were received", "Nomor surat jalan yang sudah diterima"),
        "stock_counts" => L("Stock counts", "Hitungan stok"),
        "count_lines" => L("Items on the counts", "Barang pada hitungan"),
        "count_attempts" => L("Earlier attempts to count an item", "Percobaan hitung sebelumnya"),
        "position_freezes" => L("Sales that a count stopped", "Penjualan yang dihentikan hitungan"),
        "reorder_rules" => L("Low-stock limits", "Batas stok menipis"),
        "stock_alerts" => L("Low-stock alerts and the answers to them", "Peringatan stok menipis dan jawabannya"),
        "audit_events" => L("History: who changed what and when", "Riwayat: siapa mengubah apa dan kapan"),
        "check" => L("All stock next to the sum of its changes", "Semua stok di samping jumlah perubahannya"),
        _ => throw new InvalidOperationException($"Say what {table} is before it is given to a client."),
    };
}
