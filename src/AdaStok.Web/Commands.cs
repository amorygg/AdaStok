using AdaStok.Infrastructure;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Web;

/// <summary>What the person who runs the server can do from the command line, next to starting the app.</summary>
internal static class Commands
{
    /// <summary>The exit code, or nothing when the arguments ask for the app itself.</summary>
    public static async Task<int?> RunAsync(string[] args, IConfiguration configuration)
    {
        // Only what a command needs. The web part of the app is never started here.
        ServiceProvider Services() => new ServiceCollection().AddLogging().AddAdaStokData(Connection(configuration, "App")).BuildServiceProvider();
        switch (args)
        {
            case ["migrate", ..]:
                // Uses the owner login. The running app never has these rights.
                await DatabaseSetup.MigrateAsync(Connection(configuration, "Owner"));
                Console.WriteLine("The database is up to date.");
                return 0;
            case ["check", ..]:
                return await CheckAsync(Services());
            case ["recovered", ..]:
                // Messages that were waiting at the time of the backup have long been sent. Sending them again would confuse people.
                await using (var scope = Services().CreateAsyncScope())
                    Console.WriteLine($"{await scope.ServiceProvider.GetRequiredService<IdentityDb>().OutgoingMail.ExecuteDeleteAsync()} waiting messages removed.");
                return await CheckAsync(Services());
            case ["health", ..]:
                // For the container, which has no other program that could ask.
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) })
                    return (await http.GetAsync("http://localhost:8080/health")).IsSuccessStatusCode ? 0 : 1;
            case ["close", var id, ..] when Guid.TryParse(id, out var tenant):
                var closed = await Services().GetRequiredService<Departure>().CloseAsync(tenant);
                Console.WriteLine(closed.Ok ? $"{closed.Value} is closed. Its data stays until you delete it." : "There is no business with this ID.");
                return closed.Ok ? 0 : 1;
            case ["close", ..]:
                Console.WriteLine("Name the business: close <ID from its address>.");
                return 1;
            default:
                return null;
        }
    }

    public static string Connection(IConfiguration configuration, string name) => configuration.GetConnectionString(name)
        ?? throw new InvalidOperationException($"Set ConnectionStrings:{name}. For development, run scripts/dev-db.ps1 start.");

    private static async Task<int> CheckAsync(IServiceProvider services)
    {
        var check = await services.GetRequiredService<Checkups>().CountAsync();
        Console.WriteLine($"businesses={check.Businesses} documents={check.Documents} movements={check.Movements} positions={check.Positions} disagree={check.Wrong.Count}");
        foreach (var tenant in check.Wrong) Console.WriteLine($"  Stock and history disagree in business {tenant}.");
        return check.Wrong.Count == 0 ? 0 : 1;
    }
}
