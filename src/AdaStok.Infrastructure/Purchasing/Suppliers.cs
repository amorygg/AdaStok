using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Purchasing;

public sealed record SupplierView(Guid Id, string Name, string? Contact, int? LeadDays);

/// <summary>Who the business buys from. A name typed while receiving is enough to start one.</summary>
public sealed class Suppliers(TenantGate gate)
{
    private static readonly Needs ToManage = new(Permissions.ManagePurchasing);

    public Task<Visit<IReadOnlyList<SupplierView>>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<IReadOnlyList<SupplierView>>(caller, tenantId, ToManage, async scope =>
            await scope.Db.Suppliers.AsNoTracking().OrderBy(s => s.NameKey).Take(500).Select(s => new SupplierView(s.Id, s.Name, s.Contact, s.LeadDays)).ToListAsync(cancel), cancel);

    /// <summary>Changes one supplier, or adds one when no ID is given.</summary>
    public Task<Visit<Guid>> SaveAsync(Caller caller, Guid tenantId, Guid? supplierId, string? name, string? contact, string? leadDays, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToManage, async scope =>
        {
            var (clean, reach) = (Variants.Clean(name), Variants.Clean(contact));
            if (clean.Length is 0 or > 100) return Error.Invalid("supplier_required", "SupplierName");
            if (reach.Length > 200) return Error.Invalid("contact_long", "Contact");
            int? days = null;
            if (!string.IsNullOrWhiteSpace(leadDays))
            {
                if (!int.TryParse(leadDays.Trim(), out var typed) || typed is < 0 or > 365) return Error.Invalid("lead_days", "LeadDays");
                days = typed;
            }
            var key = clean.ToUpperInvariant();
            if (await scope.Db.Suppliers.AnyAsync(s => s.NameKey == key && s.Id != supplierId, cancel)) return Error.Conflict("supplier_taken", "SupplierName");
            var supplier = supplierId is null ? await FindOrAddAsync(scope, clean, cancel) : await scope.Db.Suppliers.SingleOrDefaultAsync(s => s.Id == supplierId, cancel);
            if (supplier is null) return Error.NotFound;
            (supplier.Name, supplier.NameKey, supplier.Contact, supplier.LeadDays) = (clean, key, reach.Length > 0 ? reach : null, days);
            scope.Audit("supplier.saved", clean);
            return supplier.Id;
        }, cancel);

    internal static async Task<Supplier> FindOrAddAsync(TenantScope scope, string name, CancellationToken cancel)
    {
        var key = name.ToUpperInvariant();
        if (await scope.Db.Suppliers.SingleOrDefaultAsync(s => s.NameKey == key, cancel) is { } known) return known;
        var supplier = new Supplier { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), Name = name, NameKey = key };
        scope.Db.Suppliers.Add(supplier);
        return supplier;
    }
}
