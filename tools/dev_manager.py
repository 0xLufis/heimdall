#!/usr/bin/env python3
"""
Heimdall dev service health monitor: `just status` (one report, --json) and `just watch` (live refresh).
Probes the ports of the database, backend, MQTT broker, frontend, agent, simulator and the Windows test VM.
Starting and stopping services is the justfile's job (`just start|stop|restart`, `just windows ...`).
"""

import sys
import socket
import urllib.request
import argparse
import time
import json


CORE_SERVICES = [
    {"name": "PostgreSQL Database", "host": "127.0.0.1", "port": 5432, "type": "tcp", "cat": "Data Storage"},
    {"name": "Redis Spool Cache", "host": "127.0.0.1", "port": 6379, "type": "tcp", "cat": "Data Storage"},
    {
        "name": "Backend REST API (V1)",
        "host": "127.0.0.1",
        "port": 5099,
        "type": "http",
        "path": "/swagger/v1/swagger.json",
        "cat": "Application",
    },
    {"name": "MQTT Telemetry Broker", "host": "127.0.0.1", "port": 1883, "type": "tcp", "cat": "Application"},
    {"name": "Web Frontend (Nuxt 4)", "host": "127.0.0.1", "port": 3000, "type": "http", "path": "/", "cat": "Application"},
    {"name": "Edge Agent Config API", "host": "127.0.0.1", "port": 5998, "type": "tcp", "cat": "Edge Node"},
    {"name": "Edge Fleet Simulator", "host": "127.0.0.1", "port": 5055, "type": "tcp", "cat": "Simulation"},
]

WINDOWS_SERVICES = [
    {"name": "Windows Web VNC Viewer", "host": "127.0.0.1", "port": 8006, "type": "tcp", "cat": "Windows Container"},
    {"name": "TwinCAT ADS Server", "host": "127.0.0.1", "port": 48898, "type": "tcp", "cat": "OT Protocol"},
    {"name": "Minimal OPC UA Server", "host": "127.0.0.1", "port": 4840, "type": "tcp", "cat": "OT Protocol"},
    {"name": "WinRM Management HTTP", "host": "127.0.0.1", "port": 5985, "type": "tcp", "cat": "Windows Container"},
    {"name": "RDP Remote Desktop", "host": "127.0.0.1", "port": 3389, "type": "tcp", "cat": "Windows Container"},
]


def check_tcp(host, port, timeout=1.0):
    t0 = time.time()
    try:
        with socket.create_connection((host, int(port)), timeout=timeout):
            return True, round((time.time() - t0) * 1000, 1)
    except (TimeoutError, ConnectionRefusedError, OSError):
        return False, 0.0


def check_http(host, port, path="/", timeout=1.5):
    t0 = time.time()
    url = f"http://{host}:{port}{path}"
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "Heimdall-DevManager/1.0"})
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            ok = resp.status in (200, 301, 302)
            return ok, round((time.time() - t0) * 1000, 1)
    except Exception:
        return False, 0.0


def get_status(include_windows=True, output_json=False):
    services = list(CORE_SERVICES)
    if include_windows:
        services.extend(WINDOWS_SERVICES)

    results = []
    all_ok = True

    for svc in services:
        if svc["type"] == "tcp":
            alive, lat = check_tcp(svc["host"], svc["port"])
        else:
            alive, lat = check_http(svc["host"], svc["port"], svc.get("path", "/"))

        if not alive and svc not in WINDOWS_SERVICES:
            all_ok = False

        results.append(
            {
                "name": svc["name"],
                "category": svc.get("cat", "General"),
                "host": svc["host"],
                "port": svc["port"],
                "alive": alive,
                "latency_ms": lat,
            }
        )

    if output_json:
        print(json.dumps(results, indent=2))
        return all_ok

    print("=========================================================================")
    print("              HEIMDALL INDUSTRIAL OT SERVICE TOPOLOGY MONITOR           ")
    print("=========================================================================")
    print(f"{'CATEGORY':<16} | {'SERVICE':<26} | {'TARGET':<16} | {'LATENCY':<8} | {'STATUS'}")
    print("-" * 81)

    for item in results:
        target = f"{item['host']}:{item['port']}"
        lat_str = f"{item['latency_ms']}ms" if item["alive"] else "---"
        status_str = "\033[92m● ONLINE\033[0m" if item["alive"] else "\033[91m○ OFFLINE\033[0m"
        print(f"{item['category']:<16} | {item['name']:<26} | {target:<16} | {lat_str:<8} | {status_str}")

    print("=========================================================================")
    return all_ok


def watch_status(interval=2.0, include_windows=True):
    """Continuously refresh service status in terminal."""
    try:
        while True:
            sys.stdout.write("\033[2J\033[H")
            sys.stdout.flush()
            get_status(include_windows=include_windows)
            current_time = time.strftime("%Y-%m-%d %H:%M:%S")
            print(f"\n\033[90m[Live Updating] Refreshed at {current_time} | Press Ctrl+C to exit monitor.\033[0m")
            time.sleep(interval)
    except KeyboardInterrupt:
        print("\n\033[93mMonitor stopped.\033[0m")


def main():
    parser = argparse.ArgumentParser(description="Heimdall dev service health monitor (just status / just watch)")
    parser.add_argument(
        "command", nargs="?", default="status", choices=["status", "watch"], help="status: one report; watch: refresh until Ctrl+C"
    )
    parser.add_argument("--interval", type=float, default=2.0, help="Refresh interval in seconds for watch mode")
    parser.add_argument("--json", action="store_true", help="Output status in JSON format")
    parser.add_argument("--no-windows", action="store_true", help="Exclude Windows container services from check")

    args = parser.parse_args()

    if args.command == "watch":
        watch_status(interval=args.interval, include_windows=not args.no_windows)
    else:
        get_status(include_windows=not args.no_windows, output_json=args.json)


if __name__ == "__main__":
    main()
