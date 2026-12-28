using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Infrastructure.Purchasing;

/// <summary>
/// Only a sent order can be received. Whether it is complete is worked out from the deliveries, so cancelling one of
/// them opens the order again by itself.
/// </summary>
public enum OrderState { Draft, Waiting, Approved, Sent, Cancelled }

/// <summary>A purchase order. It never changes stock.</summary>
public sealed class PurchaseOrder : TenantRow
{
    public Guid Id { get; set; }
    public required string Number { get; set; }
    public Guid SupplierId { get; set; }
    public Guid SiteId { get; set; }
    public OrderState State { get; set; }
    public DateOnly ExpectedOn { get; set; }
    public string? Note { get; set; }
    public Guid CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Everyone who wrote part of what is being approved. None of them may approve it.</summary>
    public Guid[] Editors { get; set; } = [];
    public Guid? ApprovedById { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    /// <summary>Why it was sent back, or cancelled.</summary>
    public string? Reason { get; set; }
    public int Version { get; set; } = 1;
    public Supplier Supplier { get; set; } = null!;
    public Site Site { get; set; } = null!;
    public Membership CreatedBy { get; set; } = null!;
    public Membership? ApprovedBy { get; set; }
}

/// <summary>One item on an order. The price is per pack and is shown only to people who may see costs.</summary>
public sealed class PurchaseLine : TenantRow
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public int LineNo { get; set; }
    public Guid SkuId { get; set; }
    public Guid PackId { get; set; }
    public decimal Factor { get; set; }
    public decimal? Entered { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? Price { get; set; }
    /// <summary>What the buyer no longer expects. These units are neither delivered nor due.</summary>
    public decimal ClosedShort { get; set; }
    public bool Removed { get; set; }
    public Sku Sku { get; set; } = null!;
    public Pack Pack { get; set; } = null!;
    public PurchaseOrder Order { get; set; } = null!;
}

/// <summary>When to buy an item again for one site, and in which pack. It covers all shelves of the site together.</summary>
public sealed class ReorderRule : TenantRow
{
    public Guid Id { get; set; }
    public Guid SkuId { get; set; }
    public Guid SiteId { get; set; }
    public decimal Minimum { get; set; }
    public decimal Target { get; set; }
    public Guid PackId { get; set; }
    public Guid? SupplierId { get; set; }
    public bool Active { get; set; } = true;
    public Sku Sku { get; set; } = null!;
    public Pack Pack { get; set; } = null!;
    public Supplier? Supplier { get; set; }
    public Site Site { get; set; } = null!;
}

public enum AlertDecision { Order, Transfer, Wait }

/// <summary>
/// One item running low at one site. There is only one open alert for that, however often anyone looks. It closes by
/// itself when enough stock is there or confirmed, and a new shortage later opens a new one.
/// </summary>
public sealed class StockAlert : TenantRow
{
    public Guid Id { get; set; }
    public Guid SkuId { get; set; }
    public Guid SiteId { get; set; }
    public decimal Projected { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClearedAt { get; set; }
    public AlertDecision? Decision { get; set; }
    /// <summary>The order or transfer that answers this alert.</summary>
    public Guid? OrderId { get; set; }
    public Guid? TransferId { get; set; }
    public string? Reason { get; set; }
    public Guid? DecidedById { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}
