using Microsoft.EntityFrameworkCore.Migrations;

namespace AdaStok.Infrastructure.Database;

/// <summary>Database rules every business table needs. A test fails if a table in the schema lacks them.</summary>
internal static class TenantProtection
{
    // Without a bound business this is NULL, so the policy matches nothing. As a sub-select it is worked out once for each
    // query. Written plainly it runs for every row, which made reading a large table four times slower.
    private const string BoundTenant = "(SELECT nullif(current_setting('adastok.tenant_id', true), '')::uuid)";
    private const string LookupUser = "(SELECT nullif(current_setting('adastok.lookup_user', true), '')::uuid)";

    private const string OwnMemberships = $"{BoundTenant} IS NULL AND active AND identity_user_id = {LookupUser}";
    private const string OwnBusinesses = $"{BoundTenant} IS NULL AND EXISTS (SELECT 1 FROM adastok.memberships m WHERE m.tenant_id = businesses.tenant_id AND m.active AND m.identity_user_id = {LookupUser})";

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

    /// <summary>Gives tables from earlier versions the policy above. Its meaning is the same.</summary>
    public static void RewritePolicies(this MigrationBuilder migration) =>
        migration.Sql($"""
            DO $body$
            DECLARE named text;
            BEGIN
              FOR named IN SELECT tablename FROM pg_policies WHERE schemaname = 'adastok' AND policyname = 'business_only' LOOP
                EXECUTE format($policy$ALTER POLICY business_only ON adastok.%I USING (tenant_id = {BoundTenant}) WITH CHECK (tenant_id = {BoundTenant})$policy$, named);
              END LOOP;
            END $body$;
            ALTER POLICY own_memberships ON adastok.memberships USING ({OwnMemberships});
            ALTER POLICY own_businesses ON adastok.businesses USING ({OwnBusinesses});
            """);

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
            CREATE POLICY own_memberships ON adastok.memberships FOR SELECT USING ({OwnMemberships});
            CREATE POLICY own_businesses ON adastok.businesses FOR SELECT USING ({OwnBusinesses});
            """);
}
