using System.Security.Cryptography;
using System.Text;
using AdaStok.Core;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

internal sealed record StockChange(DocumentLine Line, decimal Delta);
internal sealed record PositionState(Guid SkuId, Guid LocationId, decimal OnHand, long Version);

/// <summary>The single write path for stock. Every feature that changes a quantity goes through <see cref="PostAsync"/>.</summary>
internal static class Ledger
{
    private static readonly Dictionary<DocumentKind, string> Prefixes = new()
    {
        [DocumentKind.Opening] = "OPN", [DocumentKind.Receipt] = "IN", [DocumentKind.Issue] = "OUT", [DocumentKind.Adjustment] = "ADJ", [DocumentKind.Reversal] = "REV",
    };

    public static bool LooksLikeNumber(string text) => text.ToUpperInvariant().Split('-') is [var prefix, var digits] && Prefixes.ContainsValue(prefix) && digits.Length > 0 && digits.All(char.IsAsciiDigit);

    /// <summary>Numbers come from a counter row, so two people never get the same one and a discarded number is not reused.</summary>
    public static Task<string> NextNumberAsync(TenantScope scope, DocumentKind kind, CancellationToken cancel) => NextNumberAsync(scope, Prefixes[kind], cancel);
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
            SELECT sku_id AS "SkuId", location_id AS "LocationId", on_hand AS "OnHand", version AS "Version"
            FROM adastok.lock_positions({distinct.Select(p => p.Sku).ToArray()}, {distinct.Select(p => p.Location).ToArray()})
            """).ToListAsync(cancel);
    }

    /// <summary>
    /// Posts all changes or none. Lines for the same position are added up first, so a repeated item cannot spend
    /// the same stock twice. The database refuses a negative balance even if this check were wrong.
    /// </summary>
    public static async Task<Outcome<Posting>> PostAsync(TenantScope scope, Document document, Guid commandKey, IReadOnlyList<StockChange> changes, Guid? reverses, CancellationToken cancel)
    {
        var totals = changes.Where(c => c.Delta != 0).GroupBy(c => (c.Line.SkuId, c.Line.LocationId)).ToDictionary(g => g.Key, g => g.Sum(c => c.Delta));
        var states = await LockAsync(scope, totals.Keys, cancel);
        var short_ = states.Where(s => s.OnHand + totals[(s.SkuId, s.LocationId)] < 0).Select(s => s.SkuId).ToList();
        if (short_.Count > 0) return Error.Conflict("not_enough", names: await scope.Db.Skus.Where(s => short_.Contains(s.Id)).OrderBy(s => s.CodeKey).Select(s => s.Code).Take(10).ToListAsync(cancel));

        var posting = new Posting { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), DocumentId = document.Id, CommandKey = commandKey, ActorId = scope.Member.Id, ReversesId = reverses };
        scope.Db.Postings.Add(posting);
        // Saved first, so the posting time is taken after the locks and follows the order of versions.
        await scope.Db.SaveChangesAsync(cancel);
        scope.Db.Movements.AddRange(changes.Where(c => c.Delta != 0).OrderBy(c => c.Line.LineNo).Select(c => new Movement
        {
            TenantId = scope.TenantId, PostingId = posting.Id, LineId = c.Line.Id, SkuId = c.Line.SkuId, LocationId = c.Line.LocationId, Delta = c.Delta,
        }));
        document.State = DocumentState.Posted;
        return posting;
    }

    public static async Task<Document> NewDocumentAsync(TenantScope scope, DocumentKind kind, Guid siteId, DateOnly occurredOn, CancellationToken cancel)
    {
        var document = new Document
        {
            TenantId = scope.TenantId, Id = Guid.CreateVersion7(), Kind = kind, Number = await NextNumberAsync(scope, kind, cancel), SiteId = siteId,
            CreatedById = scope.Member.Id, AssignedToId = scope.Member.Id, CreatedAt = scope.Now, OccurredOn = occurredOn,
        };
        scope.Db.Documents.Add(document);
        return document;
    }

    public static DocumentLine NewLine(TenantScope scope, Document document, int lineNo, Guid skuId, Guid packId, decimal factor, Guid locationId, decimal? entered) => new()
    {
        TenantId = scope.TenantId, Id = Guid.CreateVersion7(), DocumentId = document.Id, LineNo = lineNo, SkuId = skuId, PackId = packId, Factor = factor,
        LocationId = locationId, Entered = entered, Quantity = entered * factor,
    };

    public static Task<Guid> SellableAsync(TenantDb db, Guid siteId, CancellationToken cancel) =>
        db.Locations.Where(l => l.SiteId == siteId && l.Kind == LocationKind.Sellable).Select(l => l.Id).SingleAsync(cancel);

    public static DateOnly Today(TenantScope scope) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(scope.Now, Zone(scope)).DateTime);
    public static TimeZoneInfo Zone(TenantScope scope) => TimeZoneInfo.FindSystemTimeZoneById(scope.Settings.TimeZone);

    public static Location NewSellable(Guid tenantId, Guid siteId) => new() { TenantId = tenantId, Id = Guid.CreateVersion7(), SiteId = siteId, Code = "MAIN", Kind = LocationKind.Sellable };
}
