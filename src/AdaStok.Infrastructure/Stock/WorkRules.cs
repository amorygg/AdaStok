using AdaStok.Core.Access;
using AdaStok.Core.Settings;

namespace AdaStok.Infrastructure.Stock;

/// <summary>What a draft may take from the document it continues. HoldId and LineId say which part of it.</summary>
internal sealed record SourceLine(Guid SkuId, decimal Left, Guid LocationId, Guid? HoldId = null, Guid? LineId = null, Guid? OrderLineId = null);

/// <summary>What each kind of stock work needs and does. It is in one place, so a new kind cannot skip a rule.</summary>
internal static class WorkRules
{
    /// <summary>The kinds a person builds up line by line. The others are made by a single action.</summary>
    public static readonly IReadOnlyList<DocumentKind> Drafts = [DocumentKind.Receipt, DocumentKind.Issue, DocumentKind.Hold, DocumentKind.Move, DocumentKind.Transfer, DocumentKind.Arrival, DocumentKind.Return];

    /// <summary>A mistake in these is undone with an opposite document. A reservation is given back instead.</summary>
    public static readonly IReadOnlyList<DocumentKind> Reversible = [DocumentKind.Receipt, DocumentKind.Issue, DocumentKind.Move, DocumentKind.Transfer, DocumentKind.Arrival, DocumentKind.Return, DocumentKind.Restock, DocumentKind.SupplierReturn, DocumentKind.WriteOff];

    public static string Permission(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => Permissions.Receive,
        DocumentKind.Hold => Permissions.Reserve,
        DocumentKind.Return => Permissions.StartReturn,
        DocumentKind.Move or DocumentKind.Transfer or DocumentKind.Arrival => Permissions.Move,
        _ => Permissions.Issue,
    };

    /// <summary>Nothing for moves inside a site. Every shop can have something broken to set aside.</summary>
    public static string? Module(DocumentKind kind, bool onOrder = false) => kind switch
    {
        DocumentKind.Receipt => onOrder ? Modules.Purchasing : Modules.DirectReceipt,
        DocumentKind.Hold => Modules.Reservations,
        DocumentKind.Return => Modules.Returns,
        DocumentKind.Move => null,
        DocumentKind.Transfer or DocumentKind.Arrival => Modules.Transfers,
        _ => Modules.DirectIssue,
    };

    public static string AuditAction(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => "stock.received",
        DocumentKind.Hold => "stock.reserved",
        DocumentKind.Return => "stock.returned",
        DocumentKind.Move => "stock.moved",
        DocumentKind.Transfer => "transfer.sent",
        DocumentKind.Arrival => "transfer.arrived",
        _ => "stock.issued",
    };

    /// <summary>What one line does to stock when its document is saved.</summary>
    public static IEnumerable<StockChange> Changes(DocumentKind kind, DocumentLine line)
    {
        var amount = line.Quantity ?? 0;
        if (line.Condition == Condition.Refused) return [];
        return kind switch
        {
            DocumentKind.Receipt or DocumentKind.Return => [new(line, amount)],
            DocumentKind.Hold => [new(line, 0, amount, line.Id)],
            DocumentKind.Move or DocumentKind.Transfer or DocumentKind.Arrival or DocumentKind.Restock => [new(line, -amount), new(line, amount, At: line.ToLocationId)],
            DocumentKind.Rehold => [new(line, 0, -amount, line.HoldId), new(line, 0, amount, line.Id, line.ToLocationId)],
            _ => [new(line, -amount, line.HoldId is null ? 0 : -amount, line.HoldId)],
        };
    }

    /// <summary>
    /// Drafts that start with the lines of an earlier document. A line left empty means that part did not come yet. It is
    /// shown on the review page and stays open there, instead of stopping the parts that did arrive.
    /// </summary>
    public static bool StartsFilled(Document document) => document.Kind is DocumentKind.Arrival or DocumentKind.Return || document.OrderId is not null;

    public static bool IsFor(SourceLine source, DocumentLine line) => source.SkuId == line.SkuId && source.HoldId == line.HoldId && source.LineId == line.SourceLineId;
}
