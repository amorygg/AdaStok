namespace AdaStok.Core.Imports;

/// <summary>What a column in the client's file can hold.</summary>
public static class Columns
{
    public const string Line = "line";
    public const string Code = "code";
    public const string Name = "name";
    public const string Site = "site";
    public const string Quantity = "quantity";
    public const string Unit = "unit";
    public const string PerPack = "per_pack";

    public static readonly IReadOnlyList<string> All = [Code, Name, Quantity, Unit, PerPack, Site, Line];

    private static readonly Dictionary<string, string[]> KnownHeaders = new()
    {
        [Line] = ["sourceline", "line", "lineid", "no", "nomor", "baris", "id"],
        [Code] = ["kode", "kodebarang", "sku", "code", "itemcode", "productcode", "barcode"],
        [Name] = ["namabarang", "nama", "barang", "name", "description", "deskripsi", "product", "productname", "item"],
        [Quantity] = ["qty", "jumlah", "quantity", "stok", "stock", "cases", "count", "saldo", "banyak"],
        [Unit] = ["satuan", "unit", "uom", "kemasan"],
        [PerPack] = ["unitspercase", "isi", "isiperdus", "unitsperpack", "perbox", "packsize", "isiperkemasan"],
        [Site] = ["gudang", "lokasi", "warehouse", "site", "location", "cabang", "toko", "branch"],
    };

    /// <summary>Suggests a mapping from the headers. The person confirms it before any row is read.</summary>
    public static Dictionary<string, int> Suggest(IReadOnlyList<string> headers)
    {
        var plain = headers.Select(Plain).ToList();
        var found = new Dictionary<string, int>();
        foreach (var (column, names) in KnownHeaders)
            foreach (var name in names)
                if (plain.IndexOf(name) is >= 0 and var index && !found.ContainsValue(index)) { found[column] = index; break; }
        return found;
    }

    /// <summary>Recognizes a file with the same headers as an earlier one.</summary>
    public static string Signature(IReadOnlyList<string> headers) => string.Join('|', headers.Select(Plain));

    private static string Plain(string header) => new([.. header.ToLowerInvariant().Where(char.IsLetterOrDigit)]);
}

/// <param name="Locale">How numbers are written in the file. Confirmed by the person, never taken from their language.</param>
/// <param name="SiteForAll">Set when the file has no site column.</param>
/// <param name="AllInBase">Set when the file has no unit column and the person confirms every quantity is in counting units.</param>
public sealed record ImportMapping(IReadOnlyDictionary<string, int> Columns, string Locale, Guid? SiteForAll, bool AllInBase)
{
    public Error? Check(int width)
    {
        if (Columns.Values.Any(i => i < 0 || i >= width) || Columns.Values.Distinct().Count() != Columns.Count) return Error.Invalid("column_twice");
        if (!Columns.ContainsKey(Imports.Columns.Code)) return Error.Invalid("column_code");
        if (!Columns.ContainsKey(Imports.Columns.Quantity)) return Error.Invalid("column_quantity");
        if (Columns.ContainsKey(Imports.Columns.Site) == SiteForAll is not null) return Error.Invalid("column_site");
        if ((Columns.ContainsKey(Imports.Columns.Unit) || Columns.ContainsKey(Imports.Columns.PerPack)) == AllInBase) return Error.Invalid("column_unit");
        return Settings.BusinessSettings.Locales.Contains(Locale) ? null : Error.Invalid("unknown_locale");
    }
}
