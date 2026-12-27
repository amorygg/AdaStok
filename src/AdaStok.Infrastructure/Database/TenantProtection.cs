using Microsoft.EntityFrameworkCore.Migrations;

namespace AdaStok.Infrastructure.Database;

/// <summary>Database rules every business table needs. A test fails if a table in the schema lacks them.</summary>
internal static class TenantProtection
{
    // Without a bound business this is NULL, so the policy matches nothing.
    private const string BoundTenant = "nullif(current_setting('adastok.tenant_id', true), '')::uuid";
    private const string LookupUser = "nullif(current_setting('adastok.lookup_user', true), '')::uuid";

    /// <summary>The runtime role may read and insert, and update only the listed columns. It can never delete.</summary>
    public static void ProtectTenantTable(this MigrationBuilder migration, string table, params string[] updatable)
    {
        migration.Sql($"""
            ALTER TABLE adastok.{table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE adastok.{table} FORCE ROW LEVEL SECURITY;
            CREATE POLICY business_only ON adastok.{table} USING (tenant_id = {BoundTenant}) WITH CHECK (tenant_id = {BoundTenant});
            GRANT SELECT, INSERT ON adastok.{table} TO {DatabaseSetup.RuntimeRole};
            """);
        if (updatable.Length > 0)
            migration.Sql($"GRANT UPDATE ({string.Join(", ", updatable)}) ON adastok.{table} TO {DatabaseSetup.RuntimeRole};");
    }

    public static void MakeAppendOnly(this MigrationBuilder migration, string table) =>
        migration.Sql($"""
            CREATE TRIGGER append_only BEFORE UPDATE OR DELETE ON adastok.{table} FOR EACH ROW EXECUTE FUNCTION adastok.reject_history_edit();
            CREATE TRIGGER append_only_truncate BEFORE TRUNCATE ON adastok.{table} FOR EACH STATEMENT EXECUTE FUNCTION adastok.reject_history_edit();
            """);

    public static void AddHistoryGuard(this MigrationBuilder migration) =>
        migration.Sql($"""
            GRANT USAGE ON SCHEMA adastok TO {DatabaseSetup.RuntimeRole};
            CREATE FUNCTION adastok.reject_history_edit() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
              RAISE EXCEPTION 'History is append-only. Add a new entry instead.' USING ERRCODE = '55000';
            END $body$;
            """);

    /// <summary>
    /// Sign-in must find a person's workspaces before a business is chosen. These policies apply only while
    /// no business is bound, and show only the active memberships of the one account being looked up.
    /// </summary>
    public static void AddWorkspaceLookup(this MigrationBuilder migration) =>
        migration.Sql($"""
            CREATE POLICY own_memberships ON adastok.memberships FOR SELECT
              USING ({BoundTenant} IS NULL AND active AND identity_user_id = {LookupUser});
            CREATE POLICY own_businesses ON adastok.businesses FOR SELECT
              USING ({BoundTenant} IS NULL AND EXISTS (
                SELECT 1 FROM adastok.memberships m
                WHERE m.tenant_id = businesses.tenant_id AND m.active AND m.identity_user_id = {LookupUser}));
            """);
}
