using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace AdaStok.Infrastructure.Database;

public static class DatabaseSetup
{
    /// <summary>The login the web app uses. It owns nothing, so row policies always apply to it.</summary>
    public const string RuntimeRole = "adastok_app";

    /// <summary>Applies pending migrations. Connect as the owner role, never as the runtime role.</summary>
    public static async Task MigrateAsync(string ownerConnection, CancellationToken cancel = default)
    {
        await using var identity = new IdentityDb(new DbContextOptionsBuilder<IdentityDb>().UseNpgsql(ownerConnection, HistoryIn<IdentityDb>).Options);
        await identity.Database.MigrateAsync(cancel);
        await using var tenant = new TenantDb(new DbContextOptionsBuilder<TenantDb>().UseNpgsql(ownerConnection, HistoryIn<TenantDb>).Options);
        await tenant.Database.MigrateAsync(cancel);
    }

    internal static void HistoryIn<TContext>(NpgsqlDbContextOptionsBuilder options) =>
        options.MigrationsHistoryTable("migrations_history", typeof(TContext) == typeof(IdentityDb) ? IdentityDb.Schema : TenantDb.Schema);
}
