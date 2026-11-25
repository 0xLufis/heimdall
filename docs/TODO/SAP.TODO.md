# SAP Plant Maintenance integration (pending)

**Status: pending, not a priority (recorded 2026-11-25).** Nothing here is implemented. The items are kept so the
reasoning is not lost; start only when a plant that runs SAP PM asks for it.

Background and the user story: `docs/academic/BACHELOR_THESIS_NOTES.md`, sections 2.6 and 4.5.

## Why it is worth keeping on the list

- In a plant where SAP PM is the system of record, Heimdall tickets without a connector are a parallel record:
  finance sees no cost, parts are not booked, and somebody re-keys every ticket.
- The observed blockers of a plant-wide SAP PM rollout (as reported by the author, not documented) were: SAP PM
  could not be used for SLA tracking, and its inventory / machine front ends were not good enough. Heimdall covers
  both, so the split is: Heimdall is the front end and the SLA layer, SAP PM stays the record behind it.
- The SLA clock (pause reasons, escalation, closure gate) stays in Heimdall. SAP receives the outcome only.

## Pending work, in this order

### 1. Operator identity from the existing station login (no SAP access needed)

- [ ] Find out how the plant's operator tracking system exposes who is logged in at a station (API, database, or
      something on the station PC that the agent can read). **Open question, blocks the rest of this step.**
- [ ] Carry the verified personnel identifier on kiosk tickets. Today the kiosk authenticates as the workstation
      and the operator name / badge typed there is informational
      (`src/backend/Heimdall.Backend.Api/Dtos/TerminalTicketRequestDtos.cs`); tickets already have
      `ExternalOperatorId`.
- [ ] Find out whether the HR records behind that identifier live in SAP. If so, the personnel number is probably
      the same key SAP PM uses for "reported by" and time confirmations (not verified).

### 2. Read-only master data import from SAP

- [ ] Import functional locations and equipment as stations / machines, matched on `externalId` (the machine
      import already matches on it: `MachineImportService`).
- [ ] Show the SAP order / notification status on the ticket (polling; on-premise SAP sends no webhooks).
- Reads are not counted as documents under SAP Digital Access (third-party licensing sources, not SAP's contract
  terms): this step has no licence cost for the customer.

### 3. Notification push (the only step with licence cost)

- [ ] One SAP maintenance notification per relevant ticket: equipment, breakdown flag, and the breakdown start and
      end measured by Heimdall (PLC state and SLA timestamps, not typed in afterwards).
- [ ] Store the notification number on the ticket as a link.
- [ ] Decide which tickets are pushed (all, above a duration threshold, or only those needing parts): every
      created notification is a billable document for the customer.

### Later, only if asked for

- [ ] Create maintenance orders; read material stock and reservations (fits the "Telemetry + Ticketing (Lean
      No-Inventory)" profile in `docs/MODULE_ARCHITECTURE.md`).
- [ ] Write PLC counters as SAP measurement documents (condition-based maintenance). Least certain item.

## Design notes

- **Seam:** a new `ITaskTrackerProvider`
  (`src/backend/Heimdall.Backend.Api/Services/TaskTracking/ITaskTrackerProvider.cs`): key = notification number,
  `CreateTaskAsync` creates the notification, `GetTaskAsync` maps the SAP system status to the status category,
  `ParseWebhook` returns nothing, status through `TaskLinkStatusPoller`.
- **Toggle:** per organisation, as a connection under `/dashboard/integrations`. No connection, no SAP calls.
- **Dedicated provider, not the generic REST one:** SAP OData writes need a CSRF token fetched first. Whether the
  generic provider could do that was not checked.
- **S/4HANA only.** Transport is OData over HTTPS with a technical user. Older ECC systems have no such services
  and would need RFC / BAPI calls through SAP's .NET Connector (needs a customer SAP account to download, as far
  as known not redistributable): out of scope.
- **Semantic mismatch to resolve:** the task tracker models follow-up work outside the SLA, while a SAP
  notification mirrors the fault itself. A notification link must therefore not block ticket closure by default.

## Not verified

- API names (`API_MAINTNOTIFICATION`, `API_MAINTENANCEORDER`, the equipment / functional location / measurement
  document services) and their availability per on-premise release. Check the SAP Business Accelerator Hub for the
  target release.
- Licensing: notifications and orders created by a third-party system fall under the Digital Access document type
  "Service & Maintenance" (multiplier 1.0, counted at creation only). Prices are negotiated and not public.
- Test system: none is available. Options are the customer's quality / sandbox system, or the S/4HANA fully
  activated appliance (SAP licences waived for 30 days, cloud hosting about 3 EUR per hour by one undated SAP
  Learning figure). Until one is used, the connector can only be tested against a mock, and the documentation must
  not claim it works with SAP.

## Before starting

- [ ] Employment contract: check who owns work related to the employer's business, and get written permission
      before using any company data, SAP system or the operator tracking system.
- [ ] The customer's SAP team has to activate the OData services and issue the technical user.
