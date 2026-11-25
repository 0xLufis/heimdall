"""Environment settings shared by the simulator modules (one parsing rule, one agent-key default)."""

from __future__ import annotations

import os

# Heimdall.Contracts.Security.AgentCredentials.DevelopmentKey: what a Development backend and broker accept.
DEFAULT_AGENT_KEY = "heimdall-dev-agent-key"

_TRUE = frozenset({"1", "true", "yes", "on"})
_FALSE = frozenset({"0", "false", "no", "off"})


def env_flag(name: str, default: bool) -> bool:
    """A boolean switch: 1/true/yes/on or 0/false/no/off (any case); unset, empty or anything else is `default`."""
    value = (os.environ.get(name) or "").strip().lower()
    if value in _TRUE:
        return True
    if value in _FALSE:
        return False
    return default


def agent_key(explicit: str | None = None) -> str:
    """The agent key the simulated devices present: `explicit` when given, else HEIMDALL_AGENT_KEY, else the dev key."""
    return explicit if explicit is not None else os.environ.get("HEIMDALL_AGENT_KEY", DEFAULT_AGENT_KEY)
