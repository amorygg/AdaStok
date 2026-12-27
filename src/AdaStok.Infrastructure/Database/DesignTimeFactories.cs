using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AdaStok.Infrastructure.Database;

// dotnet ef builds the model from these. It never connects while adding a migration.
internal sealed class IdentityDbFactory : IDesignTimeDbContextFactory<IdentityDb>
{
    public IdentityDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<IdentityDb>().UseNpgsql("Host=design-time", DatabaseSetup.HistoryIn<IdentityDb>).Options);
}

internal sealed class TenantDbFactory : IDesignTimeDbContextFactory<TenantDb>
{
    public TenantDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<TenantDb>().UseNpgsql("Host=design-time", DatabaseSetup.HistoryIn<TenantDb>).Options);
}
