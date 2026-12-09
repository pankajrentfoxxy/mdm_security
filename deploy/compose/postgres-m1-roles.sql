-- Run once as a superuser on a database created before M1 (fresh databases get this from postgres-init.sql):
--   docker exec -i rdc-dev-postgres-1 psql -U postgres -d rdc < deploy/compose/postgres-m1-roles.sql
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_platform') THEN
        CREATE ROLE rdc_platform NOLOGIN BYPASSRLS;
    END IF;
END $$;
GRANT rdc_platform TO rdc_owner;
ALTER ROLE rdc_app NOBYPASSRLS NOSUPERUSER;
