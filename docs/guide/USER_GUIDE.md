# Heimdall User & Operator Guide

This guide describes the user interface, operational workflows, and features available in the Heimdall Web Dashboard.

---

## 1. Access & Navigation

### 1.1 Authentication & Session
1. Navigate to the web application URL (e.g., `http://localhost:3000` or production URL).
2. Enter your credentials or authenticate via configured identity providers (Active Directory, Entra ID, or local account). For fresh local development environments, a default administrator is automatically provisioned:
   * **Username / Email**: `admin@heimdall.dev` (or `admin`)
   * **Password**: `AdminPassword123!`
3. Upon login, the active organization is loaded based on your assigned permissions (`admin`, `engineer`, `technician`, `operator`).
4. To switch organizations (if you belong to multiple plants or production floors), click your organization name in the top navigation bar and choose from the dropdown menu.

### 1.2 Sidebar Navigation Structure
Heimdall groups features into 4 distinct functional domains:
* **Management**:
  * **Overview**: Real-time high-level plant metrics and active issues.
  * **Tickets**: Real-time maintenance Kanban board and incident tracker.
  * **Delegations**: Preferred technician assignments, absence coverage, and escalation tiers (`/dashboard/delegations`).
  * **Machines & Lines**: Machinery catalog, line classifications, and machine groups (`/dashboard/machines`, `/dashboard/machine-groups`). The machine-group tree shows every level (business unit, project, line, sub-line, cell ...); a group carries its type, member machines, dedicated machine types (taken from the fleet's machines) and owning organisation (only platform administrators can change the owner; other users' groups belong to their active organisation). Deleting a group asks for confirmation; its sub-groups move up one level.
  * **Inventory**: Differentiated serialized parts and bulk stock items with component tree visualization.
  * **Fleet (Clients)**: Edge controller status, live telemetry cards, and remote quick view.
  * **Plant Map**: Interactive CAD floor plan with spatial anchor sync.
* **Data**:
  * **Analytics**: Fleet analytics summary, anomaly detection trends, KPI builder, and Grafana mass telemetry.
  * **Telemetry Hub**: Recipe assignments, live streams, templates, and dynamic collection rules.
* **Maintenance**:
  * **System Status & Diagnostics**: Agent spooler diagnostics, diagnostic snapshots, and system health.
  * **Audit Logs**: Immutable event audit logging for NIS2 and TISAX compliance.
* **Settings**:
  * **Governance & Access Control**: Better-Auth security groups, user management, and organizational hierarchy.
  * **Help & Documentation**: Integrated platform developer and user manuals.

### 1.3 Universal Keyboard Shortcuts (FMFD)
Heimdall includes global keyboard shortcuts accessible from any dashboard screen:
* **`/`**: Immediately focuses the top FMFD search bar.
* **`Ctrl+Space`**: Opens the IntelliSense directive recommendation menu (`@`, `#`, `!`).
* **`Ctrl+P`**: Launches the Global OmniSearch dialog popup.
* **`Tab`**: Autocompletes the selected token or search candidate.
* **`ArrowDown` / `ArrowUp`**: Navigates active suggestion lists.
* **`Escape`**: Closes active search dialogs or resets input focus.

---

## 2. Interactive Plant Floor Map (`/dashboard/map`)

The Plant Map enables operators to visually locate production equipment and inspect machine health directly on architectural factory drawings.

### 2.1 Navigation & Controls
* **Pan**: Click and drag on any empty space within the canvas.
* **Zoom**: Use the mouse scroll wheel or on-screen zoom buttons (`+` / `-`).
* **Reset View**: Click the center button to frame the entire production hall.
* **Floor Plan Selector**: Use the dropdown at the top right to switch between different drawing layers (e.g., `Production Hall`, `Line 01 Alpha`, `Line 02 Welding`).

### 2.2 Inspecting a Production Station
1. Stations appear as vector machine blocks with status indicator rings:
   * **Green**: Controller online, no active alerts.
   * **Amber / Yellow**: Warning status (e.g., high memory load, low free disk).
   * **Red**: Critical alarm or open high-priority maintenance ticket.
   * **Gray**: Edge controller offline.
2. Click any station block or CAD entity to open its summary card:
   * Displays the station code (e.g., `LINE-01-OP10`).
   * Lists controlling edge PCs and their current IP addresses.
   * Shows active maintenance tickets and cycle time targets.
   * **Spatial Anchor Auto-Scroll**: Selecting an entity automatically scrolls the right-hand **Spatial Anchors** sidebar directly to center the matching Client PC card with visual ring highlighting.
   * Provides quick links to open the full asset inspector or file a ticket.

### 2.3 Pinning New Stations to Drawings
1. In editing mode, click an unmapped machine block on the CAD layout.
2. Enter the official **Station Code** (e.g., `LINE-04-OP40`).
3. Select the managing **Edge Controller** from the list of registered PCs.
4. Click **Save Pin Assignment**. The link is persisted and synchronized immediately.

---

## 3. Fleet Controller Monitoring (`/dashboard/clients`)

The Fleet view monitors all industrial PCs (IPCs), Soft-PLCs, and edge compute nodes.

### 3.1 Live Grid & Metrics
* **Heartbeat & Status**: The status indicator pulses green when a node has reported within its expected heartbeat window.
* **Resource Gauges**: Live CPU utilization, RAM usage percentage, and primary OS drive free space.
* **Network & Driver Details**: Displays reported MAC addresses, active IP, and whether the industrial real-time network driver (e.g. TwinCAT `TcRTEthernet` or dedicated RT-NIC adapter) is bound.

### 3.2 Dispatching Remote Commands
1. Click the action menu (`...`) on any controller card and select **Dispatch Command**.
2. Select the command type:
   * `UPDATE_CONFIG`: Update the sampling interval and/or the agent's trust bundle (tick what to change; *Load Heimdall bundle* fills in the current trusted CAs). Only the ticked settings change on the agent.
   * `FILE_CHECK`: Request a file integrity verification of PLC boot projects.
   * `APPLY_RECIPE`: Push an updated telemetry collection recipe.
3. The command is cryptographically signed and queued for execution on the target daemon.

---

## 4. Maintenance Ticketing & Kanban Board (`/dashboard/tickets`)

The maintenance module coordinates repairs, parts replacements, safety escalations, and calibration sign-offs across the production floor.

### 4.1 8-Stage Kanban Status Columns & Drag-and-Drop
* **Point-of-Click Drag-and-Drop**: Operators can pick up ticket cards from anywhere on the card surface without sudden jumping or corner snapping. Dragging tickets across status columns updates their operational status in real time.
* **`Open`**: Newly reported incidents awaiting technician assignment.
* **`In Progress`**: Active repair or diagnostics by a designated technician.
* **`Pending Parts`**: Work paused awaiting replacement components from warehouse stock.
* **`Escalated`**: Safety-critical lockouts (e.g., dual-channel safety relay desynchronization, light curtain muting timeout).
* **`Escalated External`**: Escalated to external tier-3 vendors or enterprise teams (e.g., SAP MES RFC dropout).
* **`Closure Pending`**: Maintenance complete, awaiting formal calibration verification or outside AOK sign-off.
* **`Resolved`**: Verified operational, fully documented, and cleared for production.
* **`Closed Unresolved`**: Ticket retired without corrective action (e.g., duplicate, obsolete equipment).

### 4.2 Error Template Catalog
Operators can select from predefined error templates covering:
- **Motion & Drive**: Axis position divergence, servo torque limit exceeded.
- **Safety Systems**: Light curtain muting desync, E-stop dual channel violation.
- **Fieldbus & Networks**: SAP MES RFC dropout, PROFINET bus fault.
- **Vision & Optics**: AOI blob rejection spike, telecentric lens strobe lag.
- **Dispensing & Joining**: Gap filler nozzle pressure sag, screwdriver torque-angle window violation, NC servo press envelope error.

### 4.3 Composable Action QR Codes & Camera Scanner
- **QR Label Generation**: Click **Generate Machine QR** to create composable action QR codes (`report-incident`, `inspect-machine`, `claim-ticket`) for specific machines, lines, or tickets. Rendered as crisp, pure SVG graphics ready for printing.
- **Mobile Camera Scanner**: Tap **Scan QR** in the navigation bar to scan physical equipment labels and instantly open the relevant machine's maintenance timeline.

### 4.4 Technician Delegation & Shift Attendance
- **Shift Attendance**: Shift leaders can mark technicians absent (`Sick`, `Emergency`, `Vacation`, `Training`) and designate backup personnel.
- **Technician Dedication**: Group leaders and engineering managers dedicate engineers to specific technologies (`Milling`, `Pressing`, `AOI`), lines, or individual machines.
- **Attendance Inheritance**: Tickets auto-assign to preferred technicians, seamlessly routing to backups when primary personnel are marked absent or out of office.

---

## 5. Inventory & Asset Management (`/dashboard/inventory`)

Heimdall delivers an industrial-grade, segmented inventory and provisioning platform built for factory maintenance, warehouse managers, and plant operations:

### 5.1 Six Dedicated Workspace Modes
1. **Warehouse Inventory (`/dashboard/inventory`)**:
   * Unified catalog of serialized discrete assets and bulk consumable hardware.
   * Real-time stock alerts (`optimal`, `low_stock`, `out_of_stock`).
   * Dynamic safety buffers with scalar floating multipliers (`effectiveMinQuantity = minQuantity * minQuantityScalar`).
   * Wear factor depreciation calculator (`estimatedResellPriceEur = basePriceEur * (1 - wear%)`).
2. **Dedicated Provisioning Station (`PartProvisioningStation.vue`)**:
   * Interactive workshop terminal for fast part lookup, wear inspection, and one-click dispatching.
   * **Mandatory Cost Center Allocation (Strict OR Relation)**: Enforces tagging with at least one target (**Production Line OR Project OR Department**); an AND relation is explicitly not required.
   * Supports work order ticket referencing and maintenance note tracking.
   * Instant printable dispatch slips and audit confirmation.
3. **Asset Templates & Blueprints (`AssetTemplatesManager.vue`)**:
   * Reusable object-oriented blueprint templates with inheritance (`extendsTemplateId`).
   * Sequential custom identifier generation schemes (e.g. `IPC-{number}`, `CAM-{number}`).
   * Dynamic schema builder (`CreateEditTemplateModal.vue`) defining required instance fields (serial numbers, firmware builds, storage bins).
4. **Machine Spare Parts Policies (`SparePartsPolicyManager.vue`)**:
   * Intelligent coverage calculation matching active machine counts and fractional ratios (e.g., 0.25 = 1 spare per 4 running machines).
   * Budgetary and quantity upper bound ceilings.
   * Coverage status classification (`covered`, `shortage`, `critical`, `surplus`).
5. **Production Machines & Installed Components (`DashboardInventoryTable.vue`)**:
   * Machine-level installed components, CAD station hierarchies, and on-demand modal tree visualization.
6. **Audit Ledger (`PartAuditLogDrawer.vue`)**:
   * Immutable chronological trace of all part intakes, scrap operations, usage dispatches, and cost center allocations.

### 5.2 Multi-Currency Valuation & Global Hero KPIs
* Real-time exchange rates (Base: EUR) converting instantly to **HUF**, **USD**, and **GBP**.
* Hero metric overview tracking total holding valuation, stock counts, operational health, and critical spare shortages.

### 5.3 Automated AI Document Import & Code Scanner
* **AI Machine BOM Import**: Uses LLM/ChatGPT parsing to ingest raw BOM text or structured JSON and automatically provision parent assemblies and child modular components.
* **Integrated Code Scanner**: Fast QR and barcode lookup for rapid stock verification and mobile-friendly parts provisioning.

---

## 6. Production Machines & Lines (`/dashboard/machines`)

The dedicated Machines module provides multi-dimensional visualization of the factory floor:

### 6.1 Three Distinct Operational Views
1. **Cards of Machines**: Grid view of individual production stations with real-time controller status, cycle time metrics, assigned technicians, and quick actions.
2. **Cards of Lines**: High-level line groupings (e.g., Line 01 Body Assembly Alpha, Line 06 Battery Module Line) with collapsible station tables showing sequence order, operations (OP10, OP20), and controllers.
3. **Technologies View**: Grouped by industrial discipline:
   * **Assembly**: Mechanical assembly, fitting, and transfer stations.
   * **Test**: End-of-line testing cells, electrical safety, and functional testers.
   * **SMT**: Surface-mount placement, reflow ovens, and solder paste printers.
   * **Welding**: Robotic welding cells, laser joining, and ultrasonic welders.
   * **Fastening**: Screwing stations and torque-angle controlled press cells.
   * **Dispensing**: 2K thermal paste dispensers and gasket gluing stations.
   * **Robotics**: 6-axis articulated robots, AGVs, and high-bay palletizers.

---

## 7. FMFD: Find My Field Data (OmniSearch 2.0)

The top navigation search bar is powered by FMFD ("Find My Field Data"), an intelligent tokenizer and directive search engine modeled after modern code intelligence language servers:

### 7.1 Directives & Tag Syntax
* **`@` for Technology**: Filters by discipline (`@Assembly`, `@Test`, `@SMT`, `@Welding`, `@Fastening`, `@Dispensing`, `@Robotics`).
* **`#` for Equipment Status**: Filters by operational state (`#inmachine`, `#instorage`, `#underrepair`, `#online`, `#offline`).
* **`!` for Urgency/Priority**: Filters by incident criticality (`!critical`, `!high`, `!medium`, `!low`).

### 7.2 Keyboard Triggers & Navigation
* **`/` Shortcut**: Focuses the FMFD bar from anywhere in the app without clicking.
* **`Ctrl+Space` IntelliSense**: Forces the recommendation popup open at any cursor position.
* **`Ctrl+P` Global Modal**: Opens the centralized FMFD search modal across all plant assets.
* **`Tab` Autocomplete**: Instantly expands the currently selected directive token into the search box.
* **`ArrowDown` / `ArrowUp`**: Navigates the dropdown items; `ArrowDown` also re-summons recommendations if closed while input is empty.
* **Fuzzy Ranking**: Instant sub-millisecond matching across station names, serial numbers, IP addresses, models, and parts.

---

## 8. Telemetry Recipe Configuration & Policy Engine (`/dashboard/telemetry/configure`)

The Telemetry Policy Engine governs which telemetry collection recipes are automatically assigned to Edge PCs across factory Organizational Units (OUs) and tags:

### 8.1 Rule Structure
* **OU Rules**: Target PCs residing in specific Active Directory / plant OUs (e.g., `OU=Welding,OU=Plant01`).
* **Tag Rules**: Target PCs tagged with specific operational labels (e.g., `CriticalAxis`, `VisionStrobe`).
* **Target Recipe**: The JSON telemetry recipe pushed to matched Edge daemons (specifying metric sampling rates, PLC adapters, and spooler quotas).

### 8.2 Drag-and-Drop Priority Reordering
* Each rule card features a dedicated **`GripVertical`** handle on its left edge.
* **Point-of-Click Anchoring**: Dragging cards anchors smoothly to the click point without jumping to the corner.
* **Real-Time Priority Indexing**: Dropping a card recalculates priorities into a strict 1-based sequential ordering (`#1`, `#2`, `#3`...).
* **Policy Persistence**: Reordered policies are automatically persisted to the database and pushed to connected edge nodes.
* **Deterministic Conflict Resolution**: Higher priority rules (`#1` evaluated first) supersede lower priority rules when a controller satisfies multiple conditions.

---

## 9. Governance, System Roles & User Settings

### 9.1 System Administration Roles
* **`SystemAdmin`**: Complete platform god user; bypasses all permission constraints and can configure pseudo-IT admin role inheritance.
* **`HeimdallAdmin`**: OT platform administrator managing platform settings, telemetry pipelines, and security mappings.
* **`ITAdmin`**: IT infrastructure administrator authoritative for Active Directory / Entra ID OU approvals and PKI certificate authorities.
* **`EngineeringAdmin`**: Engineering technical administrator managing users, functional engineering configurations, recipes, and machine profiles from the application UI (strictly segregated from production management).

### 9.2 Plant Engineering Roles
* **`PlantDirector`**: Executive plant read access and final sign-off authority for line stops and capital allocation.
* **`PlantEngineeringManager` & `SeniorEngineeringManager`**: Engineering department leadership.
* **`GroupLeader`**: Technology or line group supervisor managing technician dedication and schedules.
* **`Engineer` & `Technician`**: Automation, controls, and maintenance professionals executing work orders and repairs.
* **`OperativePlanner`**: Line planning managers responsible for requesting and authorizing scheduled line stops.

### 9.3 User Profile Card & Account Settings (`/dashboard/settings`)
* View assigned roles, job title, department, and active organization in the persistent sidebar user card.
* Navigate to `/dashboard/settings` to update MFA verification preferences, presence indicators, and personal interface settings.
* Manage Active Directory OU approvals (`/dashboard/security-groups`) to safely onboard edge controllers.

### 9.4 Certificates & Trust (`/dashboard/admin/pki`)
IT administrators (Settings → **Certificates & Trust**):
* **Heimdall issuing CA**: subject, issuer, validity (expiry colour-coded), thumbprint; download the CA certificate or the trust bundle (every trusted CA, the file agents use as `TrustedCaCertificatesPem`).
* **New self-signed root**: replaces the active CA after a confirmation; the previous CA stays trusted (Superseded).
* **Subordinate to an enterprise CA**: *Generate CSR* (the key stays on the server), have it signed by AD CS (`SubCA` template), paste the signed certificate and the chain up to the root, *Import signed certificate*.
* **Trust store**: add AD / other CA certificates (PEM, several blocks at once), disable a CA to stop trusting it, enable it again. Rows are kept for the audit trail.
* **Distribute the trust bundle to agents** (system governance roles): queues the current bundle for every agent of the active organisation (system administrators: optionally every organisation). Do this after a new root, a subordinate CA or a trust store change.
* **Issued certificates**: issue a computer (hostname, machine identifier) or user (UPN, e-mail) certificate, optionally from a CSR; without a CSR the key is shown once as a `.p12` with its password. Revoke with a second click. Heimdall publishes no CRL; revocation is enforced by Heimdall's own validation.
