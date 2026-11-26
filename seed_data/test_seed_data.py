#!/usr/bin/env python3
"""
Seed datasets: referential integrity is enforced (a broken reference is reported, not loaded) and
generation is deterministic. Run: python3 -m unittest discover -s seed_data -p "test_*.py"
"""

import contextlib
import copy
import io
import json
import os
import sys
import unittest
from datetime import datetime, UTC
from pathlib import Path

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "scripts"))

import seed_pipeline  # noqa: E402
import seed_demo_data  # noqa: E402


class EnterpriseDatasetTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.model = seed_pipeline.build_model()

    def test_model_is_consistent_and_files_are_current(self):
        errors, _, facts = seed_pipeline.check_model(self.model)
        self.assertEqual(errors, [])
        self.assertEqual(seed_pipeline.check_generated_files(self.model), [])
        self.assertGreaterEqual(facts.get("dxf_handles", 100), 100)

    def test_generation_is_deterministic(self):
        self.assertEqual(seed_pipeline.render_sql(self.model), seed_pipeline.render_sql(seed_pipeline.build_model()))

    def test_hierarchy_and_admin_contract(self):
        types = {g["type"] for g in self.model["groups"]}
        self.assertTrue({"BusinessUnit", "Project", "Line", "SubLine", "Technological"} <= types)
        sql = seed_pipeline.render_sql(self.model)
        self.assertIn("'usr-admin-primary', 'System Administrator', 'admin@heimdall.dev', true, 'system_admin', 'admin'", sql)
        self.assertIn("'mem-admin-platform', 'org-platform', 'usr-admin-primary'", sql)
        self.assertNotIn("INSERT INTO backend.maintenance_tickets", sql)

    def test_dev_request_admin_matches_the_backend_fallback(self):
        # The backend's DevAdministratorFallback writes the dev-admin-id row when it is missing; the seed writes it too.
        # Both must be the same row (id, name, e-mail), and its e-mail must not be another seeded user's.
        uid, name, email, role, _ = seed_pipeline.DEV_REQUEST_ADMIN
        source = open(
            os.path.join(HERE, "..", "src", "backend", "Heimdall.Backend.Api", "Security", "DevAdministratorFallback.cs"), encoding="utf-8"
        ).read()
        self.assertIn(f'DevAdminUserId = "{uid}";', source)
        self.assertIn(f'DevAdminName = "{name}";', source)
        self.assertIn(f'DevAdminEmail = "{email}";', source)
        self.assertEqual(role, "system_admin")
        self.assertNotEqual(uid, seed_pipeline.ADMIN_USER["id"])
        owners = [u["id"] for u in self.model["users"].values() if u["email"].lower() == email.lower()]
        self.assertEqual(owners, [uid])

    def test_broken_references_are_reported(self):
        m = copy.deepcopy(self.model)
        m["links"] = [l for l in m["links"] if l["station"] != "L01-OP010"]
        m["stations"][0]["controllers"] = []
        m["stations"][1]["handle"] = "L99-OP999"
        m["users"]["usr-synth-01"]["role"] = "wizard"
        m["recipes"][0]["crew"] = "pg-nobody"
        errors, _, _ = seed_pipeline.check_model(m)
        text = "\n".join(errors)
        for needle in ("no controller", "L99-OP999", "wizard", "unknown crew"):
            self.assertIn(needle, text)


class DemoDatasetTests(unittest.TestCase):
    NOW = datetime(2026, 11, 9, 20, 0, tzinfo=UTC)

    def build(self, mutate=None):
        ds = seed_demo_data.Dataset(self.NOW, with_logins=False, demo_password=None)
        if mutate:
            original = ds._load
            ds._load = lambda name: mutate(name, original(name))
        return ds.build()

    def test_absences_and_dedication_rules_belong_to_the_plant(self):
        ds = self.build()
        for table in ("shift_absences", "technician_rules"):
            rows = ds.payload[table]
            self.assertTrue(rows, table)
            self.assertEqual({r.get("organization_id") for r in rows}, {seed_demo_data.DEMO_ORG_ID}, table)

    def test_every_row_of_a_tenant_table_belongs_to_the_plant(self):
        # A row without an organisation is shared and read-only for the plant's own users (TenantWriteScope).
        ds = self.build()
        tenant_tables = [
            (key, table) for key, table, _ in seed_demo_data.LOAD_ORDER if "organization_id" in seed_demo_data.TABLE_COLUMNS[table]
        ]
        for name in ("machine_groups", "skill_definitions", "personnel_skills", "delegation_recipes", "lua_scripts", "generic_templates"):
            self.assertIn(name, [key for key, _ in tenant_tables])
        for key, table in tenant_tables:
            rows = ds.payload.get(key) or []
            self.assertTrue(rows, key)
            self.assertEqual({r.get("organization_id") for r in rows}, {seed_demo_data.DEMO_ORG_ID}, f"{key} ({table})")

    def test_resolved_and_closed_demo_tickets_carry_a_structured_closing_note(self):
        plan = self.build().payload
        done = [t for t in plan["maintenance_tickets"] if t["status"] in ("Resolved", "Closed")]
        self.assertTrue(done)
        for t in done:
            self.assertTrue(t.get("closing_note_issue"), t["title"])
            self.assertTrue(t.get("closing_note_immediate_action"), t["title"])
            self.assertEqual(t["closing_note_source"], "Manual")
            self.assertEqual(t["closing_note_recorded_by"], t["assigned_to"])
            self.assertEqual(t["closing_note_recorded_at"], t["resolved_at"])
        for t in plan["maintenance_tickets"]:
            if t["status"] not in ("Resolved", "Closed"):
                self.assertIsNone(t.get("closing_note_source"), t["title"])

    def test_a_clean_schema_shows_no_drift_and_new_or_gone_columns_do(self):
        live = {t: set(c) | set(seed_demo_data.DB_DEFAULTED_COLUMNS.get(t, {})) for t, c in seed_demo_data.TABLE_COLUMNS.items()}
        self.assertEqual(seed_demo_data.schema_drift(live), [])
        live["backend.machine_groups"].add("brand_new")
        live["backend.maintenance_tickets"].discard("ticket_number")
        drift = "\n".join(seed_demo_data.schema_drift(live))
        self.assertIn("backend.machine_groups: new column(s) not covered by the demo allow-list ['brand_new']", drift)
        self.assertIn("backend.maintenance_tickets: column(s) gone from DB ['ticket_number']", drift)
        for table, cols in seed_demo_data.DB_DEFAULTED_COLUMNS.items():
            self.assertEqual(set(cols) & set(seed_demo_data.TABLE_COLUMNS[table]), set(), table)

    def test_delegation_junctions_write_assigned_at(self):
        for table in ("backend.delegation_maintenance_groups", "backend.delegation_machine_groups"):
            self.assertIn("assigned_at", seed_demo_data.TABLE_COLUMNS[table])
            self.assertNotIn("created_at", seed_demo_data.TABLE_COLUMNS[table])
        ds = self.build()
        for key in ("delegation_maintenance_groups", "delegation_machine_groups"):
            self.assertTrue(all(r.get("assigned_at") for r in ds.payload[key]), key)

    def test_writing_a_column_left_to_the_database_is_an_error(self):
        def mutate(name, doc):
            if name == "tickets.json":
                doc["maintenance_tickets"][0]["ticket_number"] = "TKT-999999"
            return doc

        self.assertIn("listed as left to the database", "\n".join(self.build(mutate).errors))

    def test_tickets_carry_the_fields_the_backend_derives_on_create(self):
        ds = self.build()
        tickets = {t["title"]: t for t in ds.payload["maintenance_tickets"]}
        for t in tickets.values():
            created = datetime.fromisoformat(t["created_at"].replace("Z", "+00:00"))
            due = datetime.fromisoformat(t["sla_due_at"].replace("Z", "+00:00"))
            self.assertEqual((due - created).total_seconds() / 3600, seed_demo_data.TICKET_SLA_HOURS[t["priority"]], t["title"])
            self.assertNotIn("slaHours", t["metadata"])
            self.assertNotIn("slaDueAt", t["metadata"])
            self.assertNotIn("ticket_number", t)  # the database trigger numbers them per organisation
            self.assertEqual(t["error_resolution"], "Unresolved" if t.get("alarm_code") else None, t["title"])
            if t.get("escalated_at"):
                self.assertEqual(t["escalation_level"], 2, t["title"])  # DedicatedEngineer is L2 of the built-in matrix
                self.assertEqual(t["escalation_level_reached_at"], t["escalated_at"])
            else:
                self.assertEqual((t["escalation_level"], t.get("escalation_level_reached_at")), (0, None), t["title"])
        self.assertEqual(sum(1 for t in tickets.values() if t["escalation_level"]), 2)

    def test_ticket_derivations_follow_the_backend_defaults(self):
        root = os.path.join(HERE, "..", "src")
        policy = Path(root, "backend", "Heimdall.Infrastructure", "Services", "TicketSlaPolicy.cs").read_text(encoding="utf-8")
        for priority, hours in seed_demo_data.TICKET_SLA_HOURS.items():
            self.assertIn(f"public double {priority}Hours {{ get; init; }} = {hours};", policy)
        self.assertIn(f"_ => {seed_demo_data.TICKET_SLA_DEFAULT_PRIORITY}Hours", policy)
        matrix = Path(root, "shared", "Heimdall.Shared", "Escalations", "EscalationMatrixDefinition.cs").read_text(encoding="utf-8")
        self.assertIn('"l2" => (new EscalationTargetDefinition { Kind = EscalationTargetKinds.DedicatedEngineer }', matrix)
        self.assertIn('"l3" => (new EscalationTargetDefinition { Kind = EscalationTargetKinds.Role, Value = HeimdallRoles.Manager', matrix)

    def test_valid_and_references_resolve(self):
        ds = self.build()
        self.assertEqual(ds.errors, [])
        self.assertEqual(ds.reference_facts["simulated_stations"], 19)

    def test_broken_references_are_reported(self):
        def mutate(name, doc):
            if name == "plant.json":
                doc["station_controllers"] = [l for l in doc["station_controllers"] if l["_key"] != "sc:L3-MAIN:OP090"]
                for c in doc["controllers"]:
                    if c["_key"] == "ipc:L1-MAIN":
                        c["pinned_object_handle"] = "NOT-IN-DRAWING"
                for mc in doc["machine_components"]:
                    if mc["_key"] == "mc:L1-OP010:CONVEYOR-01":
                        mc["current_part_id"] = "@part:L2-OP060:optic"
            return doc

        text = "\n".join(self.build(mutate).errors)
        self.assertIn("NV-L3-OP090: needs exactly one Primary", text)
        self.assertIn("NOT-IN-DRAWING", text)
        self.assertIn("is not installed in this station", text)


class FakeLuaBackend:
    """The Lua part of the backend API as the seeder uses it: scripts by id, and the in-memory telemetry buffer."""

    def __init__(self):
        self.scripts = {}
        self.history = {}
        self.calls = []
        self._next = 0

    def call(self, method, path, body=None):
        self.calls.append((method, path))
        if (method, path) == ("GET", "/api/v1/lua/scripts"):
            return [copy.deepcopy(s) for s in self.scripts.values()]
        if (method, path) == ("POST", "/api/v1/lua/scripts"):
            self._next += 1
            # As the API: a new id, created_by from the caller; id / createdBy of the payload are ignored.
            record = {
                **copy.deepcopy(body),
                "id": f"00000000-0000-4000-8000-{self._next:012d}",
                "createdBy": "Dev Admin",
                "createdAt": f"2026-11-16T10:00:{self._next:02d}Z",
            }
            self.scripts[record["id"]] = record
            return copy.deepcopy(record)
        if method == "PUT" and path.startswith("/api/v1/lua/scripts/"):
            record = self.scripts[path.rsplit("/", 1)[1]]
            record.update(copy.deepcopy(body))
            return copy.deepcopy(record)
        if (method, path) == ("POST", "/api/v1/lua/execute"):
            if body.get("dryRun", True):
                return {"success": True, "dryRun": True, "returnValue": 0}
            emitted = 0
            for series in body["context"]["demo_series"]:  # replay_telemetry.lua
                values = self.history.setdefault((series["machine_id"], series["metric"]), [])
                if values[-len(series["values"]) :] != series["values"]:
                    values.extend(series["values"])
                    emitted += len(series["values"])
            return {"success": True, "dryRun": False, "returnValue": emitted}
        if method == "POST" and path.endswith("/run"):
            assert path.split("/")[-2] in self.scripts, f"run of an unknown script: {path}"
            return {"success": True, "output": "ok"}
        raise AssertionError(f"unexpected call {method} {path}")

    def writes(self):
        return [c for c in self.calls if c[0] != "GET" and not c[1].endswith("/run") and c[1] != "/api/v1/lua/execute"]


class DemoRuntimePushTests(unittest.TestCase):
    NOW = datetime(2026, 11, 9, 20, 0, tzinfo=UTC)

    @classmethod
    def setUpClass(cls):
        cls.ds = seed_demo_data.Dataset(cls.NOW, with_logins=False, demo_password=None).build()
        cls.manifest = cls.ds.lua["scripts"]

    def push(self, api):
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            seed_demo_data.push_runtime(self.ds, api, dry_run=False)

    def test_repeated_pushes_create_each_script_once(self):
        api = FakeLuaBackend()
        self.push(api)
        self.assertEqual(len(api.scripts), len(self.manifest))
        self.assertEqual({s["metadata"][seed_demo_data.LUA_SEED_MARKER] for s in api.scripts.values()}, {s["_key"] for s in self.manifest})
        samples = sum(len(v) for v in api.history.values())
        self.assertEqual(samples, 697)

        first = copy.deepcopy(api.scripts)
        api.calls.clear()
        self.push(api)
        self.push(api)
        self.assertEqual(api.scripts, first)
        self.assertEqual(api.writes(), [])  # no POST, no PUT
        self.assertEqual(sum(len(v) for v in api.history.values()), samples)  # the samples were not appended again

    def test_the_replay_is_applied_not_dry_run(self):
        api = FakeLuaBackend()
        original = api.call
        api.call = lambda method, path, body=None: (
            {"success": True, "dryRun": True, "returnValue": 0} if path == "/api/v1/lua/execute" else original(method, path, body)
        )
        with self.assertRaises(seed_demo_data.DemoError):
            self.push(api)

    def test_a_changed_script_is_updated_in_place(self):
        api = FakeLuaBackend()
        self.push(api)
        edited = next(iter(api.scripts.values()))
        edited["code"] = "return 'edited by hand'"
        api.calls.clear()
        self.push(api)
        self.assertEqual(api.writes(), [("PUT", f"/api/v1/lua/scripts/{edited['id']}")])
        self.assertEqual(len(api.scripts), len(self.manifest))
        self.assertNotEqual(api.scripts[edited["id"]]["code"], "return 'edited by hand'")

    def test_rows_of_the_sql_loader_are_matched_by_id_and_keep_their_metadata(self):
        api = FakeLuaBackend()

        def metadata(stored):
            return json.loads(stored) if isinstance(stored, str) else (stored or {})

        for row in self.ds.payload["lua_scripts"]:  # what `just demo-seed` writes
            api.scripts[row["id"]] = {
                "id": row["id"].upper(),
                "name": row["name"],
                "description": row["description"],
                "triggerType": row["trigger_type"],
                "code": row["code"],
                "isActive": row["is_active"],
                "metadata": metadata(row["metadata_json"]),
                "createdBy": "demo-seed",
                "createdAt": "2026-11-09T20:00:00Z",
            }
        before = copy.deepcopy(api.scripts)
        self.push(api)
        self.assertEqual(api.writes(), [])
        self.assertEqual(api.scripts, before)

    def test_scripts_of_people_and_older_copies_are_never_deleted_or_overwritten(self):
        api = FakeLuaBackend()
        shipped = self.manifest[0]
        code = (seed_demo_data.LUA_DIR / shipped["file"]).read_text(encoding="utf-8")
        unmarked_copy = {
            "name": shipped["name"],
            "description": shipped["description"],
            "triggerType": shipped["triggerType"],
            "code": code,
            "isActive": shipped["isActive"],
            "metadata": dict(shipped["metadata"]),
        }
        api.call("POST", "/api/v1/lua/scripts", unmarked_copy)  # a push from before the marker
        api.call("POST", "/api/v1/lua/scripts", unmarked_copy)  # ... and its duplicate
        api.call("POST", "/api/v1/lua/scripts", {**unmarked_copy, "code": "return 'my own watchdog'"})  # a person's, same name
        ids = list(api.scripts)
        api.calls.clear()

        self.push(api)
        # The oldest identical copy is adopted (marked); nothing is deleted, the others are untouched.
        self.assertEqual(len(api.scripts), 3 + len(self.manifest) - 1)
        self.assertEqual(api.scripts[ids[0]]["metadata"][seed_demo_data.LUA_SEED_MARKER], shipped["_key"])
        self.assertNotIn(seed_demo_data.LUA_SEED_MARKER, api.scripts[ids[1]]["metadata"])
        self.assertEqual(api.scripts[ids[2]]["code"], "return 'my own watchdog'")
        self.assertFalse(any(method == "DELETE" for method, _ in api.calls))

        api.calls.clear()
        self.push(api)
        self.assertEqual(api.writes(), [])

    def test_plan_reports_copies_and_same_name_scripts(self):
        wanted = [
            {
                "key": "lua:x",
                "id": "de30de30-0000-4000-8000-000000000001",
                "name": "X",
                "description": "d",
                "triggerType": 1,
                "code": "return 1",
                "isActive": True,
                "metadata": {"demo": "true"},
            }
        ]
        mine = {"name": "X", "description": "d", "triggerType": "TelemetryChange", "code": "return 1", "isActive": True}
        existing = [
            {**mine, "id": "b", "metadata": {"demo": "true", "demoSeedKey": "lua:x"}, "createdAt": "2026-01-02T00:00:00Z"},
            {**mine, "id": "a", "metadata": {"demo": "true", "demoSeedKey": "lua:x"}, "createdAt": "2026-01-01T00:00:00Z"},
            {**mine, "id": "c", "metadata": {}, "code": "return 2"},
        ]
        (step,) = seed_demo_data.plan_lua_script_push(wanted, existing)
        self.assertEqual((step["action"], step["id"], step["duplicates"], step["sameName"]), ("unchanged", "a", ["b"], ["c"]))
        (step,) = seed_demo_data.plan_lua_script_push(wanted, [])
        self.assertEqual((step["action"], step["id"], step["body"]["metadata"]), ("create", None, {"demo": "true", "demoSeedKey": "lua:x"}))


if __name__ == "__main__":
    unittest.main()
