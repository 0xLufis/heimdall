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
  * **Delegations**: Preferred technician assignments, absence coverage, and escalation tiers (`/dashboard/delegations`); **Personnel Groups** and the **Dedications** board next to it (section 4.5).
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

### 1.2.1 How pages show dates, names and access

* **Dates and times** read the same everywhere, in your browser's time zone with a 24-hour clock: `2026-11-22` for a day, `2026-11-22 17:34` for a moment, `17:34` (or `17:34:08`) where only the time matters. Places that already say "5 min ago" keep doing so. Charts keep their compact axis labels, and day headings in calendars and heat maps keep the weekday.
* **Names, not identifiers**: roles show their catalogue name ("Plant Engineering Manager", not `plant_engineering_manager`), status and type values read as words ("In progress", "CNC machining", "Hand off"). Where the data only carries an id (for example the line of a station in the launcher), it is shown shortened and labelled as an id (`Line id de30de30…`, the full id as tooltip) rather than passed off as a name.
* **No access**: when your role may not open a page, the page says so with the roles that may, and offers the way back, instead of showing empty or default data. Where you may read but not change something, a *Read only* note says why, and the edit buttons are locked with the same reason as tooltip. On *Users* you see a role either as a badge (you cannot change it, the tooltip says why) or as a picker. Picking another role in the picker saves nothing yet: a dialog names the person and the old and new role, and only *Change role* saves it (*Cancel* keeps the old role).
* **Language**: English or Hungarian (*Magyar*), chosen with the globe in the header or in *Settings*; the station terminal and the QR phone page have their own *EN HU* button, so an operator without an account can switch. The choice is kept in this browser; a Hungarian browser starts in Hungarian. Translated so far: the menu and breadcrumb, tickets, inventory and the station terminal; other pages are still English. Ticket titles, comments, names and most server messages are shown as written.
* **On a phone** the breadcrumb shows a back arrow and the current page only; tables such as *Users* stack each row into a labelled block; the template studio shows one panel at a time behind the tabs *List*, *Designer* and *Sandbox* (picking a template in the list opens its designer).

### 1.3 Universal Keyboard Shortcuts

Heimdall includes global keyboard shortcuts accessible from any dashboard screen:

* **`Ctrl+K`** (macOS **`Cmd+K`**): Opens the launcher (section 7) from anywhere, also from inside a text field. Pressed again while it is open, it selects the input.
* **`/`**: Opens the launcher when no text field has focus.
* **`Escape`**: Closes the launcher's action panel, then the launcher; focus returns to where it was. It also closes
  the tickets page's side panel, the task board's *New task* form and the inventory side sheets, each returning the
  focus to the control that opened it.
* **Task board**: *New task* moves the focus into the title; Enter in the title creates the task.
* **Tickets list**: Tab reaches each row's ticket number, a link (Enter opens the ticket, Ctrl+Enter or a middle click
  opens it in a new tab).
* Inside the launcher, **`?`** lists every keyword and shortcut.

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
* **A Closed ticket is reopened before anyone takes it again**: reserving (*Reserve*, *Claim / Self-Assign*), the QR pick-up (*Scan & Pickup*, *Log Scene Arrival*, the kiosk's *Check in* code) and *Pending* are not offered on a Closed ticket; the ticket page says *The ticket is closed. Reopen it to claim it or log an arrival.*, and the kiosk's QR code of a closed ticket only opens it on a phone. If someone closes the ticket while you act on it, the refusal says to reopen it first (status change, e.g. *Reopen*).

### 4.1.1 Finding, opening and reporting tickets

* **The list comes first**: the summary is one line (open, critical, pending, escalated, SLA); *Show tiles & analytics* opens the metric tiles and the stoppage analytics, and the page remembers the choice in this browser. The tag filter sits on one line above the list.
* **The page keeps its state in the address**: the view (List, Kanban, Resolved Log), the search, the selected tags, the metric tile filter, Split and the ticket open in the side panel. Back from a ticket, a reload or a shared link returns to the same board.
* **Search**: the list and the kanban board have the same search box (number, title, station, assignee, error code, tags); switching views keeps it. The tag filter finds a tag with or without its `#`.
* **Side panel**: on the kanban board a card opens the ticket in a side panel beside the board; in the list, *Split* does the same (without Split a row opens the ticket page). The panel takes the keyboard focus; Escape or the close button closes it and the focus returns to the card or row. Cards can be reached with Tab and opened with Enter.
* **SLA on the cards**: an open card shows *SLA due in …* or, in red, *SLA overdue …* from the ticket's due date; resolved and closed tickets show none.
* **De-escalate**: ending a ticket's escalation (the card's and the side panel's *De-escalate*) asks for confirmation first.
* **Report Incident** on a list narrowed to one station (e.g. from the overview's *Stations with open issues*) starts the new ticket on that station.
* **New ticket form**: *Dispatch Incident Ticket* checks the station, the title and the description together, marks every missing one under its field and moves the focus to the first; nothing is sent until they are filled in.
* **The station of a new ticket** is a registered station: pick it from the list, type its identifier and press Enter, scan its QR code or arrive from a link (station page, floor plan, ticket list). The form finds the station by its id, identifier, floor-plan handle or (when unique) name; when none matches it says *No registered station is known as …* and the ticket cannot be sent. The ticket then appears on the station's page and the overview, and its escalation reaches the station's responsible engineer.
* **Technician Assignment** lists the technicians and engineers of your organisation (name, e-mail, role); the ticket is assigned to the person picked. A typed name must be a member of your organisation, else the server refuses the ticket and the form shows its message.

### 4.1.2 The ticket page

* **Shared tickets**: a ticket without an organisation (raised on a station that belongs to none, or created by a platform administrator) is visible to every organisation but read-only for organisation users. The ticket page, the side panel, the drawer, the list and the board say *Read only. Shared ticket (no organisation) …* and leave out status changes, edits, notes, attachments, escalation, hand-over and task links; the card cannot be dragged. A platform administrator (or the plant director) works such a ticket, or assigns its station to an organisation.

* **Timeline & Collaboration Log** lists the notes together with what the ticket records, oldest first: reported (by whom), work started, last resolved or closed, the escalation and its end, and every change-history entry (for example an automatic close or a linked task). Every status change (*Start*, *Pending*, *Resolve*, *Close*, *Reopen*, an automatic close) is its own entry, *Status In progress → Pending*, with the time and the person who made it, as the server recorded it. The timeline is built from the server's record, so it is the same after a reload and for every user. The reason and details of a Pending ticket are shown under its title and on the timeline entry that put it on hold.
* **Resume, Resolve, Close and Re-open keep the assignee**: *Resume Work* on a Pending ticket that was handed over leaves it with the person it was handed to; *Take over and resume* (shown when the ticket is assigned to someone else) assigns it to you. Only *Start Investigation* on an unassigned ticket assigns it to you.
* **Resolving needs a closing note**: *Resolve Incident* (ticket page), *Resolve* (side panel) and a move to *Resolved* on the kanban board open the same dialog with four fields: *Issue* and *Immediate action* are required (*Confirm Resolution* stays disabled until both have text), *Root cause* and *Long-term action* are optional and can follow later; *Technician's note* takes your own free text, kept as written. A resolved or closed ticket shows the *Closing note* block under the escalation panel; *Edit* (or *Complete* while parts are missing) fills or amends the parts, also on a closed ticket, and every change appears on the timeline. Notes from before this change, and texts a Lua script or a machine closed a ticket with, are shown as *Original note* with the four parts still to be written. Closing a duplicate or false alarm directly needs no note.
* **Equipment & Cell Topology** shows the station by its identifier (a link to the station page), its controller's host name, machine type and line, read from the station record.
* **Mentions in notes**: typing `@` and two characters in the note box offers people, tickets, stations, parts, tasks, controllers and groups, as in task comments; Ctrl+Enter posts. Ticket notes keep the mention as written and show it as plain *@name*: unlike task comments they are not linked and the mentioned person is not notified.
* **Linked tasks**: a task that blocks closing and is not done can be unblocked (lock icon) or unlinked only by group leaders, lead engineers, managers and administrators; for everyone else both buttons are disabled and their tooltip names who may. Finish the task, or ask one of them.
* **Hand over**: *Assigned Specialist* → *Hand over to* lists the people of the ticket's organisation; picking one asks *Hand TKT-… over to …?* and, after *Hand over*, assigns the ticket to them (Cancel sends nothing), and the timeline records *Changed assignee: … → …* with who handed it over. A person outside the organisation is refused with the server's message.
* **Escalation panel**: it reloads once the server has applied a status change, so it no longer shows the previous step (for example *held while Pending* right after *Resolve*).
* **Acknowledging an escalation**: *Acknowledge* in the escalation panel says you have seen the current level; the panel then shows *Acknowledged by …, 5 min ago*, and the level chip on the kanban card and in the list changes from filled to outlined with a check. *Start*, *Resume*, *Take over and resume*, reserving and the QR pick-up acknowledge for you. Acknowledging does not stop the SLA clock or the next level: when the ticket reaches a higher level it is unacknowledged again (`ESCALATION_MATRIX.md`).

### 4.2 Error Template Catalog

Operators can select from predefined error templates covering:

* **Motion & Drive**: Axis position divergence, servo torque limit exceeded.
* **Safety Systems**: Light curtain muting desync, E-stop dual channel violation.
* **Fieldbus & Networks**: SAP MES RFC dropout, PROFINET bus fault.
* **Vision & Optics**: AOI blob rejection spike, telecentric lens strobe lag.
* **Dispensing & Joining**: Gap filler nozzle pressure sag, screwdriver torque-angle window violation, NC servo press envelope error.

The *Ticket Templates* page (`/dashboard/tickets/templates`) lists the templates stored for your installation. If the list cannot be loaded, the page says so (*Could not load the template list*, with *Try again*) instead of showing the standard catalogue as if it were stored; *Import standard catalogue* stores it.

### 4.3 Composable Action QR Codes & Camera Scanner

* **QR Label Generation**: Click **Generate Machine QR** to create composable action QR codes (`report-incident`, `inspect-machine`, `claim-ticket`) for specific machines, lines, or tickets. Rendered as crisp, pure SVG graphics ready for printing.
* **Mobile Camera Scanner**: Tap **Scan QR** in the navigation bar to scan physical equipment labels and instantly open the relevant machine's maintenance timeline.

### 4.4 Technician Delegation & Shift Attendance

* **Shift Attendance**: Shift leaders can mark technicians absent (`Sick`, `Emergency`, `Vacation`, `Training`) and designate backup personnel. *Mark Absent* opens a dialog with a reason, the first and the last day absent (today or later; the first day defaults to today, which means from now on; the person counts as absent through the whole last day) and optionally a backup picked from your organisation's people, so a planned vacation can be entered ahead. Saving, *Return to Work* and *Remove* each confirm with a message; *Remove* asks first. An absence without an organisation (a shared record) says *Shared record, read-only*: only a platform administrator can change it. A person is *Absent* only while an absence runs: one that has ended shows its note (*ended …*) and the person as available, one that starts later shows *from … until …*. *Return to Work* ends a running absence now, *Edit* changes reason, first day (until the absence has started), last day or backup, *Remove* deletes an absence (also an ended one). Who may mark whom follows the dedication rules (everyone themselves, shift leaders their technicians, group leaders anyone below management, managers anyone); a refusal shows the server's reason in the form. Absences without an organisation are read-only for organisation users.
* **Technician Dedication**: Group leaders and engineering managers dedicate engineers to specific technologies (`Milling`, `Pressing`, `AOI`), lines, or individual machines.
* **Attendance Inheritance**: Tickets auto-assign to preferred technicians, seamlessly routing to backups when primary personnel are marked absent or out of office.

### 4.5 Personnel Groups, Dedications and Machine-Group Views

* **Personnel Groups** (`/dashboard/personnel-groups`, Maintenance): one card per team (discipline, shift pattern, members, the machine groups it is dedicated to). Open a team to add or remove members (people of your organisation), change its name, discipline or shift, dedicate it to a machine group, and see which delegation recipes route work to it. A team that recipes still use cannot be deleted; reassign the recipes first.
* **Dedications board** (`/dashboard/dedications`, Maintenance): rows are the machine-group tree, columns the teams (or, with *Technicians*, the people). A solid cell is a dedication set on that group, a dashed one is inherited from a parent group, a light one (technicians view) comes through the person's team, a crown marks a group lead. Click an empty or inherited cell to dedicate, a solid one to remove it; right-click a cell for the same actions and to open the group. *Only uncovered groups* lists groups nobody is dedicated to. Changing dedications needs the delegation management permission (group leaders, lead engineers, engineering managers and administrators); everyone else sees the board read-only.
* **Who covers a station?** (bottom of the board, and *Who covers* on a machine-group page): pick a station, discipline and schedule to see the person and team a new ticket on it would be routed to, why (technology dedication, machine group recipe or lead, fallback), and the station's own, inherited and technology-team dedications.
* **Machine Groups** (`/dashboard/machine-groups`, Assets): the *Overview* tab shows the hierarchy with, per group, the stations of its whole subtree, open / SLA-overdue / critical tickets and line stops, a station health bar (running, maintenance, line stop or critical ticket, idle) and the dedicated teams (↳ = inherited). *Manage structure* is the editor for groups and members. A group's page (`/dashboard/machine-groups/<id>`) lists its sub-groups, stations, open tickets and dedications.

### 4.6 Task Board: blockers, people, mentions, comments and the overview (`/dashboard/tasks`)

Follow-up work outside the SLA ticket lives on the task board (setup and rules: [Task Tracker Integration](TASK_TRACKER_INTEGRATION.md#blockers-people-mentions-comments-and-the-overview)).

One switch in the header picks the view: *Board* (three columns; each column scrolls on its own, its header stays in view), *List* (one sortable table) or *Overview* (below). The choice is kept in the address (`?view=list`).

* **Blockers**: on a task's page (*Open page* on a card, or its key), *Blockers* lists *Blocked by* (tasks that have to be done first) and *Blocks* (tasks waiting for this one). *Add a blocker* searches the board's tasks of the same organisation by key or title; the × removes one. A blocked task shows a yellow **Blocked** badge on its card and list row (hover it for the open blockers); moving it to *Done* (drag, the state selector, the task page's status) is refused with the names of the open blockers. The filter chips *Blocked* / *Not blocked* narrow the board. When a blocker is done, the badge of the tasks waiting for it clears at once on every open board (no *Refresh* needed); the done blocker stays listed under *Blocked by* with its state.
* **Linking from the board**: a card's *Link…* button, or selecting a card, opens the side panel with the task's links, editable in place: *Linked tickets* (search a ticket by number or title and *Link*; the *Blocks closure* switch decides whether the ticket can be closed before the task is done; **X** unlinks), *Blocked by* and *Blocks* (pick a task of the same organisation; **X** removes the dependency). The task's page has the same controls, and *Blocks* can be edited there too. *New task* takes an optional *Blocked by* task and *For ticket*, applied right after the task is created; if a link is refused the task stays and the refusal is shown. Server refusals (loop, duplicate, another organisation, missing right) appear with the server's message.
* **Assignee**: the assignee picker (new task, detail panel, list view, task page) offers the people of the task's organisation; a name from before (free text) is kept as an option, and anything typed that is not a person stays free text. People show with their initials. *My tasks* keeps the tasks assigned to you (or, assigned as text, to your name or e-mail).
* **Mentions**: in a description or comment type `@` and two characters: a list of people, tickets, stations, parts, tasks, controllers, machine groups and personnel groups opens (the chips narrow it to one kind; arrow keys and Enter or Tab pick, Escape closes). The saved text shows each mention as a link with its icon; a mention Heimdall could not resolve for you stays plain grey text. Right-click a mention for *Show tasks mentioning this*: the board then lists only the tasks mentioning that object (*Show all tasks* clears it). Ticket pages and a station's *Tickets* tab list the tasks that mention them (*Mentioned in tasks*).
* **Comments**: the task page has a comment thread (mentions as in descriptions, Ctrl+Enter sends). You can edit or delete your own comments; moderators (administrators, plant director, engineering management, group, shift leaders and managers) can edit or delete any. Cards show the number of comments.
* **Overview** (`/dashboard/tasks/overview`, *Overview* in the view switch): counts per person, personnel group or column the open, to do, in progress, done, overdue, due soon (three days), blocked and unassigned tasks, with each group's most pressing open tasks. *Mine* = your tasks, *Team* = yours and those of everyone who shares a personnel group with you (keep crews in personnel groups), *Organisation* = every task you can see.
* **Live**: the board, a task's page and the overview update by themselves when someone changes a task (also from Lua scripts); an edit you have not saved is never overwritten.
* **Shared tasks** (tasks without an organisation, created by platform administrators): everyone reads and comments on them, but only platform administrators and the plant director change them. For anyone else such a task's card cannot be dragged, its state, priority, severity and assignee selectors are greyed out, and the side panel and the task page say *Shared task (no organisation): read-only…* instead of offering *Save*, *Delete* or the *Blocked by* / *Blocks* changes. Linking a ticket to it is still possible (the link belongs to the ticket).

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

### 5.4 Registering a part and its page (`/dashboard/inventory/new`, `/dashboard/inventory/<id>`)

* **Add inventory** starts empty: location, manufacturer, supplier, price and specifications show examples as grey placeholders only, and no part number or serial number is made up (*Generate* makes one on request). Manufacturer and supplier are matched to the registered ones by name (suggested while typing); a name that is not registered is not saved. Specifications are not stored by the registry yet (the form says so). After saving, the new part's page opens.
* **The part page** shows what the registry records: the class it was registered with (*Spare Part (Hardware)*), the price to the cent (12.50 stays *€12,50*), the condition (*New*, *Used*, *Scrapped*, *Obsolete*, *Under repair* ...), manufacturer, supplier and location or *Not set*.
* **Adjust stock** (bulk parts): add units (a delivery, a count correction) or take units out (booked to a department or project), each with a reason kept in the part's history.
* **Install on a station** (serialized parts in stock): pick the station; the part then shows it under *Assigned Machine* and the move is in its history. *Dispatch / Use Part* also keeps the station chosen there. Its *Production Line* list is the plant's machine groups.
* **Shared parts**: a part without an organisation is visible to every organisation but read-only for organisation users: its page says *Read only. Shared part (no organisation) …* and offers *Audit History* only (no use, adjust, install or edit). A platform administrator changes it.
* **Edit Asset** changes what the registry stores: name, display name, location, minimum stock (bulk) and serial number. The condition is shown there but changes only through a lifecycle transition in the same sheet (*Convert to Donor*, *Decommission*: obsolete, *Mark as Scrap*; *Install to Machine* needs the station); a condition change sent without one is refused with that reason, never answered "updated" while the part stays *New*. The station page's *Hardware* tab points to these actions.
* *Audit History*, *Edit Asset* and *Use Part* open as side sheets that Escape or a click beside them closes; a save that fails keeps the sheet open with the reason.

---

## 6. Production Machines & Lines (`/dashboard/machines`)

The dedicated Machines module provides multi-dimensional visualization of the factory floor:

A shared station (one without an organisation) is visible to every organisation but read-only for organisation users: its page locks the status and lifecycle controls, and its *3D & schematic* tab shows *Read only. Shared station (no organisation) …* instead of the model link and telemetry binding editors. A shared client PC likewise offers no floor-plan pin changes to organisation users; a pin or unpin the server refuses shows its reason.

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

### 6.2 A station's status

The header of a station's page (`/dashboard/machines/<id>`) changes its status. *Set to maintenance* / *End maintenance*
(and *Reactivate* for an inactive station) are open to every maintenance role; *Set inactive* and *Return to service*
for a decommissioned or dismantled station need a role that configures stations (engineers, lead and controls engineers, group leaders,
engineering administrators, managers, administrators). A button your role may not use stays visible but locked, and its
tooltip names the roles that may. Retiring a station is the *Lifecycle* tab's decommission form (with a reason). A
station without an organisation is read-only for organisation users: all of these are locked for them.

---

## 7. The Launcher (`Ctrl+K` / `Cmd+K`)

The launcher is one keyboard-first box that finds things **and acts on them**, like KRunner, Alfred,
Spotlight or Raycast. Open it with `Ctrl+K` (`Cmd+K` on macOS), `/` outside a text field, the search
entry at the top of the sidebar, or the search field on the dashboard overview. It opens over the
current page (full screen on phones) and closes with `Esc`.

### 7.1 What it finds

Type and results appear at once for pages, commands and calculations; stations, controllers,
tickets, tasks, people and inventory stream in a moment later from the server (only rows of your
organisation). Results are grouped; the best hit is pre-selected.

* **Stations** by name, station id, CAD handle, type or line (`L01-OP030`, `7F40`).
* **Controllers** by hostname, IP or MAC address.
* **Tickets** by number, title, station or assignee. A full ticket number (`TKT-000042`, or just `42`
  while searching tickets) always comes first. Pasting a scanned Heimdall QR link opens what it points to.
* **Tasks** of the task board by key (`TASK-000025`) or a word of the title; Enter opens the task page.
* **People** by name or e-mail, **inventory** by name, serial number, manufacturer or location.
* **Pages** of the sidebar and **commands** (create a ticket, raise a line stop, open telemetry or the
  plant map for a station, toggle the theme, sign out, Lua actions of your plant ...).
* **Calculations and unit conversions**: `2*(3+4)`, `10 bar to psi`, `5.5 kW to hp`, `100 c in f`,
  `3 m3/h to l/min`. Enter copies the result.

Matching is fuzzy (`op30` finds `L01-OP030`, `crtk` finds "Create incident ticket") and
results you pick often and recently rise to the top. That history is kept per user (and in the browser
when the server cannot be reached); the empty launcher shows it as **Recent**, next to suggestions for
the page you are on ("Open telemetry for L01-OP030") and a few common commands.

### 7.2 Keywords

Start the input with a keyword to search one kind only; it turns into a chip in the input.
`Backspace` in an empty input leaves the keyword. `Tab` completes a bare letter keyword (`t` + `Tab`).

| Keyword | Searches |
| --- | --- |
| `t ` | Tickets |
| `k ` | Tasks |
| `s ` | Stations |
| `c ` | Controllers |
| `i ` | Inventory |
| `u ` | People |
| `g ` | Pages |
| `>` | Commands |
| `=` | Calculator |
| `?` | Keywords and shortcuts |

### 7.3 Acting on a result

| Key | Action |
| --- | --- |
| `Up` / `Down` (`Ctrl+N` / `Ctrl+P`) | Move through the results |
| `Enter` | Primary action (open the station, ticket, page ...) |
| `Ctrl+Enter` / `Cmd+Enter` | Open in a new tab |
| `Shift+Enter` | Secondary action (station: live telemetry; ticket and part: its station) |
| `Tab` or `Ctrl+.` | Action panel: open, show on plant map, create ticket for the station, live telemetry, tickets of the station, assign to me, copy ID, copy link, show QR code, show all results ... |
| `Alt+1` ... `Alt+9` | Primary action of the n-th visible result |
| `Esc` | Close the action panel / QR code, then the launcher |

On wide screens a preview pane shows the selected result: station status, controller and open
tickets, ticket status / priority / assignee / SLA, controller health and last contact, part stock
against its minimum. Commands such as "Open telemetry for a station..." ask for the station next:
pick one and the command runs for it.

**Show all**: every result group links to `/dashboard/search?q=...`, which lists all matches per kind
with "Show more" paging.

The page filters (ticket tag pills, inventory and machine filters, the controller filter field) are
unchanged; they filter the page you are on, while the launcher searches everything.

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

### 8.3 Alert rules (*Fleet Analytics* → *Rules & Alerts*)

*New rule* opens the rule dialog; the pencil on a rule card (or *Edit* on the rule's page) opens the same dialog filled with the rule, and *Save changes* stores it. The station is picked from the station list; leave it empty to watch every station. A threshold rule names its metric by the metric catalogue's name everywhere (dialog, card, rule page); the rule page also lists the metric key. The trash icon (or *Delete* on the rule's page) asks for confirmation naming the rule; every save, enable, disable and delete ends in a toast. The rule page's switch is labelled *Rule enabled*; the badge next to the title says *Enabled* or *Disabled*. An empty catalogue says what a rule does and offers *New rule*.

### 8.4 Custom telemetry metrics (alert rule editor)

Custom metrics (*New metric* on the *Telemetry Metrics* tab of the alert rule editor) belong to your organisation and are shared by everyone who edits them. If someone else changed the list after you opened it, your save or delete is refused with *Someone else changed the metric list since it was loaded. It has been reloaded: check it and apply your change again.*; nothing is overwritten, and the list shown is the current one.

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

## 10. Lua Scripts (`/dashboard/scripts`)

Plant engineers (`EngineeringAdministration`) write automation rules, scheduled checks, KPIs and UI extensions in Lua
on the scripts page; users with `RemoteExecution` read and run them.

* **Editor**: syntax check and lint while typing, the API reference next to the editor (click a signature to insert it),
  starter templates per trigger and the **New KPI** wizard (OEE, availability, scrap rate, MTBF, cycle-time deviation).
  A starter template always starts a new, unsaved script; the script selected before stays as it was.
* **Enabled**: the switch next to the trigger; a disabled script keeps its code and schedule but does not run on its
  trigger (saved with **Save**). **Delete** asks in a dialog; the address then no longer names the script.
* **Test run**: dry by default: reads see live data, writes are listed as recorded instead of applied; **Run for real**
  applies them after a confirmation. **Run in browser** runs the code in the browser sandbox of UI extensions.
* **Trigger**: Manual, Telemetry Change, Scheduled (with the schedule editor, run history and *Schedules* overview) or
  UI Extension; a script runs as the user who last saved it, **Request access** asks for a right that user lacks, and
  **Access requests** lists the requests (managers decide them there).
* The functions, triggers, limits and a cookbook of complete scripts are in the [Lua Reference](../api/LUA_REFERENCE.md).
