namespace Rdc.Api.Migrations;

/// <summary>
/// M1 multi-tenancy (ADR-0015), the parts EF cannot express. Runs as the schema owner.
/// Order matters: data fixes run before row-level security is switched on (FORCE applies to the owner too).
/// </summary>
internal static class TenancyProtections
{
    public const string PlatformTenantId = "00000000-0000-4000-8000-000000000001";
    public const string RentFoxxyTenantId = "0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b01";

    /// <summary>Every tenant-owned table (the architecture test checks this list against the model). Add a new one to its phase's list.</summary>
    public static string[] TenantTables => [.. M1Tables, .. M2Tables, .. M3Tables, .. T1Tables, .. WipeTables, .. WipePermitTables];

    /// <summary>Tracking (ADR-0025): Lost mode, software inventory, alert delivery.</summary>
    public static readonly string[] T1Tables = ["lost_modes", "location_samples", "installed_software", "alert_channels", "alert_deliveries"];

    /// <summary>Remote wipe (ADR-0026).</summary>
    public static readonly string[] WipeTables = ["wipes"];

    /// <summary>Allow wipe per laptop (ADR-0026). Its own list: the RemoteWipe migration runs before this table exists.</summary>
    public static readonly string[] WipePermitTables = ["wipe_permits"];

    /// <summary>Two people other than the requester, also when the application is wrong. A wipe can never be filed as a lesser command.</summary>
    public const string WipeNeedsTwoApprovers = """
        CREATE OR REPLACE FUNCTION rdc_wipe_needs_two_approvers() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF NEW.type LIKE 'wipe%' AND NEW.sensitivity <> 'destructive' THEN
                RAISE EXCEPTION 'wipe % must be destructive', NEW.id USING ERRCODE = 'check_violation';
            END IF;
            IF NEW.sensitivity = 'destructive' AND NEW.state IN ('approved', 'queued', 'delivered', 'executed')
               AND (SELECT count(DISTINCT approver_id) FROM approvals WHERE command_id = NEW.id AND decision = 'approved' AND approver_id <> NEW.requested_by) < 2 THEN
                RAISE EXCEPTION 'command % needs two approvers', NEW.id USING ERRCODE = 'check_violation';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER trg_commands_wipe_two_approvers BEFORE INSERT OR UPDATE ON commands
            FOR EACH ROW WHEN (NEW.sensitivity = 'destructive' OR NEW.type LIKE 'wipe%') EXECUTE FUNCTION rdc_wipe_needs_two_approvers();
        """;

    /// <summary>M3 (ADR-0022): Vendor Lock and escrow.</summary>
    public static readonly string[] M3Tables = ["vendor_locks", "unlock_codes", "escrowed_secrets"];

    /// <summary>M2: protected by <see cref="Protect"/> in the M2 migration.</summary>
    public static readonly string[] M2Tables = ["component_baselines"];

    /// <summary>Frozen: the M1 migration protects exactly these (it runs before later tables exist).</summary>
    public static readonly string[] M1Tables =
    [
        "approvals", "assignments", "audit_events", "break_glass_activations", "command_transitions", "commands", "customers", "decommission_records",
        "devices", "enrollment_tokens", "enrollments", "erp_event_inbox", "erp_event_outbox", "erp_reconciliation_mismatches", "erp_reconciliation_runs",
        "hardware_revisions", "heartbeats", "idempotency_records", "inventory_snapshots", "local_credentials", "notice_templates", "notices",
        "outbox_messages", "policies", "recovery_case_notes", "recovery_cases", "rental_contracts", "role_assignments", "security_events", "users",
    ];

    public const string Preconditions = """
        DO $$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_platform') THEN
                RAISE EXCEPTION 'Role rdc_platform is missing. Run deploy/compose/postgres-m1-roles.sql as a superuser first (ADR-0015).';
            END IF;
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app' AND (rolbypassrls OR rolsuper)) THEN
                RAISE EXCEPTION 'rdc_app must not be SUPERUSER or BYPASSRLS (ADR-0015).';
            END IF;
        END $$;

        -- Role model M1 (ADR-0017): Platform Admin was the tenant-level admin, IT Support becomes Technician.
        UPDATE role_assignments SET role = 'tenant_admin' WHERE role = 'platform_admin';
        UPDATE role_assignments SET role = 'technician' WHERE role = 'it_support';
        UPDATE break_glass_activations
           SET roles = array_to_string(ARRAY(SELECT CASE r WHEN 'platform_admin' THEN 'tenant_admin' WHEN 'it_support' THEN 'technician' ELSE r END
                                              FROM unnest(string_to_array(roles, ',')) AS r), ',');
        """;

    public static string Up => $$"""
        INSERT INTO tenants (id, slug, legal_name, display_name, kyc_status, plan, device_quota, feature_flags, region, branding, status, is_platform, created_at)
        VALUES ('{{PlatformTenantId}}', 'platform', 'Device Secure (platform operator)', 'Device Secure', 'verified', 'recover', 0, '{}', 'in-central', '{}', 'active', true, now()),
               ('{{RentFoxxyTenantId}}', 'rentfoxxy', 'RentFoxxy', 'RentFoxxy', 'verified', 'recover', 100000, '{}', 'in-central', '{}', 'active', false, now());

        DO $$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['{{string.Join("','", M1Tables)}}'] LOOP
                -- Back-fill is the column default (every pre-M1 row is RentFoxxy's); new rows must name their tenant.
                EXECUTE format('ALTER TABLE %I ALTER COLUMN tenant_id DROP DEFAULT', t);
                EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY (tenant_id) REFERENCES tenants(id)', t, 'fk_' || t || '_tenants_tenant_id');
                EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY', t);
                EXECUTE format('ALTER TABLE %I FORCE ROW LEVEL SECURITY', t);
                EXECUTE format($p$CREATE POLICY tenant_isolation ON %I
                    USING (tenant_id = NULLIF(current_setting('rdc.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('rdc.tenant_id', true), '')::uuid)$p$, t);
            END LOOP;
        END $$;

        -- Partitions are reachable only through the RLS-protected parent.
        DO $$
        DECLARE p text;
        BEGIN
            FOR p IN SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class pc ON pc.oid = i.inhparent
                     WHERE pc.relname = 'heartbeats' LOOP
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN
                    EXECUTE format('REVOKE ALL ON %I FROM rdc_app', p);
                END IF;
            END LOOP;
        END $$;

        -- The only cross-tenant read path: SECURITY DEFINER functions owned by rdc_platform (NOLOGIN, BYPASSRLS).
        -- The API audits every call (platform.*_viewed). They return aggregates, never tenant rows.
        CREATE FUNCTION rdc_platform_device_counts() RETURNS TABLE (tenant_id uuid, devices bigint)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = public AS $f$
            SELECT d.tenant_id, count(*) FROM devices d WHERE d.lifecycle_state <> 'decommissioned' GROUP BY d.tenant_id
        $f$;
        CREATE FUNCTION rdc_platform_serial_conflicts() RETURNS TABLE (serial_number text, tenant_count integer, tenant_ids uuid[])
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = public AS $f$
            SELECT d.serial_number, count(DISTINCT d.tenant_id)::integer, array_agg(DISTINCT d.tenant_id)
            FROM devices d WHERE d.lifecycle_state <> 'decommissioned'
            GROUP BY d.serial_number HAVING count(DISTINCT d.tenant_id) > 1
        $f$;
        GRANT USAGE ON SCHEMA public TO rdc_platform;
        GRANT SELECT ON devices TO rdc_platform;
        GRANT CREATE ON SCHEMA public TO rdc_platform; -- needed only to take ownership; revoked right after
        ALTER FUNCTION rdc_platform_device_counts() OWNER TO rdc_platform;
        ALTER FUNCTION rdc_platform_serial_conflicts() OWNER TO rdc_platform;
        REVOKE CREATE ON SCHEMA public FROM rdc_platform;
        REVOKE EXECUTE ON FUNCTION rdc_platform_device_counts(), rdc_platform_serial_conflicts() FROM PUBLIC;

        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN
                GRANT SELECT, INSERT, UPDATE ON tenants, identity_providers, local_credentials, support_grants TO rdc_app;
                GRANT EXECUTE ON FUNCTION rdc_platform_device_counts(), rdc_platform_serial_conflicts() TO rdc_app;
            END IF;
        END $$;
        """;

    public static string Down => $$"""
        DROP FUNCTION IF EXISTS rdc_platform_device_counts();
        DROP FUNCTION IF EXISTS rdc_platform_serial_conflicts();
        DO $$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['{{string.Join("','", M1Tables)}}'] LOOP
                EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON %I', t);
                EXECUTE format('ALTER TABLE %I NO FORCE ROW LEVEL SECURITY', t);
                EXECUTE format('ALTER TABLE %I DISABLE ROW LEVEL SECURITY', t);
                EXECUTE format('ALTER TABLE %I DROP CONSTRAINT IF EXISTS %I', t, 'fk_' || t || '_tenants_tenant_id');
            END LOOP;
        END $$;
        """;

    /// <summary>Tenant FK, forced RLS and app grants for a table created after M1.</summary>
    public static string Protect(string t) => $$"""
        ALTER TABLE {{t}} ADD CONSTRAINT fk_{{t}}_tenants_tenant_id FOREIGN KEY (tenant_id) REFERENCES tenants(id);
        ALTER TABLE {{t}} ENABLE ROW LEVEL SECURITY;
        ALTER TABLE {{t}} FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_isolation ON {{t}}
            USING (tenant_id = NULLIF(current_setting('rdc.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rdc.tenant_id', true), '')::uuid);
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN GRANT SELECT, INSERT, UPDATE, DELETE ON {{t}} TO rdc_app; END IF;
        END $$;
        """;
}
