using AdaStok.Core.Catalog;

namespace AdaStok.Core.Imports;

public sealed record PackRef(Guid Id, string Label, bool IsBase, decimal Factor, int EntryScale, bool Retired);
public sealed record ItemRef(Guid Id, string Code, string Name, string BaseUnit, int Scale, bool Active, IReadOnlyList<PackRef> Packs);
public sealed record SiteRef(Guid Id, string Code, string Name);

/// <summary>
/// A row as it stands in the file, plus what a person decided about it. Kinds has one letter per cell:
/// t for text, n for a number stored by the spreadsheet, f for a formula.
/// </summary>
public sealed record StagedRow(int RowNo, IReadOnlyList<string> Cells, string Kinds, bool Excluded = false, bool Confirmed = false,
    Guid? SkuId = null, Guid? PackId = null, Guid? SiteId = null, decimal? Quantity = null, string? Note = null, string? DecidedBy = null);

/// <summary>Problem is null when the row can be counted. Base is the quantity in the item's counting unit.</summary>
public sealed record ReviewedRow(StagedRow Row, string Line, string Code, string Name, string SiteText, string QuantityText, string UnitText,
    ItemRef? Item, SiteRef? Site, PackRef? Pack, decimal? Entered, decimal? Base, string? Problem);

/// <summary>One item at one site. Saved is the opening count another file already fixed for it.</summary>
public sealed record PositionTotal(ItemRef Item, SiteRef Site, decimal Total, IReadOnlyList<int> RowNos, decimal? Saved);

public sealed record Review(IReadOnlyList<ReviewedRow> Rows, IReadOnlyList<PositionTotal> Positions)
{
    public int Excluded => Rows.Count(r => r.Row.Excluded);
    public IEnumerable<ReviewedRow> Blocked => Rows.Where(r => r.Problem is not null);
    public int Ready => Rows.Count(r => r.Problem is null && !r.Row.Excluded);
    public bool CanSave => !Blocked.Any() && Positions.Count > 0 && Positions.All(p => p.Saved is null);
}

/// <summary>
/// Turns staged rows into opening totals, or into a reason why not. It reads the current catalog every time,
/// changes nothing, and never picks a unit, item or site the file does not name.
/// </summary>
public static class ImportReview
{
    private static readonly Dictionary<string, string[]> UnitNames = new()
    {
        ["piece"] = ["PIECE", "PIECES", "PCS", "PC", "BUAH", "BH", "BIJI"],
        ["g"] = ["G", "GR", "GRAM"], ["kg"] = ["KG", "KILO", "KILOGRAM"], ["ml"] = ["ML", "MILILITER"],
        ["l"] = ["L", "LTR", "LITER"], ["cm"] = ["CM", "SENTIMETER"], ["m"] = ["M", "MTR", "METER"],
    };

    public static Review Evaluate(IReadOnlyList<StagedRow> rows, ImportMapping mapping, IEnumerable<ItemRef> items, IReadOnlyList<SiteRef> sites,
        IReadOnlyDictionary<string, Guid> siteNames, IReadOnlyDictionary<(Guid Sku, Guid Site), decimal> saved)
    {
        var all = items.ToList();
        var byCode = all.ToDictionary(i => Key(i.Code));
        var byId = all.ToDictionary(i => i.Id);
        var read = rows.Select(r => Read(r, mapping, byCode, byId, sites, siteNames)).ToList();
        MarkRepeats(read, mapping.Columns.ContainsKey(Columns.Line));

        var positions = read.Where(r => r.Problem is null && !r.Row.Excluded).GroupBy(r => (r.Item!.Id, r.Site!.Id))
            .Select(g => new PositionTotal(g.First().Item!, g.First().Site!, g.Sum(r => r.Base!.Value), [.. g.Select(r => r.Row.RowNo)], saved.TryGetValue(g.Key, out var total) ? total : null))
            .OrderBy(p => p.Site.Code, StringComparer.Ordinal).ThenBy(p => p.Item.Code, StringComparer.Ordinal).ToList();
        return new(read, positions);
    }

    public static string Key(string? text) => Variants.Clean(text).ToUpperInvariant();

    private static ReviewedRow Read(StagedRow row, ImportMapping mapping, Dictionary<string, ItemRef> byCode, Dictionary<Guid, ItemRef> byId, IReadOnlyList<SiteRef> sites, IReadOnlyDictionary<string, Guid> siteNames)
    {
        string Cell(string column) => mapping.Columns.TryGetValue(column, out var i) && i < row.Cells.Count ? row.Cells[i].Trim() : "";
        char Kind(string column) => mapping.Columns.TryGetValue(column, out var i) && i < row.Kinds.Length ? row.Kinds[i] : 't';
        var (code, siteText, quantityText, unitText, perPack) = (Cell(Columns.Code), Cell(Columns.Site), Cell(Columns.Quantity), Cell(Columns.Unit), Cell(Columns.PerPack));
        var result = new ReviewedRow(row, Cell(Columns.Line), code, Cell(Columns.Name), siteText, quantityText,
            string.Join(" ", new[] { unitText, perPack.Length > 0 ? $"({perPack})" : "" }.Where(t => t.Length > 0)), null, null, null, null, null, null);
        if (row.Excluded) return result;

        // A formula's value depends on cells that were not checked, so it is never taken as evidence.
        if (new[] { Columns.Code, Columns.Site, Columns.Unit, Columns.PerPack }.Any(c => Kind(c) == 'f') || Kind(Columns.Quantity) == 'f' && row.Quantity is null) return result with { Problem = "formula" };

        var item = row.SkuId is { } id ? byId.GetValueOrDefault(id) : byCode.GetValueOrDefault(Key(code));
        if (item is null) return result with { Problem = code.Length == 0 ? "code_missing" : "item_unknown" };
        result = result with { Item = item };
        if (!item.Active) return result with { Problem = "item_archived" };

        var siteId = row.SiteId ?? mapping.SiteForAll ?? (siteNames.TryGetValue(Key(siteText), out var named) ? named : null);
        var site = siteId is not null ? sites.FirstOrDefault(s => s.Id == siteId)
            : sites.FirstOrDefault(s => s.Code == Key(siteText)) ?? (sites.Where(s => Key(s.Name) == Key(siteText)).ToList() is [var only] ? only : null);
        if (site is null) return result with { Problem = siteText.Length == 0 ? "site_missing" : "site_unknown" };
        result = result with { Site = site };

        // Empty means nobody counted. Zero means somebody counted and found none.
        var entered = row.Quantity ?? ReadNumber(quantityText, Kind(Columns.Quantity), mapping.Locale);
        if (entered is null) return result with { Problem = quantityText.Length == 0 ? "quantity_missing" : "quantity_unreadable" };
        result = result with { Entered = entered };

        var (pack, problem) = FindPack(row, item, mapping, unitText, perPack, Kind(Columns.PerPack));
        if (pack is null) return result with { Problem = problem };
        result = result with { Pack = pack };
        var converted = PackMath.ToBase(entered.Value, pack.Factor, pack.EntryScale, item.Scale);
        return converted.Ok ? result with { Base = converted.Value } : result with { Problem = converted.Error!.Code };
    }

    private static decimal? ReadNumber(string text, char kind, string locale) => kind == 'n'
        ? decimal.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var stored) ? stored : null
        : Numbers.Parse(text, locale);

    private static (PackRef?, string?) FindPack(StagedRow row, ItemRef item, ImportMapping mapping, string unitText, string perPack, char perPackKind)
    {
        if (row.PackId is { } chosen) return item.Packs.FirstOrDefault(p => p.Id == chosen) is { } pack ? (pack, null) : (null, "unit_unknown");
        var counting = item.Packs.Single(p => p.IsBase);
        if (mapping.AllInBase) return (counting, null);

        var candidates = item.Packs.AsEnumerable();
        if (mapping.Columns.ContainsKey(Columns.PerPack) && perPack.Length > 0)
        {
            if (ReadNumber(perPack, perPackKind, mapping.Locale) is not { } size) return (null, "pack_size_mismatch");
            candidates = candidates.Where(p => p.Factor == size);
            if (!candidates.Any()) return (null, "pack_size_mismatch");
        }
        else if (unitText.Length == 0) return (null, "unit_missing");

        if (unitText.Length > 0)
        {
            var key = Key(unitText);
            var named = candidates.Where(p => Key(p.Label) == key || p.IsBase && UnitNames[item.BaseUnit].Contains(key)).ToList();
            if (named.Count == 0) return (null, candidates.Count() == item.Packs.Count ? "unit_unknown" : "pack_size_mismatch");
            candidates = named;
        }
        // Two sizes of the same box may both still be on the shelf. Only a person can tell which was counted.
        return candidates.ToList() is [var only] ? (only, null) : (null, "unit_ambiguous");
    }

    private static void MarkRepeats(List<ReviewedRow> rows, bool hasLines)
    {
        var open = rows.Select((r, i) => (Row: r, Index: i)).Where(x => !x.Row.Row.Excluded).ToList();
        if (hasLines)
            foreach (var group in open.Where(x => x.Row.Line.Length > 0).GroupBy(x => Key(x.Row.Line)).Where(g => g.Count() > 1))
                foreach (var (row, index) in group) rows[index] = row with { Problem = "line_repeated" };
        // Without a line number, equal rows may be one line exported twice or two real counts.
        foreach (var group in open.Where(x => rows[x.Index].Problem is null && (!hasLines || x.Row.Line.Length == 0)).GroupBy(x => (x.Row.Item!.Id, x.Row.Site!.Id, x.Row.Pack!.Id, x.Row.Entered)).Where(g => g.Count() > 1))
            foreach (var (row, index) in group.Where(x => !x.Row.Row.Confirmed)) rows[index] = row with { Problem = "looks_repeated" };
    }
}
