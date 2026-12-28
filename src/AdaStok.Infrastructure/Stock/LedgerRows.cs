using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Infrastructure.Stock;

public enum LocationKind { Sellable, Quarantine, Transit }

/// <summary>
/// A place inside a site. A site starts with its main shelf, which stays out of sight while it is the only one, and
/// one quarantine place for goods that are set aside until somebody decides about them.
/// </summary>
public sealed class Location : TenantRow
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public required string Code { get; set; }
    /// <summary>Empty for the places every site has. The pages name those in the reader's language.</summary>
    public string? Name { get; set; }
    public LocationKind Kind { get; set; }
    public bool IsMain { get; set; }
    public bool Active { get; set; } = true;
}

public enum DocumentKind { Opening, Receipt, Issue, Adjustment, Reversal, Hold, Unhold, Rehold, Move, Transfer, Arrival, Return, Restock, SupplierReturn, WriteOff }
public enum DocumentState { Draft, Posted, Void }

/// <summary>Refused goods never entered the shop. They are written down, but stock does not change.</summary>
public enum Condition { Good, Damaged, Refused }

public sealed class Document : TenantRow
{
    public Guid Id { get; set; }
    public DocumentKind Kind { get; set; }
    public required string Number { get; set; }
    public DocumentState State { get; set; }
    public Guid SiteId { get; set; }
    public Guid CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>The day it happened. Reports follow the order of posting, so a late slip never changes a finished period.</summary>
    public DateOnly OccurredOn { get; set; }
    public string? Reason { get; set; }
    public Guid? ImportJobId { get; set; }
    /// <summary>The count behind a correction. A correction without one was made by the owner alone.</summary>
    public Guid? CountId { get; set; }
    public Guid? SupplierId { get; set; }
    /// <summary>The number printed on the supplier's slip. Empty when the delivery came without one, never a made-up word.</summary>
    public string? SlipNo { get; set; }
    public string? Note { get; set; }
    /// <summary>Why this delivery is a second one, when an earlier delivery looks the same.</summary>
    public string? SeparateReason { get; set; }
    /// <summary>The cancelled document this one was entered again for.</summary>
    public Guid? ReplacesId { get; set; }
    /// <summary>The only person who may change this draft. Someone else must take it over first, which is recorded.</summary>
    public Guid AssignedToId { get; set; }
    public bool ScanAddsOne { get; set; }
    public Guid? LastScanKey { get; set; }
    /// <summary>The customer or their reference, in the shop's own words.</summary>
    public string? Party { get; set; }
    /// <summary>The last day a reservation is kept, or the day a transfer should arrive.</summary>
    public DateOnly? DueOn { get; set; }
    /// <summary>The document this one continues, for example the reservation that goods are handed over from.</summary>
    public Guid? ParentId { get; set; }
    /// <summary>The place this document works at, or takes goods from.</summary>
    public Guid? PlaceId { get; set; }
    /// <summary>Where goods go when the document moves them.</summary>
    public Guid? ToPlaceId { get; set; }
    /// <summary>The site a transfer is sent to. Until it arrives, the goods belong to the site that sent them.</summary>
    public Guid? ToSiteId { get; set; }
    /// <summary>The purchase order this delivery belongs to. Empty when the shop bought without one.</summary>
    public Guid? OrderId { get; set; }
    /// <summary>The exchange these goods are handed over or reserved for.</summary>
    public Guid? ExchangeId { get; set; }
    public int Version { get; set; } = 1;
    public Membership CreatedBy { get; set; } = null!;
    public Membership AssignedTo { get; set; } = null!;
    public Site Site { get; set; } = null!;
    public Site? ToSite { get; set; }
    public Supplier? Supplier { get; set; }
}

/// <summary>
/// A customer brought something back and wants another item for it. The two halves are ordinary documents. This keeps
/// them together, so a missing replacement is not forgotten.
/// </summary>
public sealed class Exchange : TenantRow
{
    public Guid Id { get; set; }
    public required string Number { get; set; }
    public Guid ReturnId { get; set; }
    public Guid SkuId { get; set; }
    public decimal Quantity { get; set; }
    public Guid CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Set when the customer no longer waits. A finished exchange needs no mark, because the handed-over goods show it.</summary>
    public DateTimeOffset? ClosedAt { get; set; }
    public string? Reason { get; set; }
    public Document Return { get; set; } = null!;
    public Sku Sku { get; set; } = null!;
    public Membership CreatedBy { get; set; } = null!;
}

public sealed class Supplier : TenantRow
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string NameKey { get; set; }
    public string? Contact { get; set; }
    /// <summary>How long a delivery usually takes after ordering.</summary>
    public int? LeadDays { get; set; }
}

/// <summary>Reserves a supplier's slip number for one delivery. Cancelling the delivery releases it for the corrected entry.</summary>
public sealed class SlipClaim : TenantRow
{
    public Guid Id { get; set; }
    public Guid SupplierId { get; set; }
    public required string SlipKey { get; set; }
    public Guid DocumentId { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
}

/// <summary>The factor is copied from the pack, so the line keeps its meaning after the pack is retired.</summary>
public sealed class DocumentLine : TenantRow
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public int LineNo { get; set; }
    public Guid SkuId { get; set; }
    public Guid PackId { get; set; }
    public Guid LocationId { get; set; }
    public decimal? Entered { get; set; }
    public decimal Factor { get; set; }
    public decimal? Quantity { get; set; }
    public bool Removed { get; set; }
    /// <summary>The second place of a move. The goods leave LocationId and arrive here in one step.</summary>
    public Guid? ToLocationId { get; set; }
    public Condition Condition { get; set; }
    /// <summary>The line these goods came from. It limits how much can be decided about them, and only once.</summary>
    public Guid? SourceLineId { get; set; }
    /// <summary>The order line these goods count towards. Later decisions about them keep it, so the order always knows.</summary>
    public Guid? OrderLineId { get; set; }
    /// <summary>The delivery that goods from the shelf or a customer came from, named when they go back to the supplier.</summary>
    public Guid? OriginLineId { get; set; }
    /// <summary>The reservation this line takes goods from, or gives back.</summary>
    public Guid? HoldId { get; set; }
    public Document Document { get; set; } = null!;
    public Pack Pack { get; set; } = null!;
    public Sku Sku { get; set; } = null!;
}

/// <summary>One atomic change to stock.</summary>
public sealed class Posting : TenantRow
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public Guid CommandKey { get; set; }
    public Guid ActorId { get; set; }
    public DateTimeOffset PostedAt { get; set; }
    /// <summary>The posting this one undoes. A posting can be undone once.</summary>
    public Guid? ReversesId { get; set; }
    public Document Document { get; set; } = null!;
    public Membership Actor { get; set; } = null!;
}

/// <summary>
/// Goods kept for one customer at one place, with the ID of the line that reserved them. Remaining is written only by
/// the trigger on movements, so a reservation and its history cannot disagree without the ledger check noticing.
/// </summary>
public sealed class Hold : TenantRow
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public Guid SkuId { get; set; }
    public Guid LocationId { get; set; }
    public decimal Quantity { get; set; }
    public decimal Remaining { get; set; }
    /// <summary>From this moment the goods are free again. It takes effect when the release is saved.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
    public Document Document { get; set; } = null!;
    public Sku Sku { get; set; } = null!;
    public Location Location { get; set; } = null!;
}

/// <summary>Inserting a movement is the only way stock changes. A trigger fills in the balance it leaves behind.</summary>
public sealed class Movement : TenantRow
{
    public long Id { get; set; }
    public Guid PostingId { get; set; }
    public Guid LineId { get; set; }
    public Guid SkuId { get; set; }
    public Guid LocationId { get; set; }
    public decimal Delta { get; set; }
    public decimal BalanceAfter { get; set; }
    public long BalanceVersion { get; set; }
    public decimal ReservedDelta { get; set; }
    public decimal ReservedAfter { get; set; }
    public Guid? HoldId { get; set; }
    public Posting Posting { get; set; } = null!;
    public Location Location { get; set; } = null!;
}

public sealed class Balance : TenantRow
{
    public Guid SkuId { get; set; }
    public Guid LocationId { get; set; }
    public decimal OnHand { get; set; }
    public decimal Reserved { get; set; }
    public long Version { get; set; }
    public Location Location { get; set; } = null!;
}

/// <summary>Remembers one confirmed action by the key its form carried, so a repeated submit returns the first result.</summary>
public sealed class CommandReceipt : TenantRow
{
    public Guid Key { get; set; }
    public Guid ActorId { get; set; }
    public required string Fingerprint { get; set; }
    public Guid ResultId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A balance, a reservation or a pair of movements that its history does not explain. A healthy ledger has none.</summary>
public sealed class LedgerMismatch
{
    public required string Kind { get; set; }
    public Guid SkuId { get; set; }
    /// <summary>The reservation or document that does not add up. Empty when the balance itself is wrong.</summary>
    public Guid? DocumentId { get; set; }
}
