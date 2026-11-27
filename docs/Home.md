# Heimdall Documentation Index

Welcome to the Heimdall technical documentation suite. The documentation is organized into focused, comprehensive reference manuals covering all aspects of the industrial edge platform.

---

## Architecture & Design

* [Master Sequence Diagrams Gallery](architecture/SEQUENCE_DIAGRAMS.md)
  * End-to-end visual protocol interactions (Mermaid sequence diagrams).
  * Edge telemetry ingestion, maintenance ticket lifecycle, Active Directory OU discovery, PKI certificate auto-enrollment (kiosk computer certificates), and agent command execution loops.

* [System Architecture & Data Model](architecture/SYSTEM_ARCHITECTURE.md)
  * Manufacturing plant topology and the graph-relational many-to-many (M:N) domain model.
  * Complete entity definitions, constraints, indexes, and database schema isolation (`backend` vs. `auth`).
  * Backend service layers, repository patterns, and hybrid L1/L2 caching with offline resilience.
  * Multi-tenant query isolation via Entity Framework Core Global Query Filters.

* [Identity & Computer Management Decoupling Analysis](architecture/IDENTITY_AND_COMPUTER_MANAGEMENT_DECOUPLING.md)
  * Active Directory dependency footprint and air-gapped offline operational resilience.
  * Decoupled `IIdentityDirectoryService` provider specification (Better-Auth database, LDAP, Entra ID).
  * Alternative endpoint management mechanisms: autonomous MQTT self-registration, subnet mDNS/ARP scanning, and CMDB inventory sync.

* [Edge Agent, Signed Plugins & Protocol Drivers](architecture/EDGE_AGENT_AND_PROTOCOLS.md)
  * Edge daemon lifecycle, scheduling jitter, and background worker loops.
  * Cryptographically signed plugin verification pipeline (RSA-2048) and process sandboxing (`sandboxes/{pluginId}`).
  * Secured local Extension REST API (`/api/v1/extensions/*`) and custom hardware sensor attachment to station component trees.
  * Declarative recipe JSON schema; the recipe merger, deadband evaluator and bandwidth throttler are kept as a design (not part of the running agent, which filters through the backend change gate).
  * Store-and-forward spool, AES-256-GCM encrypted at rest, drained with exponential back-off.
  * Agent lifecycle and power reports, signed command envelopes with replay protection, local API key.
  * PLC drivers: OPC UA (client and PubSub), Modbus TCP (word orders, scaling), Beckhoff TwinCAT ADS (symbols, notifications, embedded AMS router), the standalone `FB_HeimdallTelemetryBridge`, and native OS probes.

* [Predictive Maintenance, SPC Goals & Fleet Analytics](architecture/PREDICTIVE_MAINTENANCE_AND_ANALYTICS.md)
  * Fleet degradation modeling, remaining useful life (RUL) estimates, and MTBF/MTTR computations.
  * Statistical Process Control (SPC) KPI Goals: Target Mean, Upper Control Limit (UCL), and Lower Control Limit (LCL).
  * Dedicated Grafana Mass Telemetry integration and Prometheus/OData live stream exporters.

* [Security, Encryption & Compliance](architecture/SECURITY_AND_COMPLIANCE.md)
  * Industrial threat model and defense-in-depth security architecture.
  * Field-level authenticated encryption at rest via AES-256-GCM (96-bit nonces, 128-bit authentication tags).
  * Edge secrets at rest: owner-only configuration and key files, AES-256-GCM spool encryption with a DPAPI-wrapped key on Windows.
  * Signed remote command execution pipeline with fail-secure validation.
  * Production-grade Diagnostic Snapshot engine sealed with immutable SHA-256 digests.
  * Personal data kept out of the agent's file reports: the recipe watcher skips browser profiles, registry hives, shell histories and private keys; no process list is collected.
  * TISAX (VDA ISA 6.0 Level 3) and GDPR compliance control mappings and verification methods.
  * System audit trails, security event logging, and dead-letter telemetry quarantine.

* [Frontend, Real-Time PWA & Spatial UI](architecture/FRONTEND_AND_PWA.md)
  * Nuxt application architecture and Nitro BFF reverse proxying with automatic tenant header injection.
  * Descriptive Computer Science route structure and elimination of redundant `index.vue` files.
  * Global application-wide right-click context menu with viewport-safe positioning and deep domain navigation.
  * Interactive hero metric card filtering with toggle-off states, active rings, and active filter chip bars.
  * Intuitive page header click-to-reset actions clearing search queries, URL state, and refreshing live data.
  * Live maintenance ticketing Kanban board with native HTML5 drag-and-drop mechanics.
  * Real-time SignalR WebSocket hub integration (`/hubs/maintenance`) with mobile vibration notifications.
  * Offline-first Progressive Web App architecture with dual-store IndexedDB caching and background sync replay.
  * Interactive AutoCAD DXF spatial floor plan engine, vector SVG rendering, and machine handle pinning.
  * Dynamic 5-tab asset template editor with variable interpolation pipes and dynamic system tokens.
  * Keyboard-first launcher (Ctrl/Cmd+K, `/`) in the style of KRunner / Raycast: runners, keyword scopes, per-result actions, fzf-style ranking with per-user frecency, preview pane; adding a runner is described in section 7.
  * Component catalog and composable API reference (`useMaintenance`, `useLauncherProviders`, `useGlobalContextMenu`, etc.).

---

## Interface & API Reference

* [Lua Reference](api/LUA_REFERENCE.md): scripting and plugin design in one place
  * Which interface to use (server script, schedule, UI extension, browser script, agent Lua plugin, REST for external systems and reporting).
  * The three runtimes (MoonSharp on the backend and the edge agent, wasmoon in the browser): limits, libraries, dialect differences.
  * Every function of the server API (`machines`, `groupings`, `telemetry`, `tickets`, `escalation`, `tasks`, `events`, `ui`) with arguments, results, refusals, rights and dry-run behaviour; browser client scripts; the agent chapter [Lua API of the edge agent](api/LUA_AGENT_API.md).
  * Plugin design guide with a reviewer checklist, a cookbook of complete scripts, and an index of every function.
* [API & Interface Reference](api/API_REFERENCE.md)
  * REST Web API (`/api/v1/*`): Complete endpoints, query parameters, request bodies, and response JSON schemas for Stations, Controllers, Maintenance Tickets, Inventory, Dashboard, Commands, and Diagnostic Snapshots.
  * Edge Extension REST API (`/api/v1/extensions/*`): Dynamic hardware sensor registration, telemetry, and event ingestion.
  * Copia Automation Git webhook integration specification.
  * MQTT telemetry ingestion (`heimdall/devices/{id}/...` topics) and the Protobuf message contracts.
  * SignalR WebSocket Hub method signatures and client callback events.
  * Shared Data Transfer Objects (DTOs) and contract models.
  * OPC UA Server & Gateway address space hierarchy and node identifier mapping.

---

## Operational Guides

* [Developer & Operations Guide](guide/DEV_GUIDE.md)
* [Lint and format](guide/LINT_AND_FORMAT.md)
  * Monorepo directory structure and development prerequisites.
  * Local development workflow: starting PostgreSQL/Redis, running EF Core database migrations, launching the API and frontend.
  * Running the edge fleet simulator (smoke tests and continuous simulation).
  * Full-stack Docker Compose deployment instructions, service port allocations, and healthchecks.
  * Automated test execution: xUnit backend tests, Vitest frontend unit suites, Playwright browser tests.

* [User & Operator Guide](guide/USER_GUIDE.md)
* [Translating the web app](guide/TRANSLATION.md) and the [English–Hungarian glossary](guide/TRANSLATION_GLOSSARY.md)
* [Production & Staging Guide](guide/PRODUCTION_AND_STAGING_GUIDE.md)
* [Configuration Reference](guide/CONFIGURATION_REFERENCE.md): every environment variable and setting, per component
* [Administrator Guide](guide/ADMIN_GUIDE.md): roles, organisations, MFA, directory integration, PKI, kiosks, agents, monitoring
* [Edge Agent Guide](guide/EDGE_AGENT_GUIDE.md): install, connect, PLC drivers (OPC UA, PubSub, Modbus, ADS), local API, files to keep
* [Integration Guide](guide/INTEGRATION_GUIDE.md): REST with sessions or automation keys, publishing over MQTT, live events, certificate status, webhooks
* [Task Tracker Integration](guide/TASK_TRACKER_INTEGRATION.md): task board, Jira and generic trackers linked to SLA tickets; closure gate, webhooks, polling
* [Backup and Recovery](guide/BACKUP_AND_RECOVERY.md): what holds state, why the encryption key belongs to every backup, dump / restore / rehearsal
* [Troubleshooting](guide/TROUBLESHOOTING.md): symptoms, checks and fixes for the web app, sign-in, kiosks, ingestion, agents and deployment
  * Authentication, session management, and organization switching.
  * Navigating and interacting with the plant floor CAD map.
  * Monitoring edge fleet health and dispatching signed operational commands.
  * Filing, tracking, and resolving incident tickets on the Kanban board.
  * Using the mobile camera QR code scanner for rapid equipment inspection.
  * Managing equipment components and software assets in the inventory repository.

---

## PLC Program Assets

* [TwinCAT 3 POU & Interfaces](plc/)
  * `FB_HeimdallTelemetryBridge.TcPOU`: Standalone TwinCAT 3 Function Block providing lock-free atomic double-buffering.
  * `ITcoHeimdallTelemetry.TcIO`: TcOpen OOP component telemetry interface contract.

---

## Academic & Thesis Assets

* [Bachelor's Thesis Research Notes & Technical Foundations](academic/BACHELOR_THESIS_NOTES.md)
  * Comprehensive academic thesis notes: industrial background, ISA-95/Purdue Model, problem statement, edge-to-cloud telemetry architecture, fault tolerance, anti-pattern analysis, and IEEE/ACM/ISO literature citations.
