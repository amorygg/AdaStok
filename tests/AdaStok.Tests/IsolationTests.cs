using Microsoft.EntityFrameworkCore;
using AdaStok.Core.Access;
using AdaStok.Infrastructure.Tenancy;
using Npgsql;

namespace AdaStok.Tests;

/// <summary>T01: two businesses share codes and people, and disclose nothing to each other.</summary>
public sealed class IsolationTests(TestDatabase db)
{
    [Fact]
    public async Task Two_businesses_can_use_the_same_site_code()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (a, b) = (await db.NewBusinessAsync(ani, "A"), await db.NewBusinessAsync(budi, "B"));

        Assert.Equal("JKT", Assert.Single((await db.Sites.ListAsync(ani.Caller, a)).Result.Value.Sites).Code);
        Assert.Equal("JKT", Assert.Single((await db.Sites.ListAsync(budi.Caller, b)).Result.Value.Sites).Code);
        Expect.Fails(await db.Sites.AddAsync(ani.Caller, a, " jkt ", "Duplicate"), "site_code_taken");
    }

    [Fact]
    public async Task A_person_outside_the_business_gets_not_found_for_reads_and_changes()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var a = await db.NewBusinessAsync(ani);
        await db.NewBusinessAsync(budi);
        var site = (await db.Sites.ListAsync(ani.Caller, a)).Result.Value.Sites[0].Id;

        var today = await db.Workspaces.TodayAsync(budi.Caller, a, null);
        Assert.Null(today.Shell);
        Expect.Fails(today, "not_found");
        Expect.Fails(await db.People.ListAsync(budi.Caller, a), "not_found");
        Expect.Fails(await db.History.ListAsync(budi.Caller, a, null), "not_found");
        Expect.Fails(await db.Settings.GetAsync(budi.Caller, a), "not_found");
        Expect.Fails(await db.Sites.AddAsync(budi.Caller, a, "X", "X"), "not_found");
        Expect.Fails(await db.Sites.SetActiveAsync(budi.Caller, a, site, false), "not_found");
    }

    [Fact]
    public async Task Ids_from_another_business_are_not_found_inside_ones_own()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (a, b) = (await db.NewBusinessAsync(ani), await db.NewBusinessAsync(budi));
        var foreignSite = (await db.Sites.ListAsync(budi.Caller, b)).Result.Value.Sites[0].Id;
        var foreignRole = await db.RoleAsync(budi, b, Roles.Clerk);
        var foreignMember = await db.MemberIdAsync(budi, b, budi);
        var ownRole = await db.RoleAsync(ani, a, Roles.Clerk);

        Expect.Fails(await db.Sites.SetActiveAsync(ani.Caller, a, foreignSite, false), "not_found");
        Expect.Fails(await db.Workspaces.TodayAsync(ani.Caller, a, foreignSite), "not_found");
        Expect.Fails(await db.People.SetActiveAsync(ani.Caller, a, foreignMember, false), "not_found");
        Expect.Fails(await db.People.InviteAsync(ani.Caller, a, "x@example.test", foreignRole, null), "role_required");
        Expect.Fails(await db.People.InviteAsync(ani.Caller, a, "x@example.test", ownRole, foreignSite), "site_required");
    }

    [Fact]
    public async Task A_person_in_two_businesses_keeps_separate_roles()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (a, b) = (await db.NewBusinessAsync(ani, "Toko A"), await db.NewBusinessAsync(budi, "Toko B"));
        await db.JoinAsync(ani, a, budi, Roles.Clerk);

        Assert.Equal([(a, "Toko A"), (b, "Toko B")], await db.Gate.WorkspacesAsync(budi.Caller.UserId));
        Assert.Equal([(a, "Toko A")], await db.Gate.WorkspacesAsync(ani.Caller.UserId));
        Expect.Fails(await db.People.ListAsync(budi.Caller, a), "permission_needed");
        Assert.True((await db.People.ListAsync(budi.Caller, b)).Result.Ok);
    }

    [Fact]
    public async Task The_runtime_login_sees_nothing_until_a_business_is_bound_and_a_pooled_connection_forgets_it()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        // One physical connection, so every open below reuses the session that was bound before.
        var pooled = new NpgsqlConnectionStringBuilder(db.AppConnection) { MaxPoolSize = 1, ApplicationName = "isolation" }.ConnectionString;

        Assert.Equal(0, await CountAsync(pooled, null));
        Assert.Equal(1, await CountAsync(pooled, a));
        Assert.Equal(0, await CountAsync(pooled, null));
        Assert.Equal(0, await CountAsync(pooled, Guid.NewGuid()));
    }

    [Fact]
    public async Task The_runtime_login_cannot_write_into_another_business()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (a, b) = (await db.NewBusinessAsync(ani), await db.NewBusinessAsync(budi));

        var insert = await Assert.ThrowsAsync<PostgresException>(() => RunAsAppAsync(a, $"INSERT INTO adastok.branches (tenant_id, id, code, name, active) VALUES ('{b}', gen_random_uuid(), 'BAD', 'Bad', true)"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, insert.SqlState);
        Assert.Equal(0, await RunAsAppAsync(a, $"UPDATE adastok.branches SET active = false WHERE tenant_id = '{b}'"));

        var foreignMember = await db.MemberIdAsync(budi, b, budi);
        var role = await db.RoleAsync(ani, a, Roles.Clerk);
        var link = await Assert.ThrowsAsync<PostgresException>(() => RunAsAppAsync(a, $"INSERT INTO adastok.assignments (tenant_id, id, member_id, role_id, starts_at) VALUES ('{a}', gen_random_uuid(), '{foreignMember}', '{role}', now())"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, link.SqlState);
    }

    [Fact]
    public async Task The_workspace_lookup_shows_only_ones_own_active_memberships_and_never_while_a_business_is_bound()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (a, b) = (await db.NewBusinessAsync(ani), await db.NewBusinessAsync(budi));
        await db.JoinAsync(ani, a, budi, Roles.Clerk);

        await using var connection = await db.OpenAsync(db.AppConnection);
        async Task<long> Visible(string sql) => (long)(await new NpgsqlCommand(sql, connection).ExecuteScalarAsync())!;
        await using var transaction = await connection.BeginTransactionAsync();
        await Visible($"SELECT length(set_config('adastok.lookup_user', '{budi.Caller.UserId}', true))::bigint");
        Assert.Equal(2, await Visible("SELECT count(*) FROM adastok.memberships"));
        Assert.Equal(0, await Visible("SELECT count(*) FROM adastok.branches"));
        await Visible($"SELECT length(set_config('adastok.tenant_id', '{b}', true))::bigint");
        Assert.Equal(1, await Visible("SELECT count(*) FROM adastok.memberships"));
    }

    [Theory]
    [InlineData("DELETE FROM adastok.audit_events")]
    [InlineData("UPDATE adastok.audit_events SET action = 'x'")]
    [InlineData("UPDATE adastok.settings_versions SET currency = 'USD'")]
    [InlineData("DELETE FROM adastok.memberships")]
    [InlineData("UPDATE adastok.role_permissions SET permission = 'cost.read'")]
    [InlineData("UPDATE adastok.memberships SET identity_user_id = gen_random_uuid()")]
    [InlineData("TRUNCATE adastok.audit_events")]
    [InlineData("ALTER TABLE adastok.businesses DISABLE ROW LEVEL SECURITY")]
    [InlineData("DROP POLICY business_only ON adastok.businesses")]
    [InlineData("CREATE TABLE adastok.extra (id int)")]
    public async Task The_runtime_login_cannot_rewrite_history_or_change_the_schema(string sql)
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsAppAsync(a, sql));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Theory]
    [InlineData("DELETE FROM adastok.audit_events")]
    [InlineData("UPDATE adastok.settings_versions SET currency = 'USD'")]
    [InlineData("TRUNCATE adastok.audit_events")]
    public async Task Even_the_table_owner_cannot_rewrite_history(string sql)
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db.OwnerConnection, a, sql));
        Assert.Equal("55000", error.SqlState);
    }

    [Fact]
    public async Task Either_safeguard_is_enough_when_the_other_one_fails()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var (hers, his) = (await db.NewBusinessAsync(ani), await db.NewBusinessAsync(budi));
        // The app names his business by mistake. The database still shows only hers, so nothing is left.
        Assert.Equal(0, (await db.Gate.RunAsync<int>(ani.Caller, hers, Needs.Membership, async scope => { scope.Db.Bound = his; return await scope.Db.Sites.CountAsync(); })).Result.Value);
        // The database is bound to his by mistake. The app still asks for hers.
        Assert.Equal(0, (await db.Gate.RunAsync<int>(ani.Caller, hers, Needs.Membership, async scope =>
        {
            await scope.Db.Database.ExecuteSqlAsync($"SELECT set_config('adastok.tenant_id', {his.ToString()}, true)");
            return await scope.Db.Sites.CountAsync();
        })).Result.Value);
        Assert.Equal(1, (await db.Gate.RunAsync<int>(ani.Caller, hers, Needs.Membership, async scope => await scope.Db.Sites.CountAsync())).Result.Value);
    }

    [Fact]
    public async Task Every_business_table_forces_its_row_policy()
    {
        await using var connection = await db.OpenAsync(db.OwnerConnection);
        await using var command = new NpgsqlCommand("""
            SELECT coalesce(string_agg(c.relname, ', '), '') FROM pg_class c
            WHERE c.relnamespace = 'adastok'::regnamespace AND c.relkind IN ('r', 'p') AND c.relname <> 'migrations_history'
              AND NOT (c.relrowsecurity AND c.relforcerowsecurity
                AND EXISTS (SELECT FROM pg_policy p WHERE p.polrelid = c.oid AND p.polname = 'business_only')
                AND EXISTS (SELECT FROM pg_attribute t WHERE t.attrelid = c.oid AND t.attname = 'tenant_id' AND t.attnotnull))
            """, connection);
        Assert.Equal("", await command.ExecuteScalarAsync());
    }

    private Task<int> RunAsAppAsync(Guid tenant, string sql) => RunAsync(db.AppConnection, tenant, sql);

    private async Task<int> RunAsync(string connectionString, Guid tenant, string sql)
    {
        await using var connection = await db.OpenAsync(connectionString);
        await using var transaction = await connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{tenant}', true)", connection).ExecuteNonQueryAsync();
        return await new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string connectionString, Guid? tenant)
    {
        await using var connection = await db.OpenAsync(connectionString);
        await using var transaction = await connection.BeginTransactionAsync();
        if (tenant is not null)
            await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{tenant}', true)", connection).ExecuteNonQueryAsync();
        var count = (long)(await new NpgsqlCommand("SELECT count(*) FROM adastok.businesses", connection).ExecuteScalarAsync())!;
        await transaction.CommitAsync();
        return count;
    }
}
