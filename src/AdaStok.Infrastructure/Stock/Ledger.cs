using System.Security.Cryptography;
using System.Text;
using AdaStok.Core;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>One leg of a posting. Reserved changes what is promised to a customer and always names the reservation.</summary>
internal sealed record StockChange(DocumentLine Line, decimal Delta, decimal Reserved = 0, Guid? HoldId = null, Guid? At = null)
{
    public Guid LocationId => At ?? Line.LocationId;
}

internal sealed record PositionState(Guid SkuId, Guid LocationId, decimal OnHand, decimal Reserved, long Version);

/// <summary>The single write path for stock. Every feature that changes a quantity goes through <see cref="PostAsync"/>.</summary>
internal static class Ledger
{
    private static readonly Dictionary<DocumentKind, string> Prefixes = new()
    {
        [DocumentKind.Opening] = "OPN", [DocumentKind.Receipt] = "IN", [DocumentKind.Issue] = "OUT", [DocumentKind.Adjustment] = "ADJ", [DocumentKind.Reversal] = "REV",
        [DocumentKind.Hold] = "RSV", [DocumentKind.Unhold] = "RLS", [DocumentKind.Rehold] = "RSM",
        [DocumentKind.Move] = "MOV", [DocumentKind.Transfer] = "TRF", [DocumentKind.Arrival] = "ARR", [DocumentKind.Return] = "RET", [DocumentKind.Restock] = "BTS", [DocumentKind.SupplierReturn] = "SUP", [DocumentKind.WriteOff] = "WOF",
    };

    public static bool LooksLikeNumber(string text) => text.ToUpperInvariant().Split('-') is [var prefix, var digits] && Prefixes.ContainsValue(prefix) && digits.Length > 0 && digits.All(char.IsAsciiDigit);

    /// <summary>Numbers come from a counter row, so two people never get the same one and a discarded number is not reused.</summary>
    public static Task<string> NextNumberAsync(TenantScope scope, DocumentKind kind, CancellationToken cancel) => NextNumberAsync(scope, Prefixes[kind], cancel);
    public static Task<string> NextOrderNumberAsync(TenantScope scope, CancellationToken cancel) => NextNumberAsync(scope, "PO", cancel);
    public static Task<string> NextExchangeNumberAsync(TenantScope scope, CancellationToken cancel) => NextNumberAsync(scope, "EXC", cancel);
    public static Task<string> NextCountNumberAsync(TenantScope scope, CancellationToken cancel) => NextNumberAsync(scope, "CNT", cancel);

    private static async Task<string> NextNumberAsync(TenantScope scope, string prefix, CancellationToken cancel)
    {
        var next = (await scope.Db.Database.SqlQuery<long>($"""
            INSERT INTO adastok.document_counters (tenant_id, prefix, last) VALUES ({scope.TenantId}, {prefix}, 1)
            ON CONFLICT (tenant_id, prefix) DO UPDATE SET last = document_counters.last + 1 RETURNING last AS "Value"
            """).ToListAsync(cancel)).Single();
        return $"{prefix}-{next:D4}";
    }

    public static string Fingerprint(params object?[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));

    /// <summary>
    /// The recorded result when this key was already used for the same request, nothing when it is new, and a conflict
    /// when the key arrives with different content. Call it after locking the document and before checking its state.
    /// </summary>
    public static async Task<Outcome<Guid?>> ReplayAsync(TenantScope scope, Guid key, string fingerprint, CancellationToken cancel)
    {
        var before = await scope.Db.CommandReceipts.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, cancel);
        if (before is null) return (Guid?)null;
        return before.ActorId == scope.Member.Id && before.Fingerprint == fingerprint ? before.ResultId : Error.Conflict("command_reused");
    }

    public static void Remember(TenantScope scope, Guid key, string fingerprint, Guid result) =>
        scope.Db.CommandReceipts.Add(new CommandReceipt { TenantId = scope.TenantId, Key = key, ActorId = scope.Member.Id, Fingerprint = fingerprint, ResultId = result, CreatedAt = scope.Now });

    /// <summary>Creates missing positions at zero and locks all of them in one fixed order, so two postings queue instead of deadlocking.</summary>
    public static Task<List<PositionState>> LockAsync(TenantScope scope, IEnumerable<(Guid Sku, Guid Location)> positions, CancellationToken cancel)
    {
        var distinct = positions.Distinct().ToList();
        return scope.Db.Database.SqlQuery<PositionState>($"""
            SELECT sku_id AS "SkuId", location_id AS "LocationId", on_hand AS "OnHand", reserved AS "Reserved", version AS "Version"
            FROM adastok.lock_positions({distinct.Select(p => p.Sku).ToArray()}, {distinct.Select(p => p.Location).ToArray()})
            """).ToListAsync(cancel);
    }

    /// <summary>
    /// Posts all changes or none. Lines for the same position are added up first, so a repeated item cannot spend
    /// the same stock twice. What is reserved for a customer cannot leave without their reservation. The database
    /// refuses both even if this check were wrong.
    /// </summary>
    public static async Task<Outcome<Posting>> PostAsync(TenantScope scope, Document document, Guid commandKey, IReadOnlyList<StockChange> changes, Guid? reverses, CancellationToken cancel, bool settlesFreeze = false)
    {
        var real = changes.Where(c => c.Delta != 0 || c.Reserved != 0).ToList();
        var totals = real.GroupBy(c => (c.Line.SkuId, c.LocationId)).ToDictionary(g => g.Key, g => (OnHand: g.Sum(c => c.Delta), Reserved: g.Sum(c => c.Reserved)));
        var states = (await LockAsync(scope, totals.Keys, cancel))
            .Select(s => (s.SkuId, OnHand: s.OnHand + totals[(s.SkuId, s.LocationId)].OnHand, Reserved: s.Reserved + totals[(s.SkuId, s.LocationId)].Reserved)).ToList();
        // Nothing may build on an item whose stock and history disagree. The numbers would stay wrong and hide the cause.
        if ((await Checkups.DisputedAsync(scope.Db, cancel)).Intersect(totals.Keys.Select(k => k.SkuId)).ToList() is { Count: > 0 } disputed) return Error.Conflict("stock_disputed", names: await CodesAsync(scope, disputed, cancel));
        if (!settlesFreeze && await FrozenAsync(scope, real, cancel) is { } frozen) return frozen;
        if (await ChangedHoldAsync(scope, real, cancel) is { } changed) return changed;
        if (states.Where(s => s.OnHand < 0).Select(s => s.SkuId).ToList() is { Count: > 0 } missing) return Error.Conflict("not_enough", names: await CodesAsync(scope, missing, cancel));
        if (states.Where(s => s.OnHand < s.Reserved).Select(s => s.SkuId).ToList() is { Count: > 0 } promised) return Error.Conflict("only_reserved_left", names: await CodesAsync(scope, promised, cancel));

        var posting = new Posting { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), DocumentId = document.Id, CommandKey = commandKey, ActorId = scope.Member.Id, ReversesId = reverses };
        scope.Db.Postings.Add(posting);
        // Saved first, so the posting time is taken after the locks and follows the order of versions.
        await scope.Db.SaveChangesAsync(cancel);
        scope.Db.Movements.AddRange(real.OrderBy(c => c.Line.LineNo).ThenBy(c => c.Delta).Select(c => new Movement
        {
            TenantId = scope.TenantId, PostingId = posting.Id, LineId = c.Line.Id, SkuId = c.Line.SkuId, LocationId = c.LocationId, Delta = c.Delta, ReservedDelta = c.Reserved, HoldId = c.HoldId,
        }));
        document.State = DocumentState.Posted;
        return posting;
    }

    /// <summary>
    /// A frozen place gives nothing away and promises nothing new. Giving a reservation back or receiving goods still
    /// works, because the freeze must not stand in the way of its own solution.
    /// </summary>
    private static async Task<Error?> FrozenAsync(TenantScope scope, IReadOnlyList<StockChange> changes, CancellationToken cancel)
    {
        var taking = changes.Where(c => c.Delta < 0 || c.Reserved > 0).Select(c => (c.Line.SkuId, c.LocationId)).ToHashSet();
        if (taking.Count == 0) return null;
        var skus = taking.Select(t => t.SkuId).Distinct().ToList();
        var open = await scope.Db.Freezes.AsNoTracking().Where(f => f.EndedAt == null && skus.Contains(f.SkuId)).Select(f => new { f.SkuId, f.LocationId }).ToListAsync(cancel);
        var stopped = open.Where(f => taking.Contains((f.SkuId, f.LocationId))).Select(f => f.SkuId).ToList();
        return stopped.Count > 0 ? Error.Conflict("sales_stopped", names: await CodesAsync(scope, stopped, cancel)) : null;
    }

    /// <summary>Read after the positions are locked, because a reservation only changes together with its position.</summary>
    private static async Task<Error?> ChangedHoldAsync(TenantScope scope, IReadOnlyList<StockChange> changes, CancellationToken cancel)
    {
        var used = changes.Where(c => c.HoldId is not null).GroupBy(c => c.HoldId!.Value).ToDictionary(g => g.Key, g => g.Sum(c => c.Reserved));
        if (used.Count == 0) return null;
        // A reservation that this posting creates is not in the database yet, so it is not found here.
        var holds = await scope.Db.Holds.AsNoTracking().Where(h => used.Keys.Contains(h.Id)).Select(h => new { h.Id, h.Remaining, h.Quantity, h.Sku.Code }).ToListAsync(cancel);
        var wrong = holds.Where(h => h.Remaining + used[h.Id] < 0 || h.Remaining + used[h.Id] > h.Quantity).Select(h => h.Code).Distinct().Order(StringComparer.Ordinal).ToList();
        return wrong.Count > 0 ? Error.Conflict("hold_changed", names: wrong) : null;
    }

    public static Task<List<string>> CodesAsync(TenantScope scope, IReadOnlyCollection<Guid> skuIds, CancellationToken cancel) =>
        scope.Db.Skus.Where(s => skuIds.Contains(s.Id)).OrderBy(s => s.CodeKey).Select(s => s.Code).Take(10).ToListAsync(cancel);

    public static async Task<Document> NewDocumentAsync(TenantScope scope, DocumentKind kind, Guid siteId, DateOnly occurredOn, CancellationToken cancel, Guid? placeId = null, Guid? toPlaceId = null)
    {
        var document = new Document
        {
            TenantId = scope.TenantId, Id = Guid.CreateVersion7(), Kind = kind, Number = await NextNumberAsync(scope, kind, cancel), SiteId = siteId,
            CreatedById = scope.Member.Id, AssignedToId = scope.Member.Id, CreatedAt = scope.Now, OccurredOn = occurredOn, PlaceId = placeId ?? await Places.MainAsync(scope.Db, siteId, cancel), ToPlaceId = toPlaceId,
        };
        scope.Db.Documents.Add(document);
        return document;
    }

    public static DocumentLine NewLine(TenantScope scope, Document document, int lineNo, Guid skuId, Guid packId, decimal factor, Guid locationId, decimal? entered, Guid? holdId = null) => new()
    {
        TenantId = scope.TenantId, Id = Guid.CreateVersion7(), DocumentId = document.Id, LineNo = lineNo, SkuId = skuId, PackId = packId, Factor = factor,
        LocationId = locationId, Entered = entered, Quantity = entered * factor, HoldId = holdId,
    };

    /// <summary>The same goods, amounts and places on another document. A copy takes nothing from an earlier line.</summary>
    public static DocumentLine CopyLine(TenantScope scope, Document document, int lineNo, DocumentLine from)
    {
        var line = NewLine(scope, document, lineNo, from.SkuId, from.PackId, from.Factor, from.LocationId, from.Entered, from.HoldId);
        (line.ToLocationId, line.Condition) = (from.ToLocationId, from.Condition);
        return line;
    }

    /// <summary>
    /// Locks a document and the ones it came from, always from the later to the earlier. Two people deciding about the
    /// same goods then take turns, and the second one sees what the first one left.
    /// </summary>
    public static async Task LockChainAsync(TenantScope scope, Guid? documentId, CancellationToken cancel)
    {
        while (documentId is { } id)
            documentId = (await scope.Db.Documents.FromSql($"SELECT * FROM adastok.documents WHERE tenant_id = {scope.TenantId} AND id = {id} FOR UPDATE").AsNoTracking().Select(d => new { d.ParentId }).SingleAsync(cancel)).ParentId;
    }

    public static DateOnly Today(TenantScope scope) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(scope.Now, Zone(scope)).DateTime);
    public static TimeZoneInfo Zone(TenantScope scope) => TimeZoneInfo.FindSystemTimeZoneById(scope.Settings.TimeZone);

    /// <summary>Midnight after this day at the business, as a point in time.</summary>
    public static DateTimeOffset EndOf(TenantScope scope, DateOnly day)
    {
        var midnight = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, Zone(scope).GetUtcOffset(midnight)).ToUniversalTime();
    }
}
