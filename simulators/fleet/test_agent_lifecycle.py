#!/usr/bin/env python3
"""
Unit tests for the simulated agents' lifecycle reports (agent_lifecycle.py): message shape against the
backend's AgentLifecycleIngestor rules, previous-run classification from the session markers, the
fleet manager (start / stop / power loss) and the MQTT last will on the wire.

Run:  python -m unittest test_agent_lifecycle -v      (no broker or backend needed)
"""

import datetime
import json
import os
import socket
import sys
import tempfile
import threading
import time
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "proto"))

import system_info_pb2
import agent_lifecycle as lc
from mqtt_transport import MqttPublisher
from test_station_simulation import _read_packet, _string, _varint

# Mirror of AgentLifecycleIngestor (src/backend/Heimdall.Backend.Api/Services/AgentLifecycleIngestor.cs).
BACKEND_PHASES = {"started", "online", "stopping", "connection_lost"}
BACKEND_CLASSIFICATIONS = {
    "first_start",
    "os_shutdown",
    "service_stop",
    "agent_crash",
    "agent_killed",
    "unexpected_shutdown",
    "os_shutdown_unreported",
    "unknown",
}
BACKEND_STOP_REASONS = {"os_shutdown", "os_restart", "service_stop", "service_restart", "agent_fault", "unknown"}
BACKEND_LEVELS = {"Info", "Warning", "Error", "Critical"}


def assert_backend_accepts(test, msg):
    """The checks AgentLifecycleIngestor.TryParse applies before quarantining a report."""
    test.assertTrue(msg.machine_identifier.strip())
    test.assertTrue(0 < len(msg.event_id) <= 200)
    test.assertEqual(msg.source, "AgentLifecycle")
    test.assertIn(msg.level, BACKEND_LEVELS)
    payload = json.loads(msg.payload_json)
    test.assertEqual(payload["schema"], "heimdall.lifecycle/1")
    test.assertIn(payload["phase"], BACKEND_PHASES)
    test.assertTrue(0 < len(payload["sessionId"]) <= 100)
    if payload["phase"] == "started":
        test.assertIn(payload["previous"]["classification"], BACKEND_CLASSIFICATIONS)
    if payload["phase"] == "stopping":
        test.assertIn(payload["stop"]["reason"], BACKEND_STOP_REASONS)
    test.assertGreater(msg.timestamp.seconds, 946684800)  # year >= 2000
    return payload


def session():
    return lc.NodeSession("HW-IPC-1", "IPC-1", "boot-1", datetime.datetime(2026, 11, 13, tzinfo=datetime.UTC))


class Node:
    def __init__(self, hostname, machine_identifier):
        self.hostname = hostname
        self.machine_identifier = machine_identifier


class FakeLink:
    """Stands in for MqttPublisher: connects at once, records publishes."""

    def __init__(self, name, will, on_connected):
        self.name, self.will, self.on_connected = name, will, on_connected
        self.published, self.stopped, self.aborted = [], False, False
        self.connected = threading.Event()

    def start(self):
        self.will_payload = self.will[2](1)
        self.connected.set()
        self.on_connected(1)

    def publish(self, machine_identifier, channel, payload, qos=1, wait=0.0):
        msg = system_info_pb2.AgentEventMessage()
        msg.ParseFromString(payload)
        self.published.append((machine_identifier, channel, msg))
        return True

    def stop(self):
        self.stopped = True

    def abort(self):
        self.aborted = True


class MessageTests(unittest.TestCase):
    def test_started_carries_the_previous_run_and_meets_the_backend_rules(self):
        s = session()
        msg = lc.started(s, {"classification": "unexpected_shutdown", "cause": "power_loss_or_reset", "downtimeSeconds": 412})
        payload = assert_backend_accepts(self, msg)
        self.assertEqual(msg.event_id, f"lifecycle:{s.session_id}:started")
        self.assertEqual(msg.level, "Critical")
        self.assertEqual(
            payload["previous"], {"classification": "unexpected_shutdown", "cause": "power_loss_or_reset", "downtimeSeconds": 412}
        )
        self.assertEqual(payload["bootId"], "boot-1")
        self.assertIn("unexpected_shutdown (power_loss_or_reset), down 412 s", msg.message)
        with self.assertRaises(ValueError):
            lc.started(s, {"classification": "meteor"})

    def test_stopping_will_and_online(self):
        s = session()
        stop = lc.stopping(s, reason="service_stop", initiator="operator", signal="SIGTERM")
        payload = assert_backend_accepts(self, stop)
        self.assertEqual(payload["stop"], {"reason": "service_stop", "initiator": "operator", "planned": True, "signal": "SIGTERM"})
        self.assertEqual(stop.level, "Info")
        will = lc.connection_lost(s, 2)
        self.assertEqual(assert_backend_accepts(self, will)["phase"], "connection_lost")
        self.assertEqual(will.event_id, f"lifecycle:{s.session_id}:connection_lost:2")
        self.assertEqual(will.level, "Warning")
        self.assertEqual(lc.online(s, 3).event_id, f"lifecycle:{s.session_id}:online:3")
        with self.assertRaises(ValueError):
            lc.stopping(s, reason="nap")


class StateStoreTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.path = os.path.join(self.dir, "state.json")

    def test_first_start_then_killed_then_stopped_then_power_loss(self):
        store = lc.LifecycleStateStore(self.path)
        self.assertEqual(store.previous("M1", "b1")["classification"], "first_start")

        s = lc.NodeSession("M1", "H1", "b1", lc.utc_now())
        store.begin(s)
        store.save()
        # Simulator died without a goodbye.
        prev = lc.LifecycleStateStore(self.path).previous("M1", "b1")
        self.assertEqual(prev["classification"], "agent_killed")
        self.assertEqual(prev["sessionId"], s.session_id)
        self.assertTrue(prev["sameBoot"])
        self.assertFalse(prev["cleanShutdown"])

        store.end("M1", clean=True, stop_initiator="operator")
        store.save()
        prev = lc.LifecycleStateStore(self.path).previous("M1", "b1")
        self.assertEqual((prev["classification"], prev["initiator"]), ("service_stop", "operator"))
        self.assertGreaterEqual(prev["downtimeSeconds"], 0)

        store.end("M1", clean=False, power_loss=True)
        store.save()
        prev = lc.LifecycleStateStore(self.path).previous("M1", "b2")
        self.assertEqual((prev["classification"], prev["cause"], prev["sameBoot"]), ("unexpected_shutdown", "power_loss_or_reset", False))

    def test_unreadable_marker_classifies_unknown(self):
        with open(self.path, "w") as f:
            f.write("{not json")
        self.assertEqual(lc.LifecycleStateStore(self.path).previous("M1", "b1")["classification"], "unknown")


class FleetLifecycleTests(unittest.TestCase):
    def setUp(self):
        self.path = os.path.join(tempfile.mkdtemp(), "state.json")
        self.nodes = [Node("IPC-1", "HW-IPC-1"), Node("IPC-2", "HW-IPC-2")]
        self.links = []

        def factory(name, will, on_connected):
            link = FakeLink(name, will, on_connected)
            self.links.append(link)
            return link

        self.factory = factory

    def fleet(self):
        return lc.FleetLifecycle(
            self.nodes, self.factory, lc.LifecycleStateStore(self.path), boot=("6f1d7a4e-1d1b-4a4c-9a4e-2f6d1c3b5a7e", lc.utc_now())
        )

    def test_each_node_reports_started_with_its_own_will_and_says_goodbye_on_stop(self):
        fleet = self.fleet()
        fleet.start()
        self.assertEqual([l.name for l in self.links], ["agent_IPC-1", "agent_IPC-2"])
        for link, node in zip(self.links, self.nodes, strict=True):
            self.assertEqual(link.will[:2], (node.machine_identifier, "events"))
            will = system_info_pb2.AgentEventMessage()
            will.ParseFromString(link.will_payload)
            self.assertEqual(assert_backend_accepts(self, will)["phase"], "connection_lost")
            mid, channel, msg = link.published[0]
            self.assertEqual((mid, channel), (node.machine_identifier, "events"))
            self.assertEqual(json.loads(msg.payload_json)["previous"]["classification"], "first_start")

        self.assertEqual(fleet.stop(signal="SIGTERM"), 2)
        for link in self.links:
            self.assertTrue(link.stopped)
            self.assertEqual(json.loads(link.published[-1][2].payload_json)["stop"]["reason"], "service_stop")

        # The next simulator run classifies the previous one as a graceful service stop.
        self.links.clear()
        self.fleet().start()
        self.assertEqual(json.loads(self.links[0].published[0][2].payload_json)["previous"]["classification"], "service_stop")

    def test_a_killed_simulator_is_classified_agent_killed_on_the_next_run(self):
        self.fleet().start()
        self.links.clear()
        self.fleet().start()
        self.assertEqual(json.loads(self.links[0].published[0][2].payload_json)["previous"]["classification"], "agent_killed")

    def test_power_loss_drops_the_link_and_boots_again_with_unexpected_shutdown(self):
        fleet = self.fleet()
        fleet.start()
        old_session = fleet.sessions["HW-IPC-1"].session_id
        self.assertTrue(fleet.power_loss("HW-IPC-1", duration_s=1.0))
        self.assertTrue(self.links[0].aborted)
        self.assertTrue(fleet.is_powered_off("HW-IPC-1"))
        self.assertFalse(fleet.power_loss("HW-NOPE"))
        deadline = time.time() + 5
        while len(self.links) < 3 and time.time() < deadline:
            time.sleep(0.05)
        self.assertEqual(len(self.links), 3, "the node did not boot again")
        payload = json.loads(self.links[2].published[0][2].payload_json)
        self.assertEqual(
            (payload["previous"]["classification"], payload["previous"]["cause"]), ("unexpected_shutdown", "power_loss_or_reset")
        )
        self.assertEqual(payload["previous"]["sessionId"], old_session)
        self.assertNotEqual(payload["sessionId"], old_session)
        self.assertFalse(fleet.is_powered_off("HW-IPC-1"))
        # The powered-off node said no goodbye; the other one does.
        self.assertEqual(fleet.describe()["nodes"], 2)


class WillStub:
    """Accepts one MQTT 5 connection and captures its CONNECT (with will) and PUBLISH packets."""

    def __init__(self):
        self.sock = socket.socket()
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(1)
        self.port = self.sock.getsockname()[1]
        self.connect = None
        self.publishes = []
        self.got_publish = threading.Event()
        threading.Thread(target=self._serve, daemon=True).start()

    def _serve(self):
        conn = None
        try:
            conn, _ = self.sock.accept()
            while True:
                first, body = _read_packet(conn)
                ptype = first >> 4
                if ptype == 1:
                    _, pos = _string(body, 0)
                    flags = body[pos + 1]
                    pos += 4
                    plen, pos = _varint(body, pos)
                    pos += plen
                    client_id, pos = _string(body, pos)
                    will = None
                    if flags & 0x04:
                        wplen, pos = _varint(body, pos)
                        wprops = body[pos : pos + wplen]
                        pos += wplen
                        will_topic, pos = _string(body, pos)
                        n = int.from_bytes(body[pos : pos + 2], "big")
                        will_payload = body[pos + 2 : pos + 2 + n]
                        pos += 2 + n
                        user = {}
                        i = 0
                        while i < len(wprops):
                            if wprops[i] == 0x26:
                                k, j = _string(wprops, i + 1)
                                v, i = _string(wprops, j)
                                user[k] = v
                            else:
                                raise AssertionError(f"unexpected will property 0x{wprops[i]:02x}")
                        will = {
                            "topic": will_topic,
                            "payload": will_payload,
                            "qos": (flags >> 3) & 3,
                            "retain": bool(flags & 0x20),
                            "user_props": user,
                        }
                    self.connect = {"client_id": client_id, "will": will}
                    conn.sendall(bytes([0x20, 3, 0, 0, 0]))
                elif ptype == 3:
                    qos = (first >> 1) & 3
                    topic_name, pos = _string(body, 0)
                    pid = body[pos : pos + 2] if qos else None
                    pos += 2 if qos else 0
                    plen, pos = _varint(body, pos)
                    self.publishes.append({"topic": topic_name, "payload": body[pos + plen :]})
                    if pid:
                        conn.sendall(bytes([0x40, 2]) + pid)
                    self.got_publish.set()
                elif ptype == 12:
                    conn.sendall(bytes([0xD0, 0]))
                elif ptype == 14:
                    break
        except (ConnectionError, OSError):
            pass
        finally:
            if conn is not None:
                conn.close()

    def close(self):
        self.sock.close()


class LastWillOnTheWireTests(unittest.TestCase):
    def test_connect_carries_the_nodes_last_will_with_the_agent_key(self):
        stub = WillStub()
        s = session()
        connected = []
        pub = MqttPublisher(
            "127.0.0.1",
            stub.port,
            agent_key="k-1",
            client_name="agent_IPC-1",
            will=("HW-IPC-1", "events", lambda n: lc.connection_lost(s, n).SerializeToString()),
            on_connected=lambda n: (
                connected.append(n)
                or pub.publish("HW-IPC-1", "events", lc.started(s, {"classification": "first_start"}).SerializeToString())
            ),
        )
        try:
            pub.start()
            self.assertTrue(pub.wait_connected(5.0), pub.last_error)
            self.assertTrue(stub.got_publish.wait(5.0))
        finally:
            pub.stop()
            stub.close()

        will = stub.connect["will"]
        self.assertIsNotNone(will, "CONNECT carried no will")
        self.assertEqual((will["topic"], will["qos"], will["retain"]), ("heimdall/devices/HW-IPC-1/events", 1, False))
        self.assertEqual(will["user_props"], {"x-agent-key": "k-1"})
        msg = system_info_pb2.AgentEventMessage()
        msg.ParseFromString(will["payload"])
        self.assertEqual(msg.event_id, f"lifecycle:{s.session_id}:connection_lost:1")
        self.assertEqual(connected, [1])
        started = system_info_pb2.AgentEventMessage()
        started.ParseFromString(stub.publishes[0]["payload"])
        self.assertEqual(
            (stub.publishes[0]["topic"], json.loads(started.payload_json)["phase"]), ("heimdall/devices/HW-IPC-1/events", "started")
        )


if __name__ == "__main__":
    unittest.main()
