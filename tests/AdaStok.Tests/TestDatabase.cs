using System.Security.Cryptography;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Infrastructure;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

[assembly: AssemblyFixture(typeof(TestDatabase))]

namespace AdaStok.Tests;

/// <summary>
/// One real PostgreSQL database per run. Migrations run as a non-superuser owner and the code under test
/// connects as a login that has only the runtime role. Tests create their own businesses, so they can run together.
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..12];
    private NpgsqlConnectionStringBuilder _admin = null!;
    private ServiceProvider _services = null!;

    public string AppConnection { get; private set; } = "";
    public string OwnerConnection { get; private set; } = "";
    public MovableClock Clock { get; } = new();
    public TestApp App { get; private set; } = null!;
    public Workspaces Workspaces => _services.GetRequiredService<Workspaces>();
    public Sites Sites => _services.GetRequiredService<Sites>();
    public People People => _services.GetRequiredService<People>();
    public SettingsService Settings => _services.GetRequiredService<SettingsService>();
    public History History => _services.GetRequiredService<History>();
    public Items Items => _services.GetRequiredService<Items>();
    public ReportService Reports => _services.GetRequiredService<ReportService>();
    public Departure Departure => _services.GetRequiredService<Departure>();
    public Checkups Checkups => _services.GetRequiredService<Checkups>();
    public Exceptions Exceptions => _services.GetRequiredService<Exceptions>();
    public Fields Fields => _services.GetRequiredService<Fields>();
    public OpeningImports Imports => _services.GetRequiredService<OpeningImports>();
    public StockViews Stock => _services.GetRequiredService<StockViews>();
    public StockWork Work => _services.GetRequiredService<StockWork>();
    public Counts Counts => _services.GetRequiredService<Counts>();
    public Reorder Reorder => _services.GetRequiredService<Reorder>();
    public Returns Returns => _services.GetRequiredService<Returns>();
    public Orders Orders => _services.GetRequiredService<Orders>();
    public Suppliers Suppliers => _services.GetRequiredService<Suppliers>();
    public Transfers Transfers => _services.GetRequiredService<Transfers>();
    public SetAside SetAside => _services.GetRequiredService<SetAside>();
    public Places Places => _services.GetRequiredService<Places>();
    public Reservations Reservations => _services.GetRequiredService<Reservations>();
    public TenantGate Gate => _services.GetRequiredService<TenantGate>();

    public async ValueTask InitializeAsync()
    {
        _admin = new(AdminConnection());
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await AdminAsync($"""
            DO $$ BEGIN
              IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'adastok_app') THEN CREATE ROLE adastok_app NOLOGIN NOSUPERUSER NOBYPASSRLS; END IF;
            END $$;
            CREATE ROLE test_owner_{_id} LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD '{password}';
            CREATE ROLE test_app_{_id} LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD '{password}' IN ROLE adastok_app;
            """);
        await AdminAsync($"CREATE DATABASE test_{_id} OWNER test_owner_{_id}");
        OwnerConnection = ConnectionFor($"test_owner_{_id}", password);
        AppConnection = ConnectionFor($"test_app_{_id}", password);
        await DatabaseSetup.MigrateAsync(OwnerConnection);
        _services = new ServiceCollection().AddSingleton<TimeProvider>(Clock).AddAdaStokData(AppConnection).BuildServiceProvider();
        App = new TestApp(this);
        // Starts the server once, before tests ask for it in parallel.
        _ = App.Server;
    }

    public async ValueTask DisposeAsync()
    {
        if (App is not null) await App.DisposeAsync();
        if (_services is not null) await _services.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await AdminAsync($"DROP DATABASE IF EXISTS test_{_id} WITH (FORCE)");
        await AdminAsync($"DROP ROLE IF EXISTS test_app_{_id}; DROP ROLE IF EXISTS test_owner_{_id};");
    }

    public async Task<Person> NewPersonAsync(string name, bool secondStep = true)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var id = Guid.NewGuid();
        var email = $"{name.ToLowerInvariant()}-{id:N}@example.test";
        db.Users.Add(new AppUser { Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), EmailConfirmed = true, DisplayName = name });
        await db.SaveChangesAsync();
        return new(new Caller(id, secondStep), name, email);
    }

    public async Task<Guid> NewBusinessAsync(Person owner, string name = "Toko Uji", string template = "retail", string site = "JKT") =>
        (await Workspaces.CreateAsync(owner.Caller.UserId, owner.Name, owner.Email, new(Guid.NewGuid(), name, template, "IDR", "Asia/Jakarta", "id-ID", site, "Jakarta"))).Value;

    public async Task<Guid> RoleAsync(Person owner, Guid tenant, string key) =>
        (await People.ListAsync(owner.Caller, tenant)).Result.Value.Roles.Single(r => r.Key == key).Id;

    /// <summary>Invites and joins a new person, the way the app does it.</summary>
    public async Task<Person> JoinAsync(Person owner, Guid tenant, string name, string role, Guid? site = null)
    {
        var person = await NewPersonAsync(name);
        await JoinAsync(owner, tenant, person, role, site);
        return person;
    }

    public async Task JoinAsync(Person owner, Guid tenant, Person person, string role, Guid? site = null)
    {
        var token = (await People.InviteAsync(owner.Caller, tenant, person.Email, await RoleAsync(owner, tenant, role), site)).Result.Value;
        Assert.True((await People.AcceptAsync(token, person.Caller.UserId, person.Name, person.Email)).Ok);
    }

    public async Task<Guid> MemberIdAsync(Person owner, Guid tenant, Person person) =>
        (await People.ListAsync(owner.Caller, tenant)).Result.Value.People.Single(p => p.Email == person.Email).Id;

    public async Task<NpgsqlConnection> OpenAsync(string connection)
    {
        var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        return open;
    }

    private string ConnectionFor(string user, string password) =>
        new NpgsqlConnectionStringBuilder { Host = _admin.Host, Port = _admin.Port, Database = $"test_{_id}", Username = user, Password = password, MaxPoolSize = 12 }.ConnectionString;

    private async Task AdminAsync(string sql)
    {
        await using var connection = await OpenAsync(_admin.ConnectionString);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static string AdminConnection()
    {
        if (Environment.GetEnvironmentVariable("ADASTOK_TEST_ADMIN") is { Length: > 0 } configured) return configured;
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdaStok-dev", "test-admin-connection.txt");
        return File.Exists(file) ? File.ReadAllText(file)
            : throw new InvalidOperationException("Start the development database with scripts/dev-db.ps1 start, or set ADASTOK_TEST_ADMIN.");
    }
}

public sealed record Person(Caller Caller, string Name, string Email);

/// <summary>Real time, moved forward for the current test only.</summary>
public sealed class MovableClock : TimeProvider
{
    private readonly AsyncLocal<TimeSpan> _ahead = new();

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead.Value;

    public IDisposable AheadBy(TimeSpan time)
    {
        _ahead.Value = time;
        return new Reset(this);
    }

    private sealed class Reset(MovableClock clock) : IDisposable
    {
        public void Dispose() => clock._ahead.Value = TimeSpan.Zero;
    }
}

internal static class Expect
{
    public static void Fails<T>(Outcome<T> outcome, string code) => Assert.Equal(code, outcome.Error?.Code);
    public static void Fails<T>(Visit<T> visit, string code) => Fails(visit.Result, code);
}
