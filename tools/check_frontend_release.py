#!/usr/bin/env python3
"""Check that a production Nuxt build (`.output`) contains none of the dev or debug features.

Dev routes, plugins and UI, and the debug UI (diagnostic snapshot panel, raw-stream option, alert-rule sandbox,
persona simulation), are compiled only into builds with `__HEIMDALL_DEV__` (`nuxi dev`, Vitest,
`HEIMDALL_DEV_BUILD=true`; see `src/frontend/web/nuxt.config.ts`). A production `nuxi build` must not
contain them: this script greps every text file of the build output for the dev route paths and for
markers that only the dev / debug code carries, and fails when one is found.

    python3 tools/check_frontend_release.py [OUTPUT_DIR]           # default src/frontend/web/.output
    python3 tools/check_frontend_release.py OUTPUT_DIR --expect-dev   # a dev-feature build: every marker present

`--expect-dev` is the positive control (run it on a `HEIMDALL_DEV_BUILD=true` build): it proves the markers
still match the dev code, so a clean production result is not a stale list passing vacuously.
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_OUTPUT = ROOT / "src" / "frontend" / "web" / ".output"

# Text that only the dev code carries: route paths (Nitro's route table, client fetches) and literals of the
# dev handlers, plugins and gates. Each entry: (marker, where it comes from).
MARKERS: list[tuple[str, str]] = [
    ("/api/ad-mock", "Active Directory mock route (server/dev/handlers/ad-mock.ts)"),
    ("/api/simulator", "fleet simulator proxy route and panel (server/dev/handlers/simulator.ts, SimulatorControlModal.vue)"),
    ("/api/auth/sso/simulate", "SSO simulation route (server/dev/handlers/sso-simulate.post.ts)"),
    ("/sso-simulation/session", "SSO simulation Better-Auth endpoint (server/dev/ssoSimulationPlugin.ts)"),
    ("heimdall-sso-simulation", "SSO simulation Better-Auth plugin id"),
    ("Entra ID Simulation Provider", "Active Directory mock info answer"),
    ("MockPassword123!", "dev seed users"),
    ("AdminPassword123!", "dev bootstrap administrator (ensureAdminUser plugin)"),
    ("[ensureAdminUser]", "dev bootstrap plugin (server/dev/plugins/ensureAdminUser.ts)"),
    ("[terminal-auth] HEIMDALL_ENABLE_DEV=true", "kiosk bypass notice plugin (server/dev/plugins/terminalAuthNotice.ts)"),
    ("dev:unauthenticated-kiosk", "kiosk dev bypass (server/utils/terminalAuth.ts)"),
    ("agent/power-loss", "simulator proxy action list"),
    ("OP-10 CNC Machining Cell", "BFF demo station fleet (server/utils/machinesStore.ts SEED_MACHINES)"),
    ("swagger-redirect", "dev-server path shims and the /swagger redirect (server/dev/handlers/devPathShims.ts)"),
    # Debug features (same build flag as the dev features).
    ("Diagnostic Snapshot Payload", "diagnostic snapshot payload view (components/debug/DiagnosticSnapshotPanel.vue)"),
    ("Historical Diagnostic Snapshots", "diagnostic snapshot history (components/debug/DiagnosticSnapshotPanel.vue)"),
    ("Rule Preview Sandbox", "alert-rule sandbox (components/debug/AlertRuleSandbox.vue)"),
    ("Simulate Role Privileges", "persona switcher submenu (components/debug/PersonaSwitcherSubmenu.vue)"),
    ("Simulate Role Persona:", "delegations persona bar (components/debug/PersonaSimulatorBar.vue)"),
    ("Persona Simulation Sandbox", "settings personas tab (components/debug/SettingsPersonasTab.vue)"),
    ("Persona simulation blocked", "persona simulation guard (composables/useAuthSession.ts)"),
    # Sample data compiled into dev builds only.
    ("Superuser: Complete System & God-Level Administration", "demo personas (composables/useAuthSession.ts DEMO_PERSONAS)"),
    (
        "Synthetic AI Guild",
        "e2e bypass organisation (composables/useAuthSession.ts)",
    ),
    (
        "MIIDkTCCAnmgAwIBAgIUcX1zpC7l7eZvGBbnz50sb4cWhv8w",
        "sample root CA certificate (components/admin/RootCertImportModal.vue DEV_SAMPLE_CA_PEM)",
    ),
    ("__HEIMDALL_DEV__", "the build constant itself: it must be replaced by its literal everywhere"),
]

TEXT_SUFFIXES = {".js", ".mjs", ".cjs", ".json", ".html", ".css", ".map", ".txt"}


def text_files(output: Path):
    for path in sorted(output.rglob("*")):
        if path.is_file() and path.suffix in TEXT_SUFFIXES and "node_modules" not in path.parts:
            yield path


def scan(output: Path) -> tuple[int, dict[str, list[str]]]:
    hits: dict[str, list[str]] = {marker: [] for marker, _ in MARKERS}
    count = 0
    for path in text_files(output):
        count += 1
        try:
            content = path.read_text(encoding="utf-8", errors="replace")
        except OSError as exc:
            print(f"cannot read {path}: {exc}", file=sys.stderr)
            continue
        for marker, _ in MARKERS:
            if marker in content:
                hits[marker].append(str(path.relative_to(output)))
    return count, hits


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("output", nargs="?", type=Path, default=DEFAULT_OUTPUT, help="Nuxt build output directory (.output)")
    parser.add_argument("--expect-dev", action="store_true", help="positive control: a dev-feature build must contain every marker")
    args = parser.parse_args()

    output: Path = args.output.resolve()
    if not (output / "server").is_dir() or not (output / "public").is_dir():
        print(
            f"{output} is not a Nuxt build output (no server/ and public/). Build first: cd src/frontend/web && bun x nuxi build",
            file=sys.stderr,
        )
        return 2

    count, hits = scan(output)
    print(f"Scanned {count} text files under {output}")
    failed = False
    for marker, origin in MARKERS:
        found = hits[marker]
        if args.expect_dev:
            # The constant is replaced in dev builds too; every other marker must be present.
            expected = marker != "__HEIMDALL_DEV__"
            ok = bool(found) == expected
        else:
            ok = not found
        status = "ok  " if ok else "FAIL"
        where = f" in {', '.join(found[:3])}{' ...' if len(found) > 3 else ''}" if found else ""
        print(f"  {status} {marker!r} ({origin}): {len(found)} file(s){where}")
        failed |= not ok

    if failed:
        if args.expect_dev:
            print("Dev-feature build lacks markers (or kept __HEIMDALL_DEV__): update MARKERS to the dev code.", file=sys.stderr)
        else:
            print(
                "Production build contains dev or debug features: guard them with __HEIMDALL_DEV__ / server/dev / components/debug (CONTRIBUTING.md).",
                file=sys.stderr,
            )
        return 1
    print(
        "OK: "
        + (
            "every dev marker present (dev-feature build)"
            if args.expect_dev
            else "no dev / debug routes or markers in the production build"
        )
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
