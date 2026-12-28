using System.Security.Cryptography;
using AdaStok.Core.Access;
using AdaStok.Infrastructure;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AdaStok.Load;

internal sealed record Shop(Guid Id, Guid Owner, int Items, int Number, IReadOnlyList<string> Staff);

/// <summary>
/// Fills a database of its own with ten invented businesses. One of them holds half of everything. The numbers depend
/// only on the row, so two runs compare the same data.
/// </summary>
internal sealed class Seed(string admin)
{
    public const string Database = "adastok_load";
    public const string Password = "kata sandi beban";
    private const int Businesses = 10, StaffEach = 3;

    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public string AppConnection => For("load_app");

    public async Task<IReadOnlyList<Shop>> FillAsync(int items, int movements)
    {
        await DropAsync();
        await RunAsync(admin, $"""
            DO $$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'adastok_app') THEN CREATE ROLE adastok_app NOLOGIN NOSUPERUSER NOBYPASSRLS; END IF; END $$;
            CREATE ROLE load_owner LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD '{_secret}';
            CREATE ROLE load_app LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD '{_secret}' IN ROLE adastok_app;
            """);
        await RunAsync(admin, $"CREATE DATABASE {Database} OWNER load_owner");
        await DatabaseSetup.MigrateAsync(For("load_owner"));

        await using var services = new ServiceCollection().AddAdaStokData(AppConnection).BuildServiceProvider();
        var shops = new List<Shop>();
        for (var n = 1; n <= Businesses; n++)
        {
            var own = n == 1 ? items / 2 : items / 2 / (Businesses - 1);
            var owner = await PersonAsync(services, $"owner{n}");
            var tenant = (await services.GetRequiredService<Workspaces>().CreateAsync(owner, $"Pemilik {n}", $"owner{n}@example.test", new(Guid.NewGuid(), $"Usaha {n}", "retail", "IDR", "Asia/Jakarta", "id-ID", "JKT", "Toko Jakarta"))).Value;
            var staff = new List<string>();
            var people = services.GetRequiredService<People>();
            var caller = new Caller(owner, true);
            var clerk = (await people.ListAsync(caller, tenant)).Result.Value.Roles.Single(r => r.Key == Roles.Clerk).Id;
            for (var s = 1; s <= (n == 1 ? StaffEach * 3 : StaffEach); s++)
            {
                var email = $"staff{n}-{s}@example.test";
                var id = await PersonAsync(services, $"staff{n}-{s}");
                var token = (await people.InviteAsync(caller, tenant, email, clerk, null)).Result.Value;
                if (!(await people.AcceptAsync(token, id, $"Petugas {n}-{s}", email)).Ok) throw new InvalidOperationException("The invented staff could not join.");
                staff.Add(email);
            }
            await FillAsync(tenant, own, (n == 1 ? movements / 2 : movements / 2 / (Businesses - 1)) - own);
            shops.Add(new(tenant, owner, own, n, staff));
        }
        await RunAsync(On(admin), "ANALYZE", 300);
        return shops;
    }

    /// <summary>Goes on with the data of an earlier run that was kept. What that run saved stays in it.</summary>
    public async Task<IReadOnlyList<Shop>> ReuseAsync()
    {
        await RunAsync(admin, $"ALTER ROLE load_owner PASSWORD '{_secret}'; ALTER ROLE load_app PASSWORD '{_secret}';");
        await DatabaseSetup.MigrateAsync(For("load_owner"));
        await using var connection = new NpgsqlConnection(On(admin));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT b.tenant_id, (SELECT identity_user_id FROM adastok.memberships m WHERE m.tenant_id = b.tenant_id AND m.email LIKE 'owner%'), (SELECT count(*)::int FROM adastok.skus s WHERE s.tenant_id = b.tenant_id),
                   split_part(b.display_name, ' ', 2)::int, (SELECT array_agg(email ORDER BY joined_at) FROM adastok.memberships m WHERE m.tenant_id = b.tenant_id AND m.email LIKE 'staff%')
            FROM adastok.businesses b ORDER BY 4
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var shops = new List<Shop>();
        while (await reader.ReadAsync()) shops.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetFieldValue<string[]>(4)));
        return shops;
    }

    public async Task DropAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await RunAsync(admin, $"DROP DATABASE IF EXISTS {Database} WITH (FORCE)");
        await RunAsync(admin, "DROP ROLE IF EXISTS load_app; DROP ROLE IF EXISTS load_owner;");
    }

    private static async Task<Guid> PersonAsync(IServiceProvider services, string name)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var user = new AppUser { Id = Guid.NewGuid(), UserName = $"{name}@example.test", Email = $"{name}@example.test", EmailConfirmed = true, DisplayName = name, SecurityStamp = Guid.NewGuid().ToString("N") };
        (user.NormalizedEmail, user.NormalizedUserName) = (user.Email.ToUpperInvariant(), user.UserName.ToUpperInvariant());
        user.PasswordHash = new PasswordHasher<AppUser>().HashPassword(user, Password);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>Every item starts with an opening count. Then a year of documents follows, ten lines each, and every second one touches the busiest item.</summary>
    private Task FillAsync(Guid tenant, int items, int movements) => RunAsync(On(admin), $"""
        SET session_replication_role = replica;
        SET synchronous_commit = off;
        CREATE FUNCTION pg_temp.timed(moment timestamptz, salt text) RETURNS uuid LANGUAGE sql IMMUTABLE AS $f$
          SELECT (lpad(to_hex((extract(epoch FROM moment) * 1000)::bigint), 12, '0') || '7' || substr(md5(salt), 1, 3) || '8' || substr(md5(salt), 4, 15))::uuid $f$;
        CREATE TEMP TABLE here AS SELECT b.id AS site, l.id AS place, m.id AS member FROM adastok.branches b
          JOIN adastok.locations l ON l.site_id = b.id AND l.is_main JOIN adastok.memberships m ON m.tenant_id = b.tenant_id WHERE b.tenant_id = '{tenant}' ORDER BY m.joined_at LIMIT 1;
        CREATE TEMP TABLE item AS SELECT n, pg_temp.timed('2025-12-01'::timestamptz + n * interval '1 second', 'sku' || n || '{tenant}') AS sku, md5('piece' || n || '{tenant}')::uuid AS piece, md5('box' || n || '{tenant}')::uuid AS box FROM generate_series(1, {items}) n;
        CREATE UNIQUE INDEX ON item (n);
        INSERT INTO adastok.products (tenant_id, id, name, category, axes, created_at) SELECT '{tenant}'::uuid, md5('p' || n || '{tenant}')::uuid, (ARRAY['Baterai','Kabel','Lampu','Lem','Buku','Pena','Sabun','Teh'])[1 + n % 8] || ' tipe ' || n, 'Kategori ' || n % 40, '{"{}"}', now() FROM item;
        INSERT INTO adastok.skus (tenant_id, id, product_id, code, code_key, base_unit, scale, options, option_key, active, created_at) SELECT '{tenant}'::uuid, sku, md5('p' || n || '{tenant}')::uuid, 'B-' || lpad(n::text, 6, '0'), 'B-' || lpad(n::text, 6, '0'), 'piece', 0, '{"{}"}', '', true, now() FROM item;
        INSERT INTO adastok.packs (tenant_id, id, sku_id, label, label_key, is_base, factor, entry_scale, created_at) SELECT '{tenant}'::uuid, piece, sku, 'piece', 'PIECE', true, 1, 0, now() FROM item UNION ALL SELECT '{tenant}'::uuid, box, sku, 'Dus', 'DUS', false, 12, 0, now() FROM item;
        INSERT INTO adastok.item_codes (tenant_id, id, sku_id, pack_id, code, origin, added_at) SELECT '{tenant}'::uuid, gen_random_uuid(), sku, box, '899' || lpad(n::text, 9, '0'), 'printed', now() FROM item;

        CREATE TEMP TABLE paper AS
          SELECT 0 AS d, 'opening' AS kind, 'OPN-0001' AS number, now() - interval '366 days' AS at
          UNION ALL SELECT d, CASE WHEN d % 4 = 0 THEN 'receipt' ELSE 'issue' END, CASE WHEN d % 4 = 0 THEN 'IN-' ELSE 'OUT-' END || lpad(d::text, 6, '0'), now() - interval '365 days' + d * (interval '365 days' / {movements / 10 + 1}) FROM generate_series(1, {movements / 10}) d;
        ALTER TABLE paper ADD id uuid, ADD posting uuid;
        UPDATE paper SET id = pg_temp.timed(at, 'doc' || d || '{tenant}'), posting = pg_temp.timed(at, 'post' || d || '{tenant}');
        INSERT INTO adastok.suppliers (tenant_id, id, name, name_key) SELECT '{tenant}'::uuid, md5('s' || s || '{tenant}')::uuid, 'Pemasok ' || s, 'PEMASOK ' || s FROM generate_series(1, 30) s;
        INSERT INTO adastok.documents (tenant_id, id, kind, number, state, site_id, created_by_id, created_at, occurred_on, version, assigned_to_id, place_id, reason, supplier_id, slip_no)
          SELECT '{tenant}'::uuid, id, kind, number, 'posted', site, member, at, (at AT TIME ZONE 'Asia/Jakarta')::date, 1, member, place, CASE WHEN kind = 'issue' THEN 'sale' END, CASE WHEN kind = 'receipt' THEN md5('s' || 1 + d % 30 || '{tenant}')::uuid END, CASE WHEN kind = 'receipt' THEN 'SJ-' || d END FROM paper, here;
        INSERT INTO adastok.postings (tenant_id, id, document_id, command_key, actor_id, posted_at) SELECT '{tenant}'::uuid, posting, id, gen_random_uuid(), member, at FROM paper, here;

        CREATE TEMP TABLE line AS
          SELECT 0 AS d, n AS l, n AS item, false AS boxed, CASE WHEN n = 1 THEN 5000000 ELSE 1000 END::numeric AS amount, gen_random_uuid() AS id FROM item
          UNION ALL SELECT d, l, CASE WHEN l = 1 AND d % 2 = 0 THEN 1 ELSE 2 + ((d::bigint * 7919 + l * 104729) % ({items} - 1))::int END, d % 4 = 0, CASE WHEN d % 4 = 0 THEN 1 + (d + l) % 5 ELSE 1 + (d * l) % 6 END, gen_random_uuid() FROM generate_series(1, {movements / 10}) d, generate_series(1, 10) l;
        INSERT INTO adastok.document_lines (tenant_id, id, document_id, line_no, sku_id, pack_id, location_id, entered, factor, quantity)
          SELECT '{tenant}'::uuid, line.id, paper.id, l, sku, CASE WHEN boxed THEN box ELSE piece END, place, amount, CASE WHEN boxed THEN 12 ELSE 1 END, amount * CASE WHEN boxed THEN 12 ELSE 1 END FROM line JOIN paper USING (d) JOIN item ON item.n = line.item, here;
        INSERT INTO adastok.movements (tenant_id, posting_id, line_id, sku_id, location_id, delta, balance_after, balance_version, reserved_delta, reserved_after)
          SELECT '{tenant}'::uuid, posting, id, sku, place, delta, sum(delta) OVER (PARTITION BY sku ORDER BY d, l), row_number() OVER (PARTITION BY sku ORDER BY d, l), 0, 0
          FROM (SELECT line.id, d, l, paper.posting, item.sku, place, CASE WHEN paper.kind = 'issue' THEN -amount WHEN boxed THEN amount * 12 ELSE amount END AS delta FROM line JOIN paper USING (d) JOIN item ON item.n = line.item, here) m ORDER BY d, l;
        INSERT INTO adastok.balances (tenant_id, sku_id, location_id, on_hand, reserved, version) SELECT '{tenant}'::uuid, sku_id, location_id, sum(delta), 0, count(*) FROM adastok.movements WHERE tenant_id = '{tenant}' GROUP BY sku_id, location_id;
        INSERT INTO adastok.document_counters (tenant_id, prefix, last) SELECT '{tenant}'::uuid, p, 9000000 FROM unnest(ARRAY['IN','OUT','OPN']) p;
        DISCARD TEMP;
        """, 600);

    private string For(string user) => new NpgsqlConnectionStringBuilder(admin) { Database = Database, Username = user, Password = _secret, MaxPoolSize = 40 }.ConnectionString;
    private static string On(string admin) => new NpgsqlConnectionStringBuilder(admin) { Database = Database, Pooling = false }.ConnectionString;

    private static async Task RunAsync(string connectionString, string sql, int seconds = 60)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = seconds };
        await command.ExecuteNonQueryAsync();
    }
}
