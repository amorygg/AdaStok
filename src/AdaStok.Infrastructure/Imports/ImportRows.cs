using AdaStok.Core.Imports;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Infrastructure.Imports;

public enum ImportState { Mapping, Review, Saved, Posted, Discarded }

public sealed class ImportJob : TenantRow
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public required string FileName { get; set; }
    public string? SheetName { get; set; }
    public string[] IgnoredSheets { get; set; } = [];
    public required string Fingerprint { get; set; }
    public required string[] Headers { get; set; }
    public ImportState State { get; set; }
    public ImportMapping? Mapping { get; set; }
    /// <summary>What each unrecognized place name in the file means, as decided by a person.</summary>
    public Dictionary<string, string> SiteNames { get; set; } = [];
    /// <summary>The day the stock was physically counted.</summary>
    public DateOnly CountedOn { get; set; }
    /// <summary>The only person who may change this draft. Someone else must take it over first, which is recorded.</summary>
    public Guid AssignedToId { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SavedAt { get; set; }
    public Membership AssignedTo { get; set; } = null!;
}

/// <summary>Cells and Kinds are what the file said and never change. The other columns are decisions.</summary>
public sealed class ImportRow : TenantRow
{
    public Guid JobId { get; set; }
    public int RowNo { get; set; }
    public required string[] Cells { get; set; }
    public required string Kinds { get; set; }
    public bool Excluded { get; set; }
    public bool Confirmed { get; set; }
    public Guid? SkuId { get; set; }
    public Guid? PackId { get; set; }
    public Guid? SiteId { get; set; }
    public decimal? Quantity { get; set; }
    public string? Note { get; set; }
    public Guid? DecidedById { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public Membership? DecidedBy { get; set; }
}

public sealed class OpeningPosition : TenantRow
{
    public Guid Id { get; set; }
    public Guid JobId { get; set; }
    public Guid SkuId { get; set; }
    public Guid SiteId { get; set; }
    public decimal Quantity { get; set; }
    public DateTimeOffset SavedAt { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
    public ImportJob Job { get; set; } = null!;
}
