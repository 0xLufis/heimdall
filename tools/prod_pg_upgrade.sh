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
tables_before="$(docker exec "$old" psql -U "$DB_USER" -d "${POSTGRES_DB:-heimdall_db}" -Atc \
    "select count(*) from information_schema.tables where table_schema not in ('pg_catalog','information_schema')")"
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
for _ in $(seq 1 90); do
    docker exec "$container" pg_isready -U "$DB_USER" >/dev/null 2>&1 && break
    sleep 1
done
docker exec -i "$container" psql -U "$DB_USER" -d postgres -v ON_ERROR_STOP=0 -q <"$dump" >"${dump%.sql}.restore.log" 2>&1 || true
tables_after="$(docker exec "$container" psql -U "$DB_USER" -d "${POSTGRES_DB:-heimdall_db}" -Atc \
    "select count(*) from information_schema.tables where table_schema not in ('pg_catalog','information_schema')")"
if [ "$tables_after" != "$tables_before" ]; then
    die "restore incomplete: ${tables_before} tables before, ${tables_after} after (see ${dump%.sql}.restore.log; old data kept in ${backup_volume})"
fi

log "PostgreSQL ${current_major} -> ${new_major} done (${tables_after} tables). Old data: volume ${backup_volume}, dump ${dump}."
log "Start the stack with 'just prod-up'; remove ${backup_volume} once the application is verified."
