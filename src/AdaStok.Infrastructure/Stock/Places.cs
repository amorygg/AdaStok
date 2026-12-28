using System.Text.RegularExpressions;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

public sealed record PlaceView(Guid Id, Guid SiteId, string Code, string? Name, LocationKind Kind, bool IsMain, bool Active);

/// <summary>Shelves, back rooms and other places inside a site. Most shops need only the one every site starts with.</summary>
public sealed partial class Places(TenantGate gate)
{
    [GeneratedRegex("^[A-Z0-9-]{1,12}$")]
    private static partial Regex CodeFormat();

    public Task<Visit<Guid>> AddAsync(Caller caller, Guid tenantId, Guid siteId, string? code, string? name, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, Needs.ToChange(Permissions.ManageSites), async scope =>
        {
            var site = await scope.Db.Sites.AsNoTracking().SingleOrDefaultAsync(s => s.Id == siteId && s.Active, cancel);
            if (site is null) return Error.NotFound;
            var (clean, label) = ((code ?? "").Trim().ToUpperInvariant(), Variants.Clean(name));
            if (!CodeFormat().IsMatch(clean)) return Error.Invalid("place_code_format", "PlaceCode");
            if (label.Length is 0 or > 60) return Error.Invalid("place_name", "PlaceName");
            if (await scope.Db.Locations.AnyAsync(l => l.SiteId == siteId && l.Code == clean, cancel)) return Error.Conflict("place_code_taken", "PlaceCode");
            var place = new Location { TenantId = tenantId, Id = Guid.CreateVersion7(), SiteId = siteId, Code = clean, Name = label, Kind = LocationKind.Sellable };
            scope.Db.Locations.Add(place);
            scope.Audit("place.added", $"{site.Code} {clean}", ("name", label));
            return place.Id;
        }, cancel);

    /// <summary>A place closes only when it is empty and nobody has unfinished work there.</summary>
    public Task<Visit<bool>> SetActiveAsync(Caller caller, Guid tenantId, Guid placeId, bool active, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, Needs.ToChange(Permissions.ManageSites), async scope =>
        {
            var place = await scope.Db.Locations.SingleOrDefaultAsync(l => l.Id == placeId && l.Kind == LocationKind.Sellable && !l.IsMain, cancel);
            if (place is null) return Error.NotFound;
            if (place.Active == active) return true;
            if (!active && await scope.Db.Balances.AnyAsync(b => b.LocationId == placeId && b.OnHand > 0, cancel)) return Error.Conflict("place_has_stock");
            if (!active && await OpenWorkAsync(scope.Db, d => d.PlaceId == placeId || d.ToPlaceId == placeId, c => c.LocationId == placeId, cancel) is { Count: > 0 } unfinished) return Error.Conflict("site_has_work", names: unfinished);
            place.Active = active;
            scope.Audit(active ? "place.reopened" : "place.closed", $"{await scope.Db.Sites.Where(s => s.Id == place.SiteId).Select(s => s.Code).SingleAsync(cancel)} {place.Code}");
            return true;
        }, cancel);

    internal static Task<List<string>> OpenWorkAsync(TenantDb db, System.Linq.Expressions.Expression<Func<Document, bool>> documents, System.Linq.Expressions.Expression<Func<StockCount, bool>> counts, CancellationToken cancel) =>
        db.Documents.Where(d => d.State == DocumentState.Draft).Where(documents).Select(d => d.Number)
            .Concat(db.StockCounts.Where(c => c.State == CountState.Counting || c.State == CountState.Review).Where(counts).Select(c => c.Number)).OrderBy(n => n).Take(5).ToListAsync(cancel);

    internal static IEnumerable<Location> ForNewSite(Guid tenantId, Guid siteId) =>
    [
        new() { TenantId = tenantId, Id = Guid.CreateVersion7(), SiteId = siteId, Code = "MAIN", Kind = LocationKind.Sellable, IsMain = true },
        new() { TenantId = tenantId, Id = Guid.CreateVersion7(), SiteId = siteId, Code = "CHECK", Kind = LocationKind.Quarantine },
    ];

    internal static Task<Guid> MainAsync(TenantDb db, Guid siteId, CancellationToken cancel) => db.Locations.Where(l => l.SiteId == siteId && l.IsMain).Select(l => l.Id).SingleAsync(cancel);
    internal static Task<Guid> QuarantineAsync(TenantDb db, Guid siteId, CancellationToken cancel) => db.Locations.Where(l => l.SiteId == siteId && l.Kind == LocationKind.Quarantine).Select(l => l.Id).SingleAsync(cancel);

    /// <summary>The named place when goods for sale may be kept there, or the main one when none was named.</summary>
    internal static async Task<Guid?> ShelfAsync(TenantDb db, Guid siteId, Guid? placeId, CancellationToken cancel) =>
        await db.Locations.Where(l => l.SiteId == siteId && l.Kind == LocationKind.Sellable && l.Active && (placeId == null ? l.IsMain : l.Id == placeId)).Select(l => (Guid?)l.Id).SingleOrDefaultAsync(cancel);

    /// <summary>Main shelf first, then the others by code, and the quarantine place last.</summary>
    internal static async Task<IReadOnlyList<PlaceView>> OfAsync(TenantDb db, IReadOnlyCollection<Guid> siteIds, CancellationToken cancel) =>
        await db.Locations.AsNoTracking().Where(l => siteIds.Contains(l.SiteId) && l.Kind != LocationKind.Transit && l.Active).OrderBy(l => l.Kind == LocationKind.Quarantine).ThenByDescending(l => l.IsMain).ThenBy(l => l.Code)
            .Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).ToListAsync(cancel);
}
