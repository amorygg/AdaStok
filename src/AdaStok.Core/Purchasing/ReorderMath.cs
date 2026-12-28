namespace AdaStok.Core.Purchasing;

/// <summary>Whole packs to buy. Extra is what full packs bring beyond the target.</summary>
public sealed record Suggestion(decimal Packs, decimal Units, decimal Result, decimal Extra);

public static class ReorderMath
{
    /// <summary>
    /// Nothing while the projected stock still reaches the minimum. Otherwise enough whole packs to reach the target:
    /// 22 projected, a minimum of 25 and a target of 60 in boxes of 12 make four boxes, which end at 70.
    /// </summary>
    public static Suggestion? Suggest(decimal projected, decimal minimum, decimal target, decimal packSize)
    {
        if (projected >= minimum || target <= projected || packSize <= 0) return null;
        var packs = decimal.Ceiling((target - projected) / packSize);
        var units = packs * packSize;
        return new(packs, units, projected + units, projected + units - target);
    }
}
