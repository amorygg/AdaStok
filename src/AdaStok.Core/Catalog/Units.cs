namespace AdaStok.Core.Catalog;

/// <summary>The unit an item is counted in, and how many decimals it may have.</summary>
public sealed record BaseUnit(string Key, int MaxScale);

public static class Units
{
    /// <summary>Numbers are stored as numeric(20,6).</summary>
    public const int StoredScale = 6;
    public const decimal Limit = 100_000_000_000_000m;

    public static readonly IReadOnlyList<BaseUnit> All =
    [
        new("piece", 0), new("g", 3), new("kg", 6), new("ml", 3), new("l", 6), new("cm", 3), new("m", 6),
    ];

    public static BaseUnit? Find(string? key) => All.FirstOrDefault(u => u.Key == key);

    public static bool Fits(decimal value, int scale) => decimal.Round(value, scale) == value;
}

/// <summary>Exact conversion between a pack and the base unit. It refuses a value it would have to round.</summary>
public static class PackMath
{
    /// <summary>The smallest amount that can be entered in this pack must still be a whole step of the base unit.</summary>
    public static Error? CheckFactor(decimal factor, int entryScale, int baseScale)
    {
        if (factor <= 0 || factor >= Units.Limit || !Units.Fits(factor, Units.StoredScale)) return Error.Invalid("factor_range", "Factor");
        if (entryScale is < 0 or > Units.StoredScale) return Error.Invalid("factor_range", "Factor");
        var step = factor;
        for (var i = 0; i < entryScale; i++) step /= 10;
        return Units.Fits(step, baseScale) ? null : Error.Invalid("factor_fraction", "Factor");
    }

    public static Outcome<decimal> ToBase(decimal entered, decimal factor, int entryScale, int baseScale)
    {
        if (entered < 0) return Error.Invalid("quantity_negative", "Quantity");
        if (!Units.Fits(entered, entryScale)) return Error.Invalid("quantity_fraction", "Quantity");
        if (entered >= Units.Limit || factor >= Units.Limit || entered > Units.Limit / factor) return Error.Invalid("quantity_range", "Quantity");
        var result = entered * factor;
        return Units.Fits(result, baseScale) ? result : Error.Invalid("quantity_fraction", "Quantity");
    }
}
