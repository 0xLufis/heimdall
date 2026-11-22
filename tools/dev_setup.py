#!/usr/bin/env python3
"""
Heimdall Dev Setup & Environment Automation
Automates prerequisite verification, diagnostic port checking, database bootstrap,
migrations, and enterprise seed data initialization.
"""

import sys
import os
import shutil
import socket
import subprocess
import argparse
import time
import re

ROOT_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

PREREQUISITE_PORTS = [
    {"port": 3000, "service": "Nuxt 4 Web Frontend", "role": "Frontend Web Application"},
    {"port": 5000, "service": "Legacy / Alt Backend", "role": "Diagnostic Port"},
    {"port": 5001, "service": "Backend API (secondary)", "role": "Cleartext HTTP (containers)"},
    {"port": 1883, "service": "Embedded MQTT Broker", "role": "Agent / Simulator Telemetry Ingestion"},
    {"port": 5099, "service": "Backend REST API (V1)", "role": "Core API Gateway"},
    {"port": 5432, "service": "PostgreSQL 18 Database", "role": "Relational Multi-Tenant Storage"},
    {"port": 6379, "service": "Redis Spool Cache", "role": "Telemetry & Event Spool"}
]


def print_banner():
    print("=========================================================================")
    print("           HEIMDALL INDUSTRIAL OT PLATFORM - DEV SETUP AUTOMATION       ")
    print("=========================================================================")


def check_tool_version(cmd, name, version_arg="--version", version_pattern=None, min_version=None):
    executable = shutil.which(cmd)
    if not executable:
        return False, f"Not found in PATH (executable '{cmd}' missing)"
    
    try:
        res = subprocess.run([cmd, version_arg], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, timeout=5)
        raw_out = (res.stdout + " " + res.stderr).strip()
        first_line = raw_out.splitlines()[0] if raw_out else "unknown"
        
        if version_pattern and min_version:
            match = re.search(version_pattern, raw_out)
            if match:
                version_str = match.group(1)
                # Parse numeric parts
                parts = [int(p) for p in re.findall(r"\d+", version_str)]
                min_parts = [int(p) for p in re.findall(r"\d+", min_version)]
                if parts < min_parts:
                    return False, f"Version {version_str} found, but >={min_version} is required"
                return True, f"v{version_str} ({executable})"
            # No version in the output usually means the tool is broken (e.g. dotnet with a runtime but no SDK).
            return False, f"Could not determine version: {first_line} ({executable})"
        return True, f"{first_line} ({executable})"
    except Exception as e:
        return False, str(e)


def check_aspnet_runtime(min_major=10):
    """The backend needs the Microsoft.AspNetCore.App shared framework, not just the SDK."""
    try:
        res = subprocess.run(["dotnet", "--list-runtimes"], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, timeout=10)
    except Exception as e:
        return False, str(e)
    versions = re.findall(r"^Microsoft\.AspNetCore\.App (\d+)\.(\d+)\.(\d+)", res.stdout, flags=re.MULTILINE)
    matching = [v for v in versions if int(v[0]) >= min_major]
    if matching:
        return True, "v" + ".".join(matching[-1])
    return False, (f"Microsoft.AspNetCore.App {min_major}.x not installed; the backend will not start. "
                   "Install the ASP.NET Core runtime (e.g. Arch: `sudo pacman -S aspnet-runtime`, "
                   f"Debian/Ubuntu: `sudo apt install aspnetcore-runtime-{min_major}.0`)")


def check_prerequisites():
    print("\n[1/3] Verifying System Prerequisites...")
    print("-" * 73)
    results = {}
    all_passed = True

    # 1. .NET 10 SDK
    dotnet_ok, dotnet_msg = check_tool_version("dotnet", ".NET SDK", "--version", r"(\d+\.\d+\.\d+)", "10.0.0")
    print(f"  • .NET 10 SDK:          {'[PASS]' if dotnet_ok else '[FAIL]'} {dotnet_msg}")
    results["dotnet"] = dotnet_ok
    if not dotnet_ok: all_passed = False

    # 1b. ASP.NET Core shared runtime. The SDK alone is not enough: the backend (and its Swagger UI)
    # targets Microsoft.AspNetCore.App, which some distributions package separately from the SDK.
    aspnet_ok, aspnet_msg = check_aspnet_runtime() if dotnet_ok else (False, "Skipped (.NET SDK check failed)")
    print(f"  • ASP.NET Core Runtime: {'[PASS]' if aspnet_ok else '[FAIL]'} {aspnet_msg}")
    results["aspnet"] = aspnet_ok
    if not aspnet_ok: all_passed = False

    # 2. Bun
    bun_ok, bun_msg = check_tool_version("bun", "Bun", "--version", r"(\d+\.\d+\.\d+)", "1.0.0")
    print(f"  • Bun Runtime:          {'[PASS]' if bun_ok else '[FAIL]'} {bun_msg}")
    results["bun"] = bun_ok
    if not bun_ok: all_passed = False

    # 3. Docker & Docker Compose
    docker_ok, docker_msg = check_tool_version("docker", "Docker", "--version")
    if docker_ok:
        try:
            daemon_check = subprocess.run(["docker", "info"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=4)
            if daemon_check.returncode != 0:
                docker_ok = False
                docker_msg += " (Daemon not running or access denied)"
        except Exception:
            docker_ok = False
            docker_msg += " (Failed to communicate with Docker daemon)"
    print(f"  • Docker Daemon:        {'[PASS]' if docker_ok else '[FAIL]'} {docker_msg}")
    results["docker"] = docker_ok
    if not docker_ok: all_passed = False

    # 4. Python 3.12+
    py_ver = sys.version_info
    py_ok = (py_ver.major == 3 and py_ver.minor >= 12) or py_ver.major > 3
    py_msg = f"{sys.version.split()[0]} ({sys.executable})"
    if not py_ok:
        py_msg += " (Requires Python 3.12+)"
        all_passed = False
    print(f"  • Python 3.12+:         {'[PASS]' if py_ok else '[FAIL]'} {py_msg}")
    results["python"] = py_ok

    # 5. PostgreSQL client tools
    psql_ok, psql_msg = check_tool_version("psql", "PostgreSQL Client", "--version")
    if not psql_ok:
        # Check if Docker container postgres is available as client fallback
        try:
            d_psql = subprocess.run(["docker", "run", "--rm", "postgres:18", "psql", "--version"],
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, timeout=5)
            if d_psql.returncode == 0:
                psql_ok = True
                psql_msg = f"Available via containerized PostgreSQL runtime ({d_psql.stdout.strip()})"
            else:
                psql_msg = "psql not in host PATH (Fallback container will be utilized during seed)"
                psql_ok = True  # Tolerated via docker exec
        except Exception:
            psql_msg = "psql not found locally; Docker postgres container execution will be used"
            psql_ok = True

    print(f"  • PostgreSQL Client:    {'[PASS]' if psql_ok else '[WARN]'} {psql_msg}")
    results["psql"] = psql_ok

    return all_passed, results


def check_ports():
    print("\n[2/3] Performing Diagnostic Checks on Local Ports...")
    print("-" * 73)
    print(f"{'PORT':<6} | {'TARGET SERVICE':<28} | {'CURRENT STATE':<16} | {'DIAGNOSTIC DETAIL'}")
    print("-" * 73)

    port_status = {}
    for p in PREREQUISITE_PORTS:
        port = p["port"]
        service = p["service"]
        
        sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        sock.settimeout(0.4)
        is_bound = False
        try:
            res = sock.connect_ex(("127.0.0.1", port))
            is_bound = (res == 0)
        except OSError:
            is_bound = False
        finally:
            sock.close()

        if is_bound:
            # Discover process listening on port if lsof / fuser exists
            proc_info = "Active / In Use"
            try:
                proc = subprocess.run(["fuser", f"{port}/tcp"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
                pids = proc.stdout.strip()
                if pids:
                    proc_info = f"Bound by PID(s): {pids}"
            except Exception:
                pass
            print(f"{port:<6} | {service:<28} | \033[93m● BOUND\033[0m         | {proc_info}")
            port_status[port] = "bound"
        else:
            print(f"{port:<6} | {service:<28} | \033[92m○ AVAILABLE\033[0m     | Ready for allocation")
            port_status[port] = "available"

    return port_status


def run_migrations(container="postgres_heimdall", pg_user=None, ef_connection=None, drizzle_url=None):
    """EF Core migrations, Drizzle auth migrations, then the role script again (grants on the new tables).

    Defaults: the dev container and the dev connection settings (appsettings.Development.json, DATABASE_URL or
    the drizzle_admin URL below). tools/db_rebuild.py passes them explicitly.
    """
    print(">> Applying EF Core database migrations...")
    ef_env = dict(os.environ)
    ef_env.setdefault("DOTNET_ROLL_FORWARD", "Major")
    if ef_connection:
        ef_env["ConnectionStrings__DefaultConnection"] = ef_connection
    ef_args = [
        "dotnet", "ef", "database", "update",
        "--project", "src/shared/App.Shared",
        "--startup-project", "src/backend/App.Backend.Api",
    ]
    try:
        subprocess.run(["dotnet", "tool", "restore"], cwd=ROOT_DIR, check=True)
        subprocess.run(ef_args, cwd=ROOT_DIR, env=ef_env, check=True)
    except subprocess.CalledProcessError as e:
        print(f"Error applying database migrations: {e}")
        return False
    # The auth schema (better-auth tables) is owned by Drizzle, not EF Core. Without it the seed
    # pipeline fails with `relation "auth.member" does not exist` on a fresh database.
    print(">> Applying Drizzle auth-schema migrations...")
    web_dir = os.path.join(ROOT_DIR, "src", "frontend", "web")
    drizzle_env = dict(os.environ)
    if drizzle_url:
        drizzle_env["DATABASE_URL"] = drizzle_url
    drizzle_env.setdefault(
        "DATABASE_URL", "postgresql://drizzle_admin:migrate@127.0.0.1:5432/heimdall_dev_db"
    )
    try:
        if not os.path.isdir(os.path.join(web_dir, "node_modules")):
            subprocess.run(["bun", "install"], cwd=web_dir, check=True)
        subprocess.run(["bun", "x", "drizzle-kit", "migrate"], cwd=web_dir, env=drizzle_env, check=True)
        # Tables created by ef_admin / drizzle_admin are not covered by the default privileges set
        # at init time, so re-run the (idempotent) role script to grant the runtime roles access.
        # The database superuser is whatever the container was initialised with.
        if not pg_user:
            pg_user = "postgres"
            try:
                with open(os.path.join(ROOT_DIR, "infra", "database", "secrets", "pg_user.txt")) as f:
                    pg_user = f.read().strip() or pg_user
            except OSError:
                pass
        subprocess.run([
            "docker", "exec", "-u", "postgres",
            "-e", f"POSTGRES_USER={pg_user}", "-e", "POSTGRES_DB=heimdall_dev_db",
            container, "bash", "/docker-entrypoint-initdb.d/01-init-roles.sh",
        ], cwd=ROOT_DIR, check=True, stdout=subprocess.DEVNULL)
    except (subprocess.CalledProcessError, FileNotFoundError) as e:
        print(f"Error applying Drizzle auth-schema migrations: {e}")
        return False

    print("Database schema is up to date.")
    return True


def bootstrap_databases(skip_seed=False):
    print("\n[3/3] Initializing Databases & Seeding Enterprise Data...")
    print("-" * 73)

    # 1. Start database containers
    print(">> Ensuring PostgreSQL & Redis containers are healthy...")
    db_compose_dir = os.path.join(ROOT_DIR, "infra", "database")
    try:
        subprocess.run(["docker", "compose", "up", "-d"], cwd=db_compose_dir, check=True)
    except subprocess.CalledProcessError as e:
        print(f"Error starting database containers: {e}")
        return False

    # Wait for database readiness
    ready = False
    for _attempt in range(25):
        s = socket.socket()
        s.settimeout(0.5)
        try:
            if s.connect_ex(("127.0.0.1", 5432)) == 0:
                ready = True
                s.close()
                break
        except Exception:
            pass
        finally:
            s.close()
        time.sleep(0.5)

    if not ready:
        print("Failed to establish connection to PostgreSQL on port 5432.")
        return False

    print("PostgreSQL & Redis database containers are healthy.")

    # Apply EF Core migrations before seeding: the seed SQL expects the schema to exist.
    if not run_migrations():
        return False

    if skip_seed:
        print("Skipping seed data pipeline (--skip-seed specified).")
        return True

    # 2. Run seed pipeline validation and incremental application
    print(">> Validating & executing enterprise plant seed data pipeline...")
    seed_script = os.path.join(ROOT_DIR, "seed_data", "seed_pipeline.py")
    if os.path.isfile(seed_script):
        res = subprocess.run([sys.executable, seed_script, "--validate"], cwd=ROOT_DIR)
        if res.returncode != 0:
            print("Seed pipeline validation reported issues.")
            return False

    # Apply incremental seed sql
    seed_sql = os.path.join(ROOT_DIR, "seed_data", "incremental_seed.sql")
    if os.path.isfile(seed_sql):
        # Look for postgres_heimdall or heimdall_postgres container
        find_container = subprocess.run(["docker", "ps", "--filter", "name=postgres", "--format", "{{.Names}}"],
                                        stdout=subprocess.PIPE, text=True)
        container_names = find_container.stdout.strip().splitlines()
        target_container = None
        for c in container_names:
            if "postgres" in c:
                target_container = c
                break

        if target_container:
            print(f">> Applying incremental seed dataset to container '{target_container}'...")
            with open(seed_sql, "rb") as f:
                apply_res = subprocess.run(
                    ["docker", "exec", "-i", target_container, "psql", "-U", "postgres", "-d", "heimdall_dev_db"],
                    input=f.read(),
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE
                )
            if apply_res.returncode == 0:
                print("Enterprise dataset (100 machines, 16 orgs, 550 spare parts) applied successfully.")
            else:
                err = apply_res.stderr.decode('utf-8', errors='ignore')
                print(f"Warning during seed application: {err.splitlines()[-1] if err else 'Unknown'}")
        else:
            print("Note: Running postgres container not detected directly; skipping SQL pipe execution.")

    return True


def main():
    parser = argparse.ArgumentParser(description="Heimdall Dev Setup & Environment Automation")
    parser.add_argument("--check-only", action="store_true", help="Run prerequisite and port diagnostics without modifying DB")
    parser.add_argument("--skip-seed", action="store_true", help="Initialize database containers and apply migrations without running enterprise seed")
    parser.add_argument("--non-interactive", action="store_true", help="Run without interactive prompts")
    args = parser.parse_args()

    print_banner()

    prereqs_ok, prereqs = check_prerequisites()
    check_ports()  # prints the port report

    if args.check_only:
        print("\nDiagnostic check complete.")
        sys.exit(0 if prereqs_ok else 1)

    if not prereqs_ok:
        print("\nMissing required prerequisites. Please install required dependencies before continuing.")
        sys.exit(1)

    success = bootstrap_databases(skip_seed=args.skip_seed)

    print("\n" + "=" * 73)
    if success:
        print("  \033[92mHEIMDALL DEVELOPMENT ENVIRONMENT SUCCESSFULLY INITIALIZED\033[0m")
        print("  • To launch full stack with interactive monitor:   just dev")
        print("  • To start individual service:                     just start <service>")
        print("  • To view pgAdmin portal (optional profile):       just pgadmin   -> http://localhost:5050")
        print("  • Swagger UI (backend running, dev only):          http://localhost:5099/swagger")
        print("  • To run test suites:                              just test")
    else:
        print("  \033[91mHEIMDALL DEV SETUP ENCOUNTERED ERRORS DURING INITIALIZATION\033[0m")
    print("=" * 73 + "\n")

    sys.exit(0 if success else 1)


if __name__ == "__main__":
    main()
