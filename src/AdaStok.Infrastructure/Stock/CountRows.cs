using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Infrastructure.Stock;

/// <summary>Agreed means the shelf matched the records, so nothing was posted.</summary>
public enum CountState { Counting, Review, Posted, Agreed, Discarded }

public sealed class StockCount : TenantRow
{
    public Guid Id { get; set; }
    public required string Number { get; set; }
    public Guid SiteId { get; set; }
    /// <summary>The place that is counted.</summary>
    public Guid LocationId { get; set; }
    public CountState State { get; set; }
    public Guid CreatedById { get; set; }
    public Guid CounterId { get; set; }
    /// <summary>The counter cannot look these items up anywhere until the count is handed in.</summary>
    public bool Strict { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public Guid? ReviewerId { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? Reason { get; set; }
    public int Version { get; set; } = 1;
    public Site Site { get; set; } = null!;
    public Membership Counter { get; set; } = null!;
    public Membership? Reviewer { get; set; }
}

/// <summary>
/// Expected and SnapshotVersion are the balance when counting of this item began. If the version has moved on, the
/// count says nothing about the current stock and has to be repeated.
/// </summary>
public sealed class CountLine : TenantRow
{
    public Guid Id { get; set; }
    public Guid CountId { get; set; }
    public Guid SkuId { get; set; }
    public Guid LocationId { get; set; }
    public int Attempt { get; set; } = 1;
    public decimal Expected { get; set; }
    public long SnapshotVersion { get; set; }
    /// <summary>Null means nobody counted. Zero means somebody looked and found none.</summary>
    public decimal? Counted { get; set; }
    /// <summary>What was typed for each pack, so an unfinished count can be continued.</summary>
    public Dictionary<string, string> Entries { get; set; } = [];
    public Guid? CountedById { get; set; }
    public DateTimeOffset? CountedAt { get; set; }
    public bool AddedByCounter { get; set; }
    public Sku Sku { get; set; } = null!;
    public Membership? CountedBy { get; set; }
}

public enum AttemptOutcome { StockMoved, SentBack, Accepted }

/// <summary>A finished observation. It stays even when the item had to be counted again.</summary>
public sealed class CountAttempt : TenantRow
{
    public Guid LineId { get; set; }
    public int Attempt { get; set; }
    public decimal Expected { get; set; }
    public decimal Counted { get; set; }
    public Guid CountedById { get; set; }
    public DateTimeOffset CountedAt { get; set; }
    public AttemptOutcome Outcome { get; set; }
    public Membership CountedBy { get; set; } = null!;
}

/// <summary>
/// A count found fewer goods than customers were promised. Until someone settles that, nothing more is promised or
/// taken from this place. The numbers seen at the start stay, whatever happens afterwards.
/// </summary>
public sealed class Freeze : TenantRow
{
    public Guid Id { get; set; }
    public Guid SkuId { get; set; }
    public Guid LocationId { get; set; }
    public Guid CountId { get; set; }
    public decimal Observed { get; set; }
    public decimal Promised { get; set; }
    public Guid StartedById { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public Guid? EndedById { get; set; }
    /// <summary>How the count behind it ended.</summary>
    public CountState? Resolution { get; set; }
    public StockCount Count { get; set; } = null!;
    public Location Location { get; set; } = null!;
}
