#!/usr/bin/env bash
# Upgrade the production PostgreSQL data volume from an older major version (16) to the one
# docker-compose.prod.yml now runs (18). A data directory initialised by another major version
# does not start, so this dumps the old cluster with its own server version, keeps a copy of the
# old volume, initialises an empty cluster with the new image and restores the dump into it.
#
#   just prod-pg-upgrade            # compose project from COMPOSE_PROJECT_NAME / the directory name
#
# Needs the same environment as `just prod-up` (POSTGRES_* and the required HEIMDALL_* keys, so the
# compose file interpolates). The application services are stopped while it runs.
set -euo pipefail

COMPOSE=(docker compose -f docker-compose.prod.yml)
SERVICE=postgres
VOLUME_KEY=heimdall_prod_pgdata
OLD_MAJOR="${OLD_PG_MAJOR:-16}"
BACKUP_DIR="${PG_UPGRADE_BACKUP_DIR:-./backups}"
DB_USER="${POSTGRES_USER:-heimdall_admin}"
DB_NAME="${POSTGRES_DB:-heimdall_db}"

log() { printf '>> %s\n' "$*"; }
die() {
    printf 'prod-pg-upgrade: %s\n' "$*" >&2
    exit 1
}

project="$("${COMPOSE[@]}" config --format json | python3 -c 'import json,sys; print(json.load(sys.stdin)["name"])')"
new_image="$("${COMPOSE[@]}" config --format json | python3 -c 'import json,sys; print(json.load(sys.stdin)["services"]["postgres"]["image"])')"
new_major="$(printf '%s' "$new_image" | sed -E 's/^postgres:([0-9]+).*/\1/')"
volume="$(docker volume ls -q --filter "label=com.docker.compose.project=${project}" --filter "label=com.docker.compose.volume=${VOLUME_KEY}")"
[ -n "$volume" ] || die "no volume ${VOLUME_KEY} for compose project ${project} (nothing to upgrade: a new install starts on ${new_image})"

current_major="$(docker run --rm -v "${volume}:/data:ro" alpine:3.20 sh -c 'cat /data/PG_VERSION 2>/dev/null || true')"
[ -n "$current_major" ] || die "volume ${volume} holds no PostgreSQL data directory"
if [ "$current_major" = "$new_major" ]; then
    log "volume ${volume} is already PostgreSQL ${new_major}; nothing to do"
    exit 0
fi
[ "$current_major" = "$OLD_MAJOR" ] || die "volume ${volume} is PostgreSQL ${current_major}; set OLD_PG_MAJOR=${current_major} to upgrade from it"

stamp="$(date +%Y%m%d-%H%M%S)"
mkdir -p "$BACKUP_DIR"
dump="${BACKUP_DIR}/heimdall-pg${current_major}-${stamp}.sql"
backup_volume="${volume}_pg${current_major}_${stamp}"

log "stopping the production stack (project ${project})"
"${COMPOSE[@]}" down

log "dumping PostgreSQL ${current_major} from ${volume} to ${dump}"
old="pg-upgrade-old-${stamp}"
docker run -d --name "$old" -v "${volume}:/var/lib/postgresql/data" -e PGDATA=/var/lib/postgresql/data \
    -e POSTGRES_PASSWORD=unused "postgres:${current_major}-alpine" >/dev/null
trap 'docker rm -f "$old" >/dev/null 2>&1 || true' EXIT
for _ in $(seq 1 60); do
    docker exec "$old" pg_isready -U "$DB_USER" >/dev/null 2>&1 && break
    sleep 1
done
docker exec "$old" pg_dumpall -U "$DB_USER" --clean --if-exists >"$dump"
tables_before="$(docker exec "$old" psql -U "$DB_USER" -d "$DB_NAME" -Atc \
    "select count(*) from information_schema.tables where table_schema not in ('pg_catalog','information_schema')")"
# Exact row counts of the largest tables, compared after the restore: a table whose data failed to load still
# counts as a table above.
largest="$(printf '%s \\gexec\n' "select format('select %L, %L, count(*) from %I.%I', n.nspname, c.relname, n.nspname, c.relname)
    from pg_class c join pg_namespace n on n.oid = c.relnamespace
    where c.relkind = 'r' and n.nspname not in ('pg_catalog', 'information_schema')
    order by pg_total_relation_size(c.oid) desc limit ${PG_UPGRADE_COMPARE_TABLES:-10}" |
    docker exec -i "$old" psql -U "$DB_USER" -d "$DB_NAME" -At -F '|' -v ON_ERROR_STOP=1)"
docker rm -f "$old" >/dev/null
trap - EXIT
[ -s "$dump" ] || die "the dump is empty; the old volume is untouched"

log "keeping a copy of the old data directory in volume ${backup_volume}"
docker volume create "$backup_volume" >/dev/null
docker run --rm -v "${volume}:/from:ro" -v "${backup_volume}:/to" alpine:3.20 sh -c 'cp -a /from/. /to/'

log "emptying ${volume} for a fresh PostgreSQL ${new_major} cluster"
docker run --rm -v "${volume}:/data" alpine:3.20 sh -c 'find /data -mindepth 1 -delete'

log "starting ${new_image} and restoring the dump"
"${COMPOSE[@]}" up -d "$SERVICE"
container="$("${COMPOSE[@]}" ps -q "$SERVICE")"
# Over TCP: during its first start the container runs init scripts on a socket-only server, then restarts.
for _ in $(seq 1 90); do
    docker exec "$container" pg_isready -h 127.0.0.1 -U "$DB_USER" >/dev/null 2>&1 && break
    sleep 1
done
restore_log="${dump%.sql}.restore.log"
docker exec -i "$container" psql -U "$DB_USER" -d postgres -v ON_ERROR_STOP=0 -q <"$dump" >"$restore_log" 2>&1 || true
kept="old data kept in ${backup_volume}, dump ${dump}"
# A --clean dump drops and re-creates every role, the one this session runs as included; the new cluster already
# has that role (POSTGRES_USER), so these two errors are expected. Any other ERROR is a failed statement.
unexpected="$(grep -E '(^|: )ERROR: ' "$restore_log" |
    grep -vF -e 'ERROR:  current user cannot be dropped' -e "ERROR:  role \"${DB_USER}\" already exists" || true)"
if [ -n "$unexpected" ]; then
    printf '%s\n' "$unexpected" >&2
    die "the restore reported the errors above (full log ${restore_log}; ${kept})"
fi
tables_after="$(docker exec "$container" psql -U "$DB_USER" -d "$DB_NAME" -Atc \
    "select count(*) from information_schema.tables where table_schema not in ('pg_catalog','information_schema')")"
if [ "$tables_after" != "$tables_before" ]; then
    die "restore incomplete: ${tables_before} tables before, ${tables_after} after (see ${restore_log}; ${kept})"
fi
while IFS='|' read -r schema table rows_before; do
    [ -n "$table" ] || continue
    rows_after="$(docker exec "$container" psql -U "$DB_USER" -d "$DB_NAME" -Atc "select count(*) from \"${schema}\".\"${table}\"" || echo missing)"
    [ "$rows_after" = "$rows_before" ] ||
        die "restore incomplete: ${schema}.${table} had ${rows_before} rows, now ${rows_after} (see ${restore_log}; ${kept})"
done <<<"$largest"

log "PostgreSQL ${current_major} -> ${new_major} done (${tables_after} tables; row counts of the largest match). Old data: volume ${backup_volume}, dump ${dump}."
log "Start the stack with 'just prod-up'; remove ${backup_volume} once the application is verified."
