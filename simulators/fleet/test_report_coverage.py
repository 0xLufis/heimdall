"""
The simulated agents report like a current agent: SystemInfoRequest.coverage (the inventory families sent in full)
and replayed=false. Stale protobuf modules had neither field, so every simulated report took the backend's
old-agent path.

Run:  python -m unittest test_report_coverage -v      (needs protobuf)
"""

import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "proto"))

import system_info_pb2  # noqa: E402
import report_coverage  # noqa: E402


class FamilyRuleTest(unittest.TestCase):
    # The table of Heimdall.Contracts.Inventory.ReportedInventoryFamilies.Of.
    def test_family_of_matches_the_contracts_rule(self):
        cases = {
            "Events": None,
            "Live Telemetry": None,
            "Hardware": "Hardware",
            "Software": "Software",
            "PhysicalDrives": "PhysicalDrives",
            "Drivers": "Drivers",
            "IndustrialOT": "IndustrialOT",
            "plugin:heimdall.kiosk-browser": "Plugins",
            "Real-Time Metrics": "Extensions",
            "OS Environment": "Extensions",
            "hardware": "Extensions",  # ordinal, case-sensitive
        }
        for name, family in cases.items():
            with self.subTest(name=name):
                self.assertEqual(report_coverage.family_of(name), family)

    def test_complete_families_are_the_sent_ones_and_plugins(self):
        components = [system_info_pb2.InventoryComponent(name=n) for n in ("Real-Time Metrics", "Events", "OS Environment")]
        self.assertEqual(report_coverage.complete_families(components), ["Extensions", "Plugins"])


class StubsTest(unittest.TestCase):
    def test_stubs_carry_the_current_report_fields(self):
        fields = system_info_pb2.SystemInfoRequest.DESCRIPTOR.fields_by_name
        self.assertIn("coverage", fields)
        self.assertIn("replayed", fields)
        envelope = system_info_pb2.ServerCommand.DESCRIPTOR.fields_by_name
        for name in ("envelope_signature", "nonce", "issued_at_unix_ms", "expires_at_unix_ms", "target_machine_identifier"):
            self.assertIn(name, envelope)


class SimulatedReportsTest(unittest.TestCase):
    def _assert_current_agent_report(self, request):
        self.assertTrue(request.HasField("coverage"))
        self.assertEqual(list(request.coverage.complete_families), ["Extensions", "Plugins"])
        self.assertTrue(request.HasField("replayed"))
        self.assertFalse(request.replayed)
        # Hardware, software and industrial OT are not simulated: never declared, so the backend keeps what it stores.
        for family in ("Hardware", "Software", "PhysicalDrives", "Drivers", "IndustrialOT"):
            self.assertNotIn(family, request.coverage.complete_families)
        # Round trip: the bytes carry both fields.
        parsed = system_info_pb2.SystemInfoRequest.FromString(request.SerializeToString())
        self.assertEqual(list(parsed.coverage.complete_families), ["Extensions", "Plugins"])
        self.assertTrue(parsed.HasField("replayed"))

    def test_fleet_node_report(self):
        from fleet_simulator import DeviceProfile, IndustrialDeviceNode

        node = IndustrialDeviceNode(
            hostname="IPC-TEST-01",
            machine_identifier="TEST-IPC-01",
            mac_address="00:1A:2B:3C:4D:5E",
            ip_address="10.0.0.5",
            profile=DeviceProfile.TWINCAT_IPC,
            os_name="Windows 10 IoT",
        )
        self._assert_current_agent_report(node.generate_telemetry())

    def test_simulated_pc_report(self):
        from simulated_pc_daemon import build_system_info_request

        self._assert_current_agent_report(build_system_info_request())


if __name__ == "__main__":
    unittest.main()
