using Microsoft.EntityFrameworkCore.Migrations;

namespace AdaStok.Infrastructure.Database;

/// <summary>
/// The part of the ledger that lives in the database. Balances have no update right for the app: only the trigger
/// on a new movement changes them, so a balance and its history cannot be written apart from each other.
/// </summary>
internal static class LedgerSql
{
    public static void AddLedgerEngine(this MigrationBuilder migration)
    {
        migration.Sql("""
            CREATE TABLE adastok.document_counters (
              tenant_id uuid NOT NULL REFERENCES adastok.businesses (tenant_id),
              prefix text NOT NULL, last bigint NOT NULL CHECK (last > 0),
              PRIMARY KEY (tenant_id, prefix));
            """);
        migration.ProtectTenantTable("document_counters", "last");
        // Both functions run as the table owner. Row policies are forced on the owner too, so they still see one business only.
        migration.Sql($"""
            CREATE FUNCTION adastok.apply_movement() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = adastok, pg_temp AS $body$
            BEGIN
              UPDATE adastok.balances SET on_hand = on_hand + NEW.delta, version = version + 1
              WHERE tenant_id = NEW.tenant_id AND sku_id = NEW.sku_id AND location_id = NEW.location_id
              RETURNING on_hand, version INTO NEW.balance_after, NEW.balance_version;
              IF NOT FOUND THEN RAISE EXCEPTION 'Lock the position before moving stock' USING ERRCODE = '55000'; END IF;
              RETURN NEW;
            END $body$;
            CREATE TRIGGER apply_movement BEFORE INSERT ON adastok.movements FOR EACH ROW EXECUTE FUNCTION adastok.apply_movement();

            CREATE FUNCTION adastok.lock_positions(skus uuid[], locations uuid[])
            RETURNS TABLE (sku_id uuid, location_id uuid, on_hand numeric, version bigint)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = adastok, pg_temp AS $body$
            #variable_conflict use_column
            BEGIN
              INSERT INTO adastok.balances (tenant_id, sku_id, location_id, on_hand, version)
              SELECT nullif(current_setting('adastok.tenant_id', true), '')::uuid, p.s, p.l, 0, 0 FROM unnest(skus, locations) AS p(s, l) ORDER BY p.s, p.l
              ON CONFLICT DO NOTHING;
              RETURN QUERY SELECT b.sku_id, b.location_id, b.on_hand, b.version FROM adastok.balances b
                WHERE (b.sku_id, b.location_id) IN (SELECT * FROM unnest(skus, locations)) ORDER BY b.sku_id, b.location_id FOR UPDATE;
            END $body$;
            REVOKE EXECUTE ON FUNCTION adastok.apply_movement(), adastok.lock_positions(uuid[], uuid[]) FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION adastok.lock_positions(uuid[], uuid[]) TO {DatabaseSetup.RuntimeRole};

            CREATE VIEW adastok.ledger_mismatches WITH (security_invoker = true) AS
            WITH history AS (
              SELECT tenant_id, sku_id, location_id, sum(delta) AS moved, max(balance_version) AS last_version, count(*) AS events
              FROM adastok.movements GROUP BY tenant_id, sku_id, location_id
            ), steps AS (
              SELECT tenant_id, sku_id, location_id, bool_or(balance_after <> running) AS broken FROM (
                SELECT tenant_id, sku_id, location_id, balance_after,
                       sum(delta) OVER (PARTITION BY tenant_id, sku_id, location_id ORDER BY balance_version) AS running
                FROM adastok.movements) s GROUP BY tenant_id, sku_id, location_id
            )
            SELECT tenant_id, sku_id, location_id, b.on_hand, h.moved
            FROM adastok.balances b FULL JOIN history h USING (tenant_id, sku_id, location_id) LEFT JOIN steps s USING (tenant_id, sku_id, location_id)
            WHERE b.version IS NULL OR b.on_hand <> coalesce(h.moved, 0) OR b.version <> coalesce(h.last_version, 0) OR b.version <> coalesce(h.events, 0) OR s.broken;
            GRANT SELECT ON adastok.ledger_mismatches TO {DatabaseSetup.RuntimeRole};
            """);
    }

    /// <summary>
    /// Movements now carry reservations as well. The trigger keeps the balance and the reservation in step, and refuses
    /// a reservation on goods that are not for sale.
    /// </summary>
    public static void AddReservations(this MigrationBuilder migration) =>
        migration.Sql($"""
            CREATE OR REPLACE FUNCTION adastok.apply_movement() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = adastok, pg_temp AS $body$
            BEGIN
              IF NEW.reserved_delta > 0 AND NOT EXISTS (SELECT FROM adastok.locations l WHERE l.tenant_id = NEW.tenant_id AND l.id = NEW.location_id AND l.kind = 'sellable')
              THEN RAISE EXCEPTION 'Only goods for sale can be reserved' USING ERRCODE = '55000'; END IF;
              UPDATE adastok.balances SET on_hand = on_hand + NEW.delta, reserved = reserved + NEW.reserved_delta, version = version + 1
              WHERE tenant_id = NEW.tenant_id AND sku_id = NEW.sku_id AND location_id = NEW.location_id
              RETURNING on_hand, reserved, version INTO NEW.balance_after, NEW.reserved_after, NEW.balance_version;
              IF NOT FOUND THEN RAISE EXCEPTION 'Lock the position before moving stock' USING ERRCODE = '55000'; END IF;
              IF NEW.hold_id IS NOT NULL THEN
                UPDATE adastok.holds SET remaining = remaining + NEW.reserved_delta
                WHERE tenant_id = NEW.tenant_id AND id = NEW.hold_id AND sku_id = NEW.sku_id AND location_id = NEW.location_id;
                IF NOT FOUND THEN RAISE EXCEPTION 'The reservation is for another item or place' USING ERRCODE = '55000'; END IF;
              END IF;
              RETURN NEW;
            END $body$;

            DROP FUNCTION adastok.lock_positions(uuid[], uuid[]);
            CREATE FUNCTION adastok.lock_positions(skus uuid[], locations uuid[])
            RETURNS TABLE (sku_id uuid, location_id uuid, on_hand numeric, reserved numeric, version bigint)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = adastok, pg_temp AS $body$
            #variable_conflict use_column
            BEGIN
              INSERT INTO adastok.balances (tenant_id, sku_id, location_id, on_hand, reserved, version)
              SELECT nullif(current_setting('adastok.tenant_id', true), '')::uuid, p.s, p.l, 0, 0, 0 FROM unnest(skus, locations) AS p(s, l) ORDER BY p.s, p.l
              ON CONFLICT DO NOTHING;
              RETURN QUERY SELECT b.sku_id, b.location_id, b.on_hand, b.reserved, b.version FROM adastok.balances b
                WHERE (b.sku_id, b.location_id) IN (SELECT * FROM unnest(skus, locations)) ORDER BY b.sku_id, b.location_id FOR UPDATE;
            END $body$;

            -- The clock needs to know which businesses have something to release. It learns their IDs and nothing else.
            CREATE POLICY open_for_the_clock ON adastok.holds FOR SELECT TO CURRENT_USER USING (remaining > 0);
            CREATE FUNCTION adastok.businesses_with_expired_holds(moment timestamptz) RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = adastok, pg_temp AS $body$
              SELECT DISTINCT tenant_id FROM adastok.holds WHERE remaining > 0 AND expires_at <= moment;
            $body$;
            REVOKE EXECUTE ON FUNCTION adastok.lock_positions(uuid[], uuid[]), adastok.businesses_with_expired_holds(timestamptz) FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION adastok.lock_positions(uuid[], uuid[]), adastok.businesses_with_expired_holds(timestamptz) TO {DatabaseSetup.RuntimeRole};

            DROP VIEW adastok.ledger_mismatches;
            CREATE VIEW adastok.ledger_mismatches WITH (security_invoker = true) AS
            WITH history AS (
              SELECT tenant_id, sku_id, location_id, sum(delta) AS moved, sum(reserved_delta) AS held, max(balance_version) AS last_version, count(*) AS events
              FROM adastok.movements GROUP BY tenant_id, sku_id, location_id
            ), steps AS (
              SELECT tenant_id, sku_id, location_id, bool_or(balance_after <> moved OR reserved_after <> held) AS broken FROM (
                SELECT tenant_id, sku_id, location_id, balance_after, reserved_after, sum(delta) OVER position_history AS moved, sum(reserved_delta) OVER position_history AS held
                FROM adastok.movements WINDOW position_history AS (PARTITION BY tenant_id, sku_id, location_id ORDER BY balance_version)) s GROUP BY tenant_id, sku_id, location_id
            ), promised AS (
              SELECT tenant_id, sku_id, location_id, sum(remaining) AS remaining FROM adastok.holds GROUP BY tenant_id, sku_id, location_id
            )
            SELECT tenant_id, 'balance' AS kind, sku_id, NULL::uuid AS document_id
            FROM adastok.balances b FULL JOIN history h USING (tenant_id, sku_id, location_id) LEFT JOIN steps s USING (tenant_id, sku_id, location_id) LEFT JOIN promised p USING (tenant_id, sku_id, location_id)
            WHERE b.version IS NULL OR b.on_hand <> coalesce(h.moved, 0) OR b.reserved <> coalesce(h.held, 0) OR b.reserved <> coalesce(p.remaining, 0)
               OR b.version <> coalesce(h.last_version, 0) OR b.version <> coalesce(h.events, 0) OR s.broken
            UNION ALL
            -- Two reservations can be wrong while their total is right, so each one is checked against its own movements.
            SELECT h.tenant_id, 'hold', h.sku_id, h.document_id
            FROM adastok.holds h LEFT JOIN (SELECT tenant_id, hold_id, sum(reserved_delta) AS held FROM adastok.movements WHERE hold_id IS NOT NULL GROUP BY tenant_id, hold_id) m ON m.tenant_id = h.tenant_id AND m.hold_id = h.id
            WHERE h.remaining <> coalesce(m.held, 0);
            GRANT SELECT ON adastok.ledger_mismatches TO {DatabaseSetup.RuntimeRole};
            """);

    /// <summary>
    /// Marks the shelf every site already has as its main one, gives each site a quarantine place, and tells earlier
    /// counts and drafts where they happened. The owner lifts the row policy only inside this migration.
    /// </summary>
    public static void AddPlaces(this MigrationBuilder migration)
    {
        string[] tables = ["locations", "branches", "stock_counts", "documents"];
        foreach (var table in tables) migration.Sql($"ALTER TABLE adastok.{table} NO FORCE ROW LEVEL SECURITY;");
        migration.Sql("""
            UPDATE adastok.locations SET is_main = true, active = true WHERE kind = 'sellable';
            INSERT INTO adastok.locations (tenant_id, id, site_id, code, kind, is_main, active) SELECT tenant_id, gen_random_uuid(), id, 'CHECK', 'quarantine', false, true FROM adastok.branches;
            UPDATE adastok.stock_counts c SET location_id = l.id FROM adastok.locations l WHERE l.tenant_id = c.tenant_id AND l.site_id = c.site_id AND l.is_main;
            ALTER TABLE adastok.documents DISABLE TRIGGER finished_document;
            UPDATE adastok.documents d SET place_id = l.id FROM adastok.locations l WHERE l.tenant_id = d.tenant_id AND l.site_id = d.site_id AND l.is_main;
            ALTER TABLE adastok.documents ENABLE TRIGGER finished_document;
            """);
        foreach (var table in tables) migration.Sql($"ALTER TABLE adastok.{table} FORCE ROW LEVEL SECURITY;");
        migration.Sql($"GRANT UPDATE (name, active) ON adastok.locations TO {DatabaseSetup.RuntimeRole};");
        migration.CheckMovesInPairs("'move', 'rehold', 'restock'");
        migration.Sql($"""
            ALTER VIEW adastok.ledger_mismatches RENAME TO position_mismatches;
            CREATE VIEW adastok.ledger_mismatches WITH (security_invoker = true) AS
            SELECT tenant_id, kind, sku_id, document_id FROM adastok.position_mismatches UNION ALL SELECT tenant_id, 'pair', sku_id, document_id FROM adastok.uneven_moves;
            GRANT SELECT ON adastok.ledger_mismatches TO {DatabaseSetup.RuntimeRole};
            """);
    }

    /// <summary>
    /// Work that visits every business needs to know which ones there are. This hands out their IDs and nothing else, and
    /// each visit is then bound to one of them.
    /// </summary>
    public static void AddBusinessList(this MigrationBuilder migration) =>
        migration.Sql($"""
            CREATE POLICY open_for_the_clock ON adastok.businesses FOR SELECT TO CURRENT_USER USING (true);
            CREATE FUNCTION adastok.business_ids() RETURNS SETOF uuid LANGUAGE sql STABLE SECURITY DEFINER SET search_path = adastok, pg_temp AS $body$
              SELECT tenant_id FROM adastok.businesses WHERE status <> 'closed' ORDER BY tenant_id;
            $body$;
            REVOKE EXECUTE ON FUNCTION adastok.business_ids() FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION adastok.business_ids() TO {DatabaseSetup.RuntimeRole};
            """);

    /// <summary>A move takes from one place exactly what it adds to another. This finds one that did not.</summary>
    public static void CheckMovesInPairs(this MigrationBuilder migration, string kinds) =>
        migration.Sql($"""
            CREATE OR REPLACE VIEW adastok.uneven_moves WITH (security_invoker = true) AS
            SELECT m.tenant_id, m.sku_id, p.document_id FROM adastok.movements m
            JOIN adastok.postings p ON p.tenant_id = m.tenant_id AND p.id = m.posting_id JOIN adastok.documents d ON d.tenant_id = p.tenant_id AND d.id = p.document_id
            WHERE d.kind IN ({kinds}) GROUP BY m.tenant_id, m.posting_id, m.sku_id, p.document_id HAVING sum(m.delta) <> 0 OR sum(m.reserved_delta) <> 0;
            GRANT SELECT ON adastok.uneven_moves TO {DatabaseSetup.RuntimeRole};
            """);

    /// <summary>A saved or discarded document never changes again. A mistake is cancelled with a new document.</summary>
    public static void FreezeFinishedDocuments(this MigrationBuilder migration) =>
        migration.Sql("""
            CREATE FUNCTION adastok.keep_finished_document() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
              IF OLD.state <> 'draft' THEN RAISE EXCEPTION 'Document % is finished', OLD.number USING ERRCODE = '55000'; END IF;
              RETURN NEW;
            END $body$;
            CREATE TRIGGER finished_document BEFORE UPDATE ON adastok.documents FOR EACH ROW EXECUTE FUNCTION adastok.keep_finished_document();
            CREATE FUNCTION adastok.keep_finished_lines() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
              IF NOT EXISTS (SELECT FROM adastok.documents d WHERE d.tenant_id = NEW.tenant_id AND d.id = NEW.document_id AND d.state = 'draft')
              THEN RAISE EXCEPTION 'The document of this line is finished' USING ERRCODE = '55000'; END IF;
              RETURN NEW;
            END $body$;
            CREATE TRIGGER finished_lines BEFORE INSERT OR UPDATE ON adastok.document_lines FOR EACH ROW EXECUTE FUNCTION adastok.keep_finished_lines();
            """);

    /// <summary>Gives sites created before this version their sellable location.</summary>
    public static void AddMissingLocations(this MigrationBuilder migration) =>
        migration.Sql("""
            ALTER TABLE adastok.branches NO FORCE ROW LEVEL SECURITY;
            INSERT INTO adastok.locations (tenant_id, id, site_id, code, kind) SELECT tenant_id, gen_random_uuid(), id, 'MAIN', 'sellable' FROM adastok.branches;
            ALTER TABLE adastok.branches FORCE ROW LEVEL SECURITY;
            """);
}
