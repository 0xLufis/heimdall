#!/usr/bin/env bash
# The web server's own database role in the production stack: `nuxt_frontend`, with read and write access to the
# tables of the `auth` schema (Better-Auth, Drizzle) and nothing else. It replaces the superuser the web server used
# to connect as.
#
# Idempotent: creates the role or sets its password, and grants again. It runs
#   - as an init script on a new data volume (mounted into /docker-entrypoint-initdb.d by docker-compose.prod.yml);
#   - through `just prod-frontend-db-role` on an existing volume, where init scripts never run, and after every
#     Drizzle migration: tables a migration moves into `auth` from another schema get no default privileges.
#
# Needs POSTGRES_USER, POSTGRES_DB and NUXT_FRONTEND_PASSWORD (the postgres service's environment).
set -eo pipefail

: "${NUXT_FRONTEND_PASSWORD:?set NUXT_FRONTEND_PASSWORD (password of the nuxt_frontend role)}"

# The password goes in as a psql variable (:'password'), so no character in it can change the statement.
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
    -v password="$NUXT_FRONTEND_PASSWORD" -v database="$POSTGRES_DB" <<'EOSQL'
SELECT format('CREATE ROLE nuxt_frontend WITH LOGIN PASSWORD %L', :'password')
WHERE NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'nuxt_frontend') \gexec
ALTER ROLE nuxt_frontend WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD :'password';

GRANT CONNECT ON DATABASE :"database" TO nuxt_frontend;
CREATE SCHEMA IF NOT EXISTS auth;
GRANT USAGE ON SCHEMA auth TO nuxt_frontend;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA auth TO nuxt_frontend;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA auth TO nuxt_frontend;
-- Tables the migrating role (this script's POSTGRES_USER) creates in auth later.
ALTER DEFAULT PRIVILEGES IN SCHEMA auth GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO nuxt_frontend;
ALTER DEFAULT PRIVILEGES IN SCHEMA auth GRANT USAGE, SELECT ON SEQUENCES TO nuxt_frontend;
EOSQL
