using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdaStok.Infrastructure;

public static class ServiceSetup
{
    public static IServiceCollection AddAdaStokData(this IServiceCollection services, string appConnection)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContext<IdentityDb>(o => o.UseNpgsql(appConnection, DatabaseSetup.HistoryIn<IdentityDb>));
        services.AddDbContextFactory<TenantDb>(o => o.UseNpgsql(appConnection, DatabaseSetup.HistoryIn<TenantDb>));
        services.AddSingleton<TenantGate>();
        services.AddSingleton<Workspaces>();
        services.AddSingleton<Sites>();
        services.AddSingleton<People>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<History>();
        services.AddSingleton<Items>();
        services.AddSingleton<Fields>();
        services.AddSingleton<OpeningImports>();
        services.AddSingleton<StockViews>();
        services.AddSingleton<StockWork>();
        services.AddSingleton<Counts>();
        services.AddSingleton<Reservations>();
        services.AddSingleton<SetAside>();
        services.AddSingleton<Places>();
        services.AddSingleton<Transfers>();
        services.AddSingleton<Orders>();
        services.AddSingleton<Returns>();
        services.AddSingleton<Suppliers>();
        services.AddSingleton<Reorder>();
        services.AddSingleton<ReportService>();
        services.AddSingleton<Exceptions>();
        services.AddSingleton<Checkups>();
        services.AddSingleton<Departure>();
        return services;
    }
}
