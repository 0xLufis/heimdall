#!/usr/bin/env python3
"""
Rebuild the DEV database from scratch: `just db-rebuild [none|enterprise|demo]`.

    1. Refuses unless the target database is the dev one (heimdall_dev_db) and the backend and frontend dev
       services are stopped (their PID files, tools/devproc.py, as `just stop` / `just start` use them).
    2. Writes a `pg_dump -Fc` backup to .backups/ (git-ignored) unless SKIP_BACKUP=1.
    3. Drops and recreates heimdall_dev_db (WITH (FORCE): open connections are closed).
    4. Runs infra/database/init/01-init-roles.sh (roles, schemas, grants), then the EF Core and Drizzle auth
       migrations (tools/dev_setup.py's run_migrations).
    5. Seeds DATASET through the existing recipes: none (schema only), enterprise (`just db-seed`) or demo
       (`just demo-seed`).

Dev values are the defaults; the variables below point it at another container (used to test this script
against a throwaway postgres:18, never needed for the dev database):

    HEIMDALL_PG_CONTAINER   postgres container                       (postgres_heimdall)
    HEIMDALL_PG_HOST        host the migrations connect to           (127.0.0.1)
    HEIMDALL_PG_PORT        published port of that container         (5432)
    HEIMDALL_PID_DIR        PID files of the dev services            (/tmp/heimdall_dev_pids)
    POSTGRES_USER           superuser inside the container           (infra/database/secrets/pg_user.txt, else postgres)
    SKIP_BACKUP=1           no backup before the drop
"""

import datetime
import os
import subprocess
import sys

ROOT_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from dev_setup import run_migrations  # noqa: E402

DEV_DB = "heimdall_dev_db"
DATASETS = ("none", "enterprise", "demo")


def fail(message):
    print(f"✗ db-rebuild: {message}", file=sys.stderr)
    sys.exit(1)


def superuser():
    user = os.environ.get("POSTGRES_USER")
    if user:
        return user
    try:
        with open(os.path.join(ROOT_DIR, "infra", "database", "secrets", "pg_user.txt")) as f:
            return f.read().strip() or "postgres"
    except OSError:
        return "postgres"


def container_running(name):
    res = subprocess.run(["docker", "ps", "--filter", f"name=^{name}$", "--format", "{{.Names}}"],
                         capture_output=True, text=True)
    return res.returncode == 0 and name in res.stdout.split()


def psql(container, user, sql, database="postgres", capture=False):
    return subprocess.run(
        ["docker", "exec", "-i", container, "psql", "-X", "-v", "ON_ERROR_STOP=1", "-q", "-At",
         "-U", user, "-d", database, "-c", sql],
        check=True, text=True, capture_output=capture)


def refuse_unless_dev_database_and_services_stopped(pid_dir):
    database = os.environ.get("POSTGRES_DB", DEV_DB)
    if database != DEV_DB:
        fail(f"POSTGRES_DB is {database!r}; this command only rebuilds the dev database {DEV_DB}.")
    running = []
    for service, pidfile in (("backend", "backend.pid"), ("frontend", "frontend.pid")):
        res = subprocess.run([sys.executable, os.path.join(ROOT_DIR, "tools", "devproc.py"), "running",
                              "--pidfile", os.path.join(pid_dir, pidfile)])
        if res.returncode == 0:
            running.append(service)
    if running:
        fail(f"the dev {' and '.join(running)} {'is' if len(running) == 1 else 'are'} running; "
             f"stop {'it' if len(running) == 1 else 'them'} first: "
             + " && ".join(f"just stop {s}" for s in running))


def main(argv):
    dataset = (argv[0] if argv else "none").strip().lower()
    if dataset not in DATASETS:
        fail(f"DATASET must be one of {', '.join(DATASETS)} (got {dataset!r}).")

    container = os.environ.get("HEIMDALL_PG_CONTAINER", "postgres_heimdall")
    host = os.environ.get("HEIMDALL_PG_HOST", "127.0.0.1")
    port = os.environ.get("HEIMDALL_PG_PORT", "5432")
    pid_dir = os.environ.get("HEIMDALL_PID_DIR", "/tmp/heimdall_dev_pids")
    user = superuser()

    refuse_unless_dev_database_and_services_stopped(pid_dir)

    if container == "postgres_heimdall" and not container_running(container):
        subprocess.run(["just", "db-up"], cwd=ROOT_DIR, check=True)
    if not container_running(container):
        fail(f"postgres container {container!r} is not running.")

    print(f">> Rebuilding {DEV_DB} in container {container} ({host}:{port}), dataset: {dataset}")

    # 2. Backup
    exists = psql(container, user, f"SELECT 1 FROM pg_database WHERE datname = '{DEV_DB}'", capture=True).stdout.strip() == "1"
    if os.environ.get("SKIP_BACKUP") == "1":
        print("   backup skipped (SKIP_BACKUP=1)")
    elif not exists:
        print(f"   no {DEV_DB} yet: nothing to back up")
    else:
        backup_dir = os.path.join(ROOT_DIR, ".backups")
        os.makedirs(backup_dir, exist_ok=True)
        stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        path = os.path.join(backup_dir, f"{DEV_DB}-{stamp}.dump")
        with open(path, "wb") as out:
            res = subprocess.run(["docker", "exec", container, "pg_dump", "-U", user, "-Fc", "-d", DEV_DB], stdout=out)
        if res.returncode != 0:
            os.remove(path)
            fail("pg_dump failed; nothing was dropped (SKIP_BACKUP=1 rebuilds without a backup).")
        print(f"✓ Backup: {os.path.relpath(path, ROOT_DIR)} "
              f"(restore: docker exec -i {container} pg_restore -U {user} -d {DEV_DB} --clean --if-exists < {os.path.relpath(path, ROOT_DIR)})")

    # 3. Drop and recreate
    psql(container, user, f"DROP DATABASE IF EXISTS {DEV_DB} WITH (FORCE)")
    psql(container, user, f"CREATE DATABASE {DEV_DB}")
    print(f"✓ {DEV_DB} dropped and recreated")

    # 4. Roles, schemas and grants (as the container's first start does), then the migrations
    subprocess.run(["docker", "exec", "-u", "postgres", "-e", f"POSTGRES_USER={user}", "-e", f"POSTGRES_DB={DEV_DB}",
                    container, "bash", "/docker-entrypoint-initdb.d/01-init-roles.sh"],
                   check=True, stdout=subprocess.DEVNULL)
    print("✓ Roles, schemas and grants (01-init-roles.sh)")
    ef_password = os.environ.get("EF_ADMIN_PASSWORD", "migrate")
    drizzle_password = os.environ.get("DRIZZLE_ADMIN_PASSWORD", "migrate")
    if not run_migrations(
            container=container,
            pg_user=user,
            ef_connection=f"Host={host};Port={port};Database={DEV_DB};Username=ef_admin;Password={ef_password}",
            drizzle_url=f"postgresql://drizzle_admin:{drizzle_password}@{host}:{port}/{DEV_DB}"):
        fail("migrations failed; the database is partly built. Fix the cause and run the command again.")

    # 5. Seed
    seed_env = dict(os.environ, HEIMDALL_PG_CONTAINER=container)
    if dataset == "enterprise":
        subprocess.run(["just", "db-seed"], cwd=ROOT_DIR, env=seed_env, check=True)
    elif dataset == "demo":
        subprocess.run(["just", "demo-seed"], cwd=ROOT_DIR, env=seed_env, check=True)

    print(f"\n✓ {DEV_DB} rebuilt (dataset: {dataset}).")
    if dataset == "demo":
        # The demo templates extend the backend's built-in generic templates (by code). The backend inserts
        # those on its first GET /api/v1/templates, so on a fresh database the link is made by a second,
        # idempotent demo-seed once the backend runs.
        print("  Next, once the backend is up (just start backend):\n"
              "    curl -fsS http://127.0.0.1:5099/api/v1/templates >/dev/null && just demo-seed && just demo-runtime\n"
              "  (the first call makes the backend insert its built-in templates, demo-seed then links the demo\n"
              "  templates to them, demo-runtime registers the demo Lua scripts and replays telemetry).")
    else:
        print("  Start the services: just dev   (or just start backend / just start frontend)")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except subprocess.CalledProcessError as exc:
        fail(f"{' '.join(map(str, exc.cmd))} failed (exit {exc.returncode}).")
