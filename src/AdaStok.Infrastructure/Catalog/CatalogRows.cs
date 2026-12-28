using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Infrastructure.Catalog;

public sealed class Product : TenantRow
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public string? Category { get; set; }
    /// <summary>What the variants differ in. Empty when the product has a single SKU.</summary>
    public string[] Axes { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Sku : TenantRow
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public required string Code { get; set; }
    public required string CodeKey { get; set; }
    public required string BaseUnit { get; set; }
    public int Scale { get; set; }
    public Dictionary<string, string> Options { get; set; } = [];
    public string OptionKey { get; set; } = "";
    /// <summary>Values of the fields this business defined, by field key. Nothing is calculated from them.</summary>
    public Dictionary<string, string> Extras { get; set; } = [];
    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public Product Product { get; set; } = null!;
}

/// <summary>
/// One size of one pack. The factor never changes. A new box size is a new row, and the old one is retired,
/// so earlier receipts and returns keep the quantity they were recorded with.
/// </summary>
public sealed class Pack : TenantRow
{
    public Guid Id { get; set; }
    public Guid SkuId { get; set; }
    public required string Label { get; set; }
    public required string LabelKey { get; set; }
    public bool IsBase { get; set; }
    public decimal Factor { get; set; }
    public int EntryScale { get; set; }
    public Guid? ReplacesId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RetiredAt { get; set; }
    public Sku Sku { get; set; } = null!;
}

public enum CodeOrigin { Internal, Printed }

/// <summary>A code found on a pack. Two packs may carry the same printed code, and then a person must choose.</summary>
public sealed class ItemCode : TenantRow
{
    public Guid Id { get; set; }
    public Guid SkuId { get; set; }
    public Guid PackId { get; set; }
    public required string Code { get; set; }
    public CodeOrigin Origin { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public Pack Pack { get; set; } = null!;
}

/// <summary>A field a business added for its items. Key and type stay as they were created, because stored values depend on them.</summary>
public sealed class FieldDefinition : TenantRow
{
    public Guid Id { get; set; }
    public required string Key { get; set; }
    public string? NameId { get; set; }
    public string? NameEn { get; set; }
    public FieldType Type { get; set; }
    public bool Required { get; set; }
    public string[] Choices { get; set; } = [];
    public bool Active { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
