#!/bin/sh
# First start only. Same roles as dev (ADR-0015): rdc_owner migrates, rdc_app is NOSUPERUSER NOBYPASSRLS, rdc_platform owns the
# audited cross-tenant functions. Passwords come from the server's .env, never from the repo.
set -e
psql -v ON_ERROR_STOP=1 -U postgres <<SQL
CREATE ROLE rdc_owner LOGIN PASSWORD '${RDC_OWNER_PASSWORD}';
CREATE ROLE rdc_app LOGIN PASSWORD '${RDC_APP_PASSWORD}' NOSUPERUSER NOBYPASSRLS;
CREATE DATABASE rdc OWNER rdc_owner;
\connect rdc
ALTER SCHEMA public OWNER TO rdc_owner;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
CREATE ROLE rdc_platform NOLOGIN BYPASSRLS;
GRANT rdc_platform TO rdc_owner;
SQL
