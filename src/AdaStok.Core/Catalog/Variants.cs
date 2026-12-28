namespace AdaStok.Core.Catalog;

/// <summary>What distinguishes the variants of one product, for example size and color.</summary>
public static class Axes
{
    public const string Size = "size";
    public const string Color = "color";
    public const string Material = "material";
    public static readonly IReadOnlyList<string> All = [Size, Color, Material];
}

public static class Variants
{
    /// <summary>Identifies a combination whatever the spacing, case or order it was typed in. Empty for a product without variants.</summary>
    public static string Key(IReadOnlyDictionary<string, string> options) =>
        string.Join('|', options.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => $"{o.Key}={Clean(o.Value).ToUpperInvariant()}"));

    /// <summary>Joins the words with single spaces. Control characters and marks that turn the reading direction around are left out, because they can make one text look like another.</summary>
    public static string Clean(string? value) =>
        string.Join(' ', new string([.. (value ?? "").Where(c => !char.IsControl(c) && c is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') || char.IsWhiteSpace(c))]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Splits "S, M, L" and drops repeats that differ only in case or spacing.</summary>
    public static IReadOnlyList<string> Values(string? list) =>
        [.. (list ?? "").Split([',', ';', '\n']).Select(Clean).Where(v => v.Length > 0).DistinctBy(v => v.ToUpperInvariant())];

    /// <summary>Every combination of the given values, in the order they were typed.</summary>
    public static IReadOnlyList<IReadOnlyDictionary<string, string>> Combine(IReadOnlyList<(string Axis, IReadOnlyList<string> Values)> axes)
    {
        IEnumerable<Dictionary<string, string>> rows = [[]];
        foreach (var (axis, values) in axes)
            rows = rows.SelectMany(row => values.Select(value => new Dictionary<string, string>(row) { [axis] = value }));
        return [.. rows];
    }

    /// <summary>Builds KAOS-M-MERAH from a prefix and option values.</summary>
    public static string Code(string prefix, IEnumerable<string> values) =>
        string.Join('-', new[] { prefix.Trim().ToUpperInvariant() }.Concat(values.Select(v => new string([.. v.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)])).Where(v => v.Length > 0)));
}
