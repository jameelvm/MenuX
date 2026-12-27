#!/bin/sh
# Role of the Tenant Deletion Monitor (D8-7, doc 09 §4.2): read-only, NO BYPASSRLS, sees only businesses with a deletion.
# Runs on first start. For an existing volume, once before the migrations (repeating it does no harm):
#   docker compose up -d postgres && docker compose exec postgres sh /docker-entrypoint-initdb.d/02-monitor-role.sh
set -eu
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<SQL
DO \$\$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'menux_monitor') THEN CREATE ROLE menux_monitor; END IF;
END \$\$;
ALTER ROLE menux_monitor LOGIN NOBYPASSRLS PASSWORD '${MENUX_MONITOR_PASSWORD}';
GRANT CONNECT ON DATABASE "$POSTGRES_DB" TO menux_monitor;
SQL
