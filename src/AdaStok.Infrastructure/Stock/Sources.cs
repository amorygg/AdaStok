using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>
/// Follows goods from one document to the next. What is left of a line is always worked out from saved documents that
/// were not cancelled, never kept as a number of its own that could go wrong.
/// </summary>
internal static class Sources
{
    /// <summary>Lines of documents that are saved and still stand.</summary>
    public static IQueryable<DocumentLine> Standing(TenantDb db) =>
        // One join inside the check, so the database can look for all cancelled documents at once instead of once per line.
        db.DocumentLines.Where(l => !l.Removed && l.Document.State == DocumentState.Posted && !db.Postings.Join(db.Postings, r => r.ReversesId, p => (Guid?)p.Id, (r, p) => p.DocumentId).Any(d => d == l.DocumentId));

    /// <summary>How much later documents already took from each of these lines.</summary>
    public static async Task<Dictionary<Guid, decimal>> UsedAsync(TenantDb db, IReadOnlyCollection<Guid> lineIds, CancellationToken cancel) =>
        await Standing(db).Where(l => l.SourceLineId != null && lineIds.Contains(l.SourceLineId.Value)).GroupBy(l => l.SourceLineId!.Value).Select(g => new { g.Key, Sum = g.Sum(l => l.Quantity ?? 0) }).ToDictionaryAsync(g => g.Key, g => g.Sum, cancel);

    /// <summary>Nothing when the draft stands on its own. Otherwise only the goods of the earlier document may go on it.</summary>
    public static async Task<IReadOnlyList<SourceLine>?> OfAsync(TenantScope scope, Document document, CancellationToken cancel)
    {
        if (document is { Kind: DocumentKind.Receipt, OrderId: { } order }) return await Orders.DueAsync(scope.Db, order, document.PlaceId!.Value, cancel);
        if (document.ParentId is not { } parent) return null;
        return document.Kind switch
        {
            DocumentKind.Arrival => await OnTheWayAsync(scope.Db, document.PlaceId!.Value, cancel),
            DocumentKind.Return => await ReturnableAsync(scope.Db, parent, document.PlaceId!.Value, cancel),
            DocumentKind.Move => await StillOnShelfAsync(scope.Db, parent, document.PlaceId!.Value, cancel),
            _ => await scope.Db.Holds.AsNoTracking().Where(h => h.DocumentId == parent && h.Remaining > 0).OrderBy(h => h.Id).Select(h => new SourceLine(h.SkuId, h.Remaining, h.LocationId, h.Id, null)).ToListAsync(cancel),
        };
    }

    /// <summary>Each transfer has a place of its own while it is on the way, so what is left of it is simply what is there.</summary>
    public static async Task<IReadOnlyList<SourceLine>> OnTheWayAsync(TenantDb db, Guid transitId, CancellationToken cancel) =>
        await db.Balances.AsNoTracking().Where(b => b.LocationId == transitId && b.OnHand > 0).OrderBy(b => b.SkuId).Select(b => new SourceLine(b.SkuId, b.OnHand, transitId, null, null)).ToListAsync(cancel);

    /// <summary>What a customer may still bring back from one sale. Cancelled returns do not count, earlier ones do.</summary>
    public static async Task<IReadOnlyList<SourceLine>> ReturnableAsync(TenantDb db, Guid issueId, Guid placeId, CancellationToken cancel)
    {
        var sold = await Standing(db).AsNoTracking().Where(l => l.DocumentId == issueId).OrderBy(l => l.LineNo).Select(l => new { l.Id, l.SkuId, Quantity = l.Quantity ?? 0 }).ToListAsync(cancel);
        var used = await UsedAsync(db, [.. sold.Select(s => s.Id)], cancel);
        return [.. sold.Select(s => new SourceLine(s.SkuId, s.Quantity - used.GetValueOrDefault(s.Id), placeId, null, s.Id)).Where(s => s.Left > 0)];
    }

    /// <summary>
    /// What may still be set aside from a delivery: the good pieces, less those set aside before, plus those that were
    /// checked and put back. Without this a supplier could be sent back more than they delivered.
    /// </summary>
    public static async Task<IReadOnlyList<SourceLine>> StillOnShelfAsync(TenantDb db, Guid receiptId, Guid placeId, CancellationToken cancel)
    {
        var good = await Standing(db).AsNoTracking().Where(l => l.DocumentId == receiptId && l.Condition == Condition.Good).OrderBy(l => l.LineNo).Select(l => new { l.Id, l.SkuId, l.OrderLineId, Quantity = l.Quantity ?? 0 }).ToListAsync(cancel);
        var ids = good.Select(g => g.Id).ToList();
        var aside = await Standing(db).Where(l => l.SourceLineId != null && ids.Contains(l.SourceLineId.Value)).Select(l => new { l.Id, Source = l.SourceLineId!.Value, Quantity = l.Quantity ?? 0 }).ToListAsync(cancel);
        var asideIds = aside.Select(a => a.Id).ToList();
        var back = await Standing(db).Where(l => l.Document.Kind == DocumentKind.Restock && l.SourceLineId != null && asideIds.Contains(l.SourceLineId.Value)).GroupBy(l => l.SourceLineId!.Value).Select(g => new { g.Key, Sum = g.Sum(l => l.Quantity ?? 0) }).ToDictionaryAsync(g => g.Key, g => g.Sum, cancel);
        // Goods without a known delivery name one when they go back to the supplier. That uses it up as well.
        var named = await Standing(db).Where(l => l.OriginLineId != null && ids.Contains(l.OriginLineId.Value)).GroupBy(l => l.OriginLineId!.Value).Select(g => new { g.Key, Sum = g.Sum(l => l.Quantity ?? 0) }).ToDictionaryAsync(g => g.Key, g => g.Sum, cancel);
        return [.. good.Select(g => new SourceLine(g.SkuId, g.Quantity - named.GetValueOrDefault(g.Id) - aside.Where(a => a.Source == g.Id).Sum(a => a.Quantity - back.GetValueOrDefault(a.Id)), placeId, null, g.Id, g.OrderLineId)).Where(s => s.Left > 0)];
    }
}
