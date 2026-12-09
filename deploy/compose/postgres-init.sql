-- Dev only. Two roles: rdc_owner owns the schema and runs migrations; rdc_app is what the API uses.
-- The app role gets INSERT/SELECT only on append-only tables (granted by the InitialSchema migration).
CREATE ROLE rdc_owner LOGIN PASSWORD 'rdc_owner_dev';
CREATE ROLE rdc_app LOGIN PASSWORD 'rdc_app_dev';
CREATE DATABASE rdc OWNER rdc_owner;
\connect rdc
ALTER SCHEMA public OWNER TO rdc_owner;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
