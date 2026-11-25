# Lua scripting

As the complexity of the project has become much much higher, defining a rule system for each and every aspect is crazy.
So lua scripting it is.

Feature to expose to the Lua API:
Machines
Groupings(Machines, Users, telemtry and essentially all things that can be grouped)
The telemtry API: allow for custom logic and better handling of changes
Tickets, automatic tickets should have an API too. From analytics or just SLA preventive maintanance

The goal:
Provide a safe scripting platform for plant specific rules and features to easily mold the system to the management structure of the plant at handling
Speed up development with, faster protypin and better separation of user level logic from system logic
Allow users to create their own custom logic where simpler rule-sets don't work well without using the rest API

Notes:
UI should not be replaced by lua only extended
If a feature can be made dynamic it should be

---

## Where the facts live

This file keeps the design intent above. The reference (every function, argument, return shape, refusal, right and
dry-run behaviour of the three Lua runtimes, the triggers and their context, run-as identities, schedules, the browser
sandbox, the agent's Lua plugins, a plugin design guide, a cookbook and an index) is
[`docs/api/LUA_REFERENCE.md`](../../../docs/api/LUA_REFERENCE.md), derived from the code:

| Topic | Reference section |
| --- | --- |
| Which interface (server script, schedule, UI extension, browser script, agent plugin, REST) | [1](../../../docs/api/LUA_REFERENCE.md#1-which-interface-to-use) |
| The runtimes (MoonSharp 5.2 on the server and agent, wasmoon 5.4 in the browser), limits, dialect differences | [2](../../../docs/api/LUA_REFERENCE.md#2-the-three-runtimes) |
| Conventions: refusals, ids, dates, limits, dry runs | [3](../../../docs/api/LUA_REFERENCE.md#3-conventions-shared-by-all-apis) |
| Server API: `machines`, `groupings`, `telemetry`, `tickets`, `escalation`, `tasks`, `events`, `ui`; triggers, identity, schedules | [4](../../../docs/api/LUA_REFERENCE.md#4-server-scripts) |
| Browser client scripts (`ctx`, `ui.toast`, `ui.badge`, `fmt`) | [5](../../../docs/api/LUA_REFERENCE.md#5-browser-client-scripts) |
| Agent Lua plugins | [6](../../../docs/api/LUA_REFERENCE.md#6-agent-lua-plugins) and [`docs/api/LUA_AGENT_API.md`](../../../docs/api/LUA_AGENT_API.md) |
| Designing scripts and plugins, reviewer checklist | [7](../../../docs/api/LUA_REFERENCE.md#7-plugin-design-guide) |
| Known limitations | [10](../../../docs/api/LUA_REFERENCE.md#10-known-limitations-and-open-items) |

The REST endpoints (scripts, runs, schedules, access requests, UI extensions) are in
[`docs/api/API_REFERENCE.md` 1.14](../../../docs/api/API_REFERENCE.md#114-lua-automation-apiv1lua). The in-app reference
of the scripts page is `src/frontend/web/app/utils/lua/luaApiReference.ts`; a unit test keeps it equal to the functions
registered in `Apis/*.cs`.
