#!/usr/bin/env python3
"""
Agent lifecycle / power reports for the simulated IPCs (contract "heimdall.lifecycle/1", the
comment above AgentEventMessage in src/shared/Heimdall.Contracts/Protos/system_info.proto).

Mirrors the real agent (src/agent/Heimdall.Agent.Daemon/Lifecycle/LifecycleReportBuilder.cs):

  topic    heimdall/devices/{machine_identifier}/events     QoS 1, x-agent-key user property
  source   "AgentLifecycle"
  phases   started          on simulator start, with "previous" = how the node's previous simulated
                            run ended (first_start, service_stop, agent_killed, unexpected_shutdown)
           online           a node's connection came back within the same run
           stopping         graceful simulator shutdown (SIGTERM / Ctrl+C), with "stop"
           connection_lost  the MQTT last will, registered per node at connect and published by the
                            broker when the simulator dies without a goodbye

The previous-run classification comes from a small state file (SIM_LIFECYCLE_STATE, default
<tmp>/heimdall-fleet-sim/lifecycle-<dataset>.json): a node whose last run said goodbye was stopped
(service_stop), one whose run ended without it was killed (agent_killed), and a node marked by the
control API's power-loss scenario reports unexpected_shutdown / power_loss_or_reset.
"""

from __future__ import annotations

import datetime
import json
import os
import tempfile
import threading
import time
import uuid

from google.protobuf.timestamp_pb2 import Timestamp

import system_info_pb2

SCHEMA = "heimdall.lifecycle/1"
SOURCE = "AgentLifecycle"
EVENTS_CHANNEL = "events"
AGENT_VERSION = "fleet-sim-1.0"
MAX_MESSAGE_LENGTH = 1000

# Classifications and stop reasons the backend accepts (AgentLifecycleIngestor).
CLASSIFICATIONS = (
    "first_start",
    "os_shutdown",
    "service_stop",
    "agent_crash",
    "agent_killed",
    "unexpected_shutdown",
    "os_shutdown_unreported",
    "unknown",
)
STOP_REASONS = ("os_shutdown", "os_restart", "service_stop", "service_restart", "agent_fault", "unknown")


def utc_now() -> datetime.datetime:
    return datetime.datetime.now(datetime.UTC)


def iso(value: datetime.datetime | None) -> str | None:
    if value is None:
        return None
    return value.astimezone(datetime.UTC).strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_iso(value: str | None) -> datetime.datetime | None:
    if not value:
        return None
    try:
        return datetime.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=datetime.UTC)
    except ValueError:
        return None


class NodeSession:
    """One simulated agent process of one node: a new session id per simulator run."""

    def __init__(
        self,
        machine_identifier: str,
        hostname: str,
        boot_id: str,
        booted_at: datetime.datetime,
        started_at: datetime.datetime | None = None,
    ):
        self.machine_identifier = machine_identifier
        self.hostname = hostname
        self.session_id = str(uuid.uuid4())
        self.boot_id = boot_id
        self.booted_at = booted_at
        self.started_at = started_at or utc_now()
        self.connection_count = 0

    def envelope(self, phase: str, at: datetime.datetime) -> dict:
        return {
            "schema": SCHEMA,
            "phase": phase,
            "sessionId": self.session_id,
            "bootId": self.boot_id,
            "agentVersion": AGENT_VERSION,
            "processStartedAtUtc": iso(self.started_at),
            "osBootedAtUtc": iso(self.booted_at),
            "atUtc": iso(at),
        }


def _message(
    session: NodeSession, event_id: str, level: str, text: str, at: datetime.datetime, payload: dict
) -> system_info_pb2.AgentEventMessage:
    ts = Timestamp()
    ts.FromDatetime(at.astimezone(datetime.UTC).replace(tzinfo=None))
    return system_info_pb2.AgentEventMessage(
        machine_identifier=session.machine_identifier,
        hostname=session.hostname,
        event_id=event_id,
        source=SOURCE,
        level=level,
        message=text[:MAX_MESSAGE_LENGTH],
        timestamp=ts,
        payload_json=json.dumps(payload, separators=(",", ":")),
    )


_CLASSIFICATION_LEVEL = {
    "unexpected_shutdown": "Critical",
    "agent_crash": "Error",
    "agent_killed": "Warning",
    "os_shutdown_unreported": "Warning",
    "unknown": "Warning",
}


def started(session: NodeSession, previous: dict, at: datetime.datetime | None = None) -> system_info_pb2.AgentEventMessage:
    """The start report; `previous` is the contract's "previous" object (classification required)."""
    if previous.get("classification") not in CLASSIFICATIONS:
        raise ValueError(f"unknown classification {previous.get('classification')!r}")
    at = at or utc_now()
    payload = session.envelope("started", at)
    payload["previous"] = {k: v for k, v in previous.items() if v is not None}
    text = f"Agent started. Previous run: {previous['classification']}"
    if previous.get("cause"):
        text += f" ({previous['cause']})"
    if previous.get("downtimeSeconds") is not None and previous["classification"] != "first_start":
        text += f", down {previous['downtimeSeconds']} s"
    if previous.get("reason"):
        text += f" - {previous['reason']}"
    level = _CLASSIFICATION_LEVEL.get(previous["classification"], "Info")
    return _message(session, f"lifecycle:{session.session_id}:started", level, text, at, payload)


def stopping(
    session: NodeSession,
    reason: str = "service_stop",
    initiator: str = "operator",
    signal: str = "SIGTERM",
    detail: str | None = None,
    at: datetime.datetime | None = None,
) -> system_info_pb2.AgentEventMessage:
    """The best-effort goodbye on a graceful stop."""
    if reason not in STOP_REASONS:
        raise ValueError(f"unknown stop reason {reason!r}")
    at = at or utc_now()
    payload = session.envelope("stopping", at)
    payload["stop"] = {
        k: v
        for k, v in {
            "reason": reason,
            "initiator": initiator,
            "initiatedBy": None,
            "planned": True,
            "signal": signal,
            "detail": detail,
        }.items()
        if v is not None
    }
    level = "Error" if reason == "agent_fault" else "Warning" if reason == "unknown" else "Info"
    text = f"Agent stopping: {reason} (initiator {initiator}, via {signal})" + (f" - {detail}" if detail else "")
    return _message(session, f"lifecycle:{session.session_id}:stopping", level, text, at, payload)


def connection_lost(session: NodeSession, connection: int, at: datetime.datetime | None = None) -> system_info_pb2.AgentEventMessage:
    """The MQTT last will: built when the connection opens, published by the broker when it is lost."""
    at = at or utc_now()
    return _message(
        session,
        f"lifecycle:{session.session_id}:connection_lost:{connection}",
        "Warning",
        "Agent connection lost without a goodbye (agent crash, power loss, OS crash or network outage; the next start report tells which)",
        at,
        session.envelope("connection_lost", at),
    )


def online(session: NodeSession, connection: int, at: datetime.datetime | None = None) -> system_info_pb2.AgentEventMessage:
    """The same process reconnected (clears an earlier connection_lost)."""
    at = at or utc_now()
    return _message(
        session, f"lifecycle:{session.session_id}:online:{connection}", "Info", "Agent reconnected", at, session.envelope("online", at)
    )


# ---------------------------------------------------------------------------------------------- state


def default_state_path(dataset: str) -> str:
    return os.environ.get("SIM_LIFECYCLE_STATE") or os.path.join(tempfile.gettempdir(), "heimdall-fleet-sim", f"lifecycle-{dataset}.json")


class LifecycleStateStore:
    """
    The session markers of the simulated agents, one JSON file for the fleet:

      {machine_identifier: {sessionId, bootId, bootedAtUtc, startedAtUtc, lastSeenAliveAtUtc,
                            cleanShutdown, stopReason, powerLoss}}

    Written at start (cleanShutdown false), on heartbeat (`touch`) and on a graceful stop, like the
    agent's session marker (AgentSessionTracker).
    """

    def __init__(self, path: str | None):
        self.path = path
        self.lock = threading.Lock()
        self.records: dict[str, dict] = self._load()

    def _load(self) -> dict[str, dict]:
        if not self.path or not os.path.exists(self.path):
            return {}
        try:
            with open(self.path, encoding="utf-8") as f:
                data = json.load(f)
            return data if isinstance(data, dict) else {}
        except (OSError, ValueError):
            return {"__unreadable__": {}}

    def save(self) -> None:
        if not self.path:
            return
        with self.lock:
            os.makedirs(os.path.dirname(self.path) or ".", exist_ok=True)
            tmp = f"{self.path}.tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump({k: v for k, v in self.records.items() if not k.startswith("__")}, f, indent=1)
            os.replace(tmp, self.path)

    def previous(self, machine_identifier: str, boot_id: str, now: datetime.datetime | None = None) -> dict:
        """The contract's "previous" object for this node's last run."""
        now = now or utc_now()
        if "__unreadable__" in self.records:
            return {"classification": "unknown", "initiator": "unknown", "reason": "simulator session marker unreadable"}
        rec = self.records.get(machine_identifier)
        if not rec:
            return {"classification": "first_start", "initiator": "none"}
        ended = parse_iso(rec.get("endedAtUtc")) or parse_iso(rec.get("lastSeenAliveAtUtc"))
        downtime = int((now - ended).total_seconds()) if ended else None
        base = {
            "sessionId": rec.get("sessionId"),
            "bootId": rec.get("bootId"),
            "agentVersion": rec.get("agentVersion"),
            "startedAtUtc": rec.get("startedAtUtc"),
            "lastSeenAliveAtUtc": rec.get("lastSeenAliveAtUtc"),
            "endedAtUtc": rec.get("endedAtUtc"),
            "cleanShutdown": bool(rec.get("cleanShutdown")),
            "sameBoot": rec.get("bootId") == boot_id,
            "downtimeSeconds": downtime if downtime is None or downtime >= 0 else 0,
        }
        if rec.get("powerLoss"):
            return {
                **base,
                "classification": "unexpected_shutdown",
                "cause": "power_loss_or_reset",
                "initiator": "none",
                "planned": False,
                "sameBoot": False,
                "reason": "simulated power loss",
            }
        if rec.get("cleanShutdown"):
            return {**base, "classification": "service_stop", "initiator": rec.get("stopInitiator") or "operator", "planned": True}
        return {
            **base,
            "classification": "agent_killed",
            "initiator": "unknown",
            "planned": False,
            "reason": "the simulator ended without a goodbye",
        }

    def begin(self, session: NodeSession) -> None:
        self.records[session.machine_identifier] = {
            "sessionId": session.session_id,
            "bootId": session.boot_id,
            "agentVersion": AGENT_VERSION,
            "startedAtUtc": iso(session.started_at),
            "lastSeenAliveAtUtc": iso(utc_now()),
            "endedAtUtc": None,
            "cleanShutdown": False,
        }
        self.records.pop("__unreadable__", None)

    def touch(self, machine_identifier: str) -> None:
        rec = self.records.get(machine_identifier)
        if rec is not None:
            rec["lastSeenAliveAtUtc"] = iso(utc_now())

    def end(self, machine_identifier: str, clean: bool, stop_initiator: str | None = None, power_loss: bool = False) -> None:
        rec = self.records.get(machine_identifier)
        if rec is None:
            return
        rec["endedAtUtc"] = iso(utc_now())
        rec["cleanShutdown"] = clean
        rec["stopInitiator"] = stop_initiator
        rec["powerLoss"] = power_loss


# ---------------------------------------------------------------------------------------------- fleet


def host_boot() -> tuple:
    """(boot id, booted at) of the machine running the simulator; the simulated IPCs share it."""
    boot_id = None
    try:
        with open("/proc/sys/kernel/random/boot_id", encoding="ascii") as f:
            boot_id = f.read().strip()
    except OSError:
        pass
    booted_at = utc_now()
    try:
        with open("/proc/uptime", encoding="ascii") as f:
            booted_at = utc_now() - datetime.timedelta(seconds=float(f.read().split()[0]))
    except (OSError, ValueError, IndexError):
        pass
    return boot_id or str(uuid.uuid4()), booted_at.replace(microsecond=0)


class FleetLifecycle:
    """
    Lifecycle reporting for every simulated node. Each node gets its own MQTT connection (like one
    agent process): it carries the node's last will and its started / online / stopping reports, so a
    killed simulator produces one connection_lost per node, published by the broker.

    `publisher_factory(client_name, will, on_connected)` creates the connection (an MqttPublisher);
    tests pass a fake.
    """

    def __init__(self, nodes, publisher_factory, store: LifecycleStateStore, boot: tuple | None = None):
        self.nodes = {n.machine_identifier: n for n in nodes}
        self.publisher_factory = publisher_factory
        self.store = store
        host_boot_id, self.booted_at = boot or host_boot()
        self.host_boot_id = host_boot_id
        self.sessions: dict[str, NodeSession] = {}
        self.links: dict[str, object] = {}
        self.boot_ids: dict[str, tuple] = {}
        self.powered_off: dict[str, float] = {}
        self.reports_sent = 0
        self.lock = threading.Lock()

    def _boot_of(self, machine_identifier: str) -> tuple:
        if machine_identifier not in self.boot_ids:
            self.boot_ids[machine_identifier] = (
                str(uuid.uuid5(uuid.UUID(self.host_boot_id) if _is_uuid(self.host_boot_id) else uuid.NAMESPACE_OID, machine_identifier)),
                self.booted_at,
            )
        return self.boot_ids[machine_identifier]

    def _publish(self, link, session: NodeSession, message, wait: float = 0.0) -> bool:
        ok = bool(link.publish(session.machine_identifier, EVENTS_CHANNEL, message.SerializeToString(), qos=1, wait=wait))
        if ok:
            self.reports_sent += 1
        return ok

    def start_node(self, machine_identifier: str) -> NodeSession:
        """Starts one node's simulated agent: new session, start report with the previous run, last will."""
        node = self.nodes[machine_identifier]
        boot_id, booted_at = self._boot_of(machine_identifier)
        session = NodeSession(machine_identifier, node.hostname, boot_id, booted_at)
        previous = self.store.previous(machine_identifier, boot_id)
        self.store.begin(session)

        def will(connection: int) -> bytes:
            session.connection_count = connection
            return connection_lost(session, connection).SerializeToString()

        holder = {}

        def on_connected(connection: int) -> None:
            link = holder["link"]
            message = started(session, previous) if connection == 1 else online(session, connection)
            self._publish(link, session, message)

        link = self.publisher_factory(f"agent_{node.hostname}", (machine_identifier, EVENTS_CHANNEL, will), on_connected)
        holder["link"] = link
        with self.lock:
            self.sessions[machine_identifier] = session
            self.links[machine_identifier] = link
        link.start()
        return session

    def start(self) -> None:
        for machine_identifier in self.nodes:
            self.start_node(machine_identifier)
        self.store.save()

    def heartbeat(self) -> None:
        """Records that the running nodes are alive (their session markers' lastSeenAlive)."""
        now = time_now()
        for machine_identifier in list(self.sessions):
            if self.powered_off.get(machine_identifier, 0) <= now:
                self.store.touch(machine_identifier)
        self.store.save()

    def stop(self, reason: str = "service_stop", initiator: str = "operator", signal: str = "SIGTERM", wait: float = 2.0) -> int:
        """Graceful stop: a goodbye per running node, then a normal disconnect (the broker discards the wills)."""
        said = 0
        with self.lock:
            items = list(self.links.items())
        for machine_identifier, link in items:
            session = self.sessions[machine_identifier]
            if machine_identifier in self.powered_off:
                continue
            if self._publish(link, session, stopping(session, reason=reason, initiator=initiator, signal=signal), wait=wait):
                said += 1
            self.store.end(machine_identifier, clean=True, stop_initiator=initiator)
            try:
                link.stop()
            except Exception:
                pass
        self.store.save()
        return said

    def power_loss(self, machine_identifier: str, duration_s: float = 30.0) -> bool:
        """
        Simulated power cut of one node: its connection drops without a goodbye (the broker publishes
        its last will), it stays dark for `duration_s`, then boots again with a new boot id and reports
        started / unexpected_shutdown (power_loss_or_reset). Returns False for an unknown node.
        """
        link = self.links.get(machine_identifier)
        if link is None:
            return False
        self.store.end(machine_identifier, clean=False, power_loss=True)
        self.store.save()
        self.powered_off[machine_identifier] = time_now() + max(1.0, duration_s)
        link.abort()

        def boot_again():
            self.boot_ids[machine_identifier] = (str(uuid.uuid4()), utc_now().replace(microsecond=0))
            self.powered_off.pop(machine_identifier, None)
            self.start_node(machine_identifier)
            self.store.save()

        timer = threading.Timer(max(1.0, duration_s), boot_again)
        timer.daemon = True
        timer.start()
        return True

    def is_powered_off(self, machine_identifier: str) -> bool:
        return self.powered_off.get(machine_identifier, 0) > time_now()

    def describe(self) -> dict:
        connected = sum(1 for link in self.links.values() if getattr(link, "connected", None) is not None and link.connected.is_set())
        return {
            "enabled": True,
            "nodes": len(self.links),
            "connected": connected,
            "powered_off": sorted(m for m in self.powered_off if self.is_powered_off(m)),
            "reports_sent": self.reports_sent,
            "state_file": self.store.path,
        }


def time_now() -> float:
    return time.monotonic()


def _is_uuid(value: str) -> bool:
    try:
        uuid.UUID(value)
        return True
    except (ValueError, TypeError):
        return False
