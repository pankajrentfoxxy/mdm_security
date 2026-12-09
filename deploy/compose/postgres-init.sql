-- Dev only. Two roles: rdc_owner owns the schema and runs migrations; rdc_app is what the API uses.
-- The app role gets INSERT/SELECT only on append-only tables (granted by the InitialSchema migration).
CREATE ROLE rdc_owner LOGIN PASSWORD 'rdc_owner_dev';
CREATE ROLE rdc_app LOGIN PASSWORD 'rdc_app_dev';
CREATE DATABASE rdc OWNER rdc_owner;
\connect rdc
ALTER SCHEMA public OWNER TO rdc_owner;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;

-- M1 (ADR-0015): the operator's cross-tenant read role. NOLOGIN; it only owns audited SECURITY DEFINER functions.
-- rdc_app stays NOSUPERUSER NOBYPASSRLS: tenant tables are FORCE row-level secured.
CREATE ROLE rdc_platform NOLOGIN BYPASSRLS;
GRANT rdc_platform TO rdc_owner;
