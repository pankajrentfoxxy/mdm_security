namespace Rdc.Api.Migrations;

/// <summary>
/// Database-level guarantees that EF cannot express. Applied by the InitialSchema migration, which runs as
/// the schema-owner role (rdc_owner). The application role (rdc_app) gets explicit, minimal grants.
/// Future migrations must grant on new tables explicitly: there are deliberately no default privileges,
/// so a new append-only table can never silently receive UPDATE/DELETE.
/// </summary>
internal static class DbProtections
{
    public const string HeartbeatsTable = """
        CREATE TABLE heartbeats (
            device_id uuid NOT NULL,
            received_at timestamptz NOT NULL,
            agent_version text NOT NULL,
            os_build text NOT NULL,
            uptime_s bigint NOT NULL,
            power text NOT NULL,
            battery_percent smallint NULL,
            network text NOT NULL,
            service_health text NOT NULL,
            policy_version_applied integer NULL,
            agent_clock timestamptz NULL,
            CONSTRAINT pk_heartbeats PRIMARY KEY (device_id, received_at)
        ) PARTITION BY RANGE (received_at);

        CREATE TABLE heartbeats_default PARTITION OF heartbeats DEFAULT;

        -- SECURITY DEFINER so the partition job can run as rdc_app without CREATE rights.
        CREATE OR REPLACE FUNCTION rdc_ensure_heartbeat_partition(month_start date) RETURNS void
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = public AS $$
        DECLARE
            m date := date_trunc('month', month_start)::date;
        BEGIN
            EXECUTE format('CREATE TABLE IF NOT EXISTS %I PARTITION OF heartbeats FOR VALUES FROM (%L) TO (%L)',
                'heartbeats_' || to_char(m, 'YYYY_MM'), m, (m + interval '1 month')::date);
        END $$;

        SELECT rdc_ensure_heartbeat_partition((date_trunc('month', now()) + make_interval(months => g))::date)
        FROM generate_series(0, 2) AS g;
        """;

    /// <summary>M3: the platform kill-switch log is append-only like the audit tables (applied by the M3VendorLock migration).</summary>
    public const string M3AppendOnly = """
        DO $$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['lock_kill_switch'] LOOP
                EXECUTE format('CREATE TRIGGER trg_%s_append_only BEFORE UPDATE OR DELETE ON %I FOR EACH ROW EXECUTE FUNCTION rdc_forbid_mutation()', t, t);
                EXECUTE format('CREATE TRIGGER trg_%s_no_truncate BEFORE TRUNCATE ON %I FOR EACH STATEMENT EXECUTE FUNCTION rdc_forbid_mutation()', t, t);
            END LOOP;
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN GRANT SELECT, INSERT ON lock_kill_switch TO rdc_app; END IF;
        END $$;
        """;

    public const string Up = """
        -- 1. Append-only tables: any UPDATE, DELETE or TRUNCATE raises, whatever the role.
        CREATE OR REPLACE FUNCTION rdc_forbid_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            RAISE EXCEPTION 'table % is append-only: % is forbidden', TG_TABLE_NAME, TG_OP
                USING ERRCODE = 'insufficient_privilege';
        END $$;

        DO $$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['audit_events', 'command_transitions', 'approvals', 'recovery_case_notes'] LOOP
                EXECUTE format('CREATE TRIGGER trg_%s_append_only BEFORE UPDATE OR DELETE ON %I FOR EACH ROW EXECUTE FUNCTION rdc_forbid_mutation()', t, t);
                EXECUTE format('CREATE TRIGGER trg_%s_no_truncate BEFORE TRUNCATE ON %I FOR EACH STATEMENT EXECUTE FUNCTION rdc_forbid_mutation()', t, t);
            END LOOP;
        END $$;

        -- 2. Separation of duties at DB level: an approver can never be the command's requester.
        CREATE OR REPLACE FUNCTION rdc_approvals_no_self_approval() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE requester uuid;
        BEGIN
            SELECT requested_by INTO requester FROM commands WHERE id = NEW.command_id;
            IF NOT FOUND THEN
                RAISE EXCEPTION 'approval references unknown command %', NEW.command_id USING ERRCODE = 'foreign_key_violation';
            END IF;
            IF requester = NEW.approver_id THEN
                RAISE EXCEPTION 'self_approval: % requested command %', NEW.approver_id, NEW.command_id USING ERRCODE = 'check_violation';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER trg_approvals_no_self_approval BEFORE INSERT ON approvals
            FOR EACH ROW EXECUTE FUNCTION rdc_approvals_no_self_approval();

        -- 3. A terminal command never changes again, and commands are never deleted (they are evidence).
        CREATE OR REPLACE FUNCTION rdc_commands_guard() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF TG_OP = 'DELETE' THEN
                RAISE EXCEPTION 'commands are never deleted' USING ERRCODE = 'insufficient_privilege';
            END IF;
            IF OLD.state IN ('executed', 'failed', 'expired', 'rejected', 'cancelled') THEN
                RAISE EXCEPTION 'command % is terminal (%)', OLD.id, OLD.state USING ERRCODE = 'check_violation';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER trg_commands_guard BEFORE UPDATE OR DELETE ON commands
            FOR EACH ROW EXECUTE FUNCTION rdc_commands_guard();

        -- 4. Least-privilege grants for the application role (created by deploy/compose/postgres-init.sql).
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN
                GRANT USAGE ON SCHEMA public TO rdc_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO rdc_app;
                REVOKE UPDATE, DELETE, TRUNCATE ON audit_events, command_transitions, approvals, recovery_case_notes FROM rdc_app;
                REVOKE DELETE, TRUNCATE ON commands FROM rdc_app;
                REVOKE ALL ON "__EFMigrationsHistory" FROM rdc_app;
                GRANT EXECUTE ON FUNCTION rdc_ensure_heartbeat_partition(date) TO rdc_app;
            END IF;
        END $$;
        """;

    public const string Down = """
        DROP FUNCTION IF EXISTS rdc_forbid_mutation() CASCADE;
        DROP FUNCTION IF EXISTS rdc_approvals_no_self_approval() CASCADE;
        DROP FUNCTION IF EXISTS rdc_commands_guard() CASCADE;
        DROP FUNCTION IF EXISTS rdc_ensure_heartbeat_partition(date) CASCADE;
        """;
}
