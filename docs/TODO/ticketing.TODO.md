# Ticketing TODO

## Ticket task links and the closure gate (2026-11-14)

Scope: `Heimdall.Infrastructure/Repositories/TicketClosureGate.cs` and the repository close paths,
`Heimdall.Backend.Api/Services/TaskTracking/*` (providers, `TicketTaskLinkService`, `TaskLinkStatusPoller`),
`TicketTaskLinkController`, `TaskBoardController`, `TaskTrackerConnectionController`, `TaskTrackerWebhookController`,
migration `TicketTaskLinks`; BFF `server/utils/taskTrackingProxy.ts` and routes; web `TicketLinkedTasksPanel.vue`,
`pages/dashboard/tasks.vue`, `pages/dashboard/integrations.vue`. Guide: `docs/guide/TASK_TRACKER_INTEGRATION.md`.
Tests: `tests/backend/Heimdall.Backend.Tests/TicketTaskLinkTests.cs` (one `[PostgresFact]`),
`tests/frontend/unit/TicketTaskLinks.test.ts`.

Decisions:

- Every transition *into* Closed is gated, from any state (not only Resolved -> Closed), so the gate cannot be
  bypassed through InProgress -> Closed. Other transitions and re-opening are never gated.
- `Unknown` (not synced, tracker down at link time, issue deleted) blocks like an open task: fail closed.
- Machine auto-close with open blocking tasks resolves the ticket instead of answering 409, so the PLC's
  "fault cleared" is not lost; the task-driven auto-close finishes it.
- Force-close: platform administrators only (`SystemAdministration`), API only, mandatory reason in history and a
  comment. Tenant administrators unlink or un-block instead.
- Auto-close (default on per connection, always on for native tasks) fires only when a link *becomes* Done and the
  ticket is Resolved; unlinking or un-blocking never closes a ticket by itself.
- Links are read without tenant filters by the gate (a caller's scope must never hide a blocking task); a link can
  only use a connection / board task of the ticket's own organization.
- Webhooks fail closed in every environment: a connection always has a generated secret; no unsigned dev mode.

- [x] Links (native, Jira, generic), closure gate on status PATCH, entity PUT (stored status, so a mutated
  tracked entity cannot bypass it), retract, Lua, machine auto-close; 409 with the open tasks; force-close.
- [x] Built-in task board (keys per organization, move / edit / delete, linked tickets), instant link updates.
- [x] Jira Cloud (v3, e-mail + token) and Data Center (v2, PAT): status by `statusCategory`, create issue (ADF on v3),
  webhook (HMAC `X-Hub-Signature` or `?secret=`), poller with backoff.
- [x] Generic REST provider (URL template, dot paths, done values, auth header / scheme) with presets for GitHub,
  GitLab and Azure DevOps; webhook key / status paths.
- [x] UI: linked tasks panel in workbench, drawer and detail page; Close disabled with the reason; 409 toast on the
  ticket board; task board and integrations pages in the sidebar.
- [x] Server-side history: task-driven auto-close and force-close write history and comments; an entity PUT without
  `changeHistory` no longer erases the server-written history.
- [x] Linking, unlinking and un-blocking a task are written to the ticket's `changeHistory` (`TicketTaskLinkService`,
  fields `linkedTask` / `linkedTaskBlocksClosure`; the drawer labels them).
- [x] The kanban and list views know a ticket's open blocking links (`blockingTaskCount` on the list and read
  endpoints, `TicketClosureGate.FillBlockingTaskCountsAsync`): a close is refused there with the reason; the 409
  stays the fallback.
- [ ] No outbound sync: Heimdall does not comment on or transition the Jira issue when the ticket changes, and the
  Jira assignee is not set on create (needs account ids).
- [ ] Generic provider cannot express "done when a field is non-null" (YouTrack `resolved`, Trello `closed` on a
  card in a list) or custom-field lookups; add dedicated YouTrack / Trello providers if needed.
- [ ] The poller reads one issue per request; Jira `search` with `key in (...)` would batch 50 per call for large
  link counts.
- [ ] Task board: no ordering within a column by drag position (moves append), no attachments on tasks. Comments
  exist since 2026-11-23; the board, the task page and the overview follow `TaskBoardChanged` live.
- [ ] Per-organization default for auto-close (today per connection; native tasks always auto-close).
- [x] Live end-to-end on the dev stack (2026-11-14) against a fake Jira Cloud on loopback (`/rest/api/3/issue/{key}`):
  link `HEIM-42` (In Progress) to a Resolved ticket, close refused with 409 `TicketClosureBlocked` naming the task,
  webhook with a wrong HMAC 401, correct `X-Hub-Signature-256` -> link Done -> ticket auto-closed with history. Found
  there: platform-admin connections were stored without an organization (fixed). Error catalog checked the same way
  (renumber, number reuse, rename, stated `catalogVersion`, legacy string, unknown code). Still not tried against a
  real Jira site.

## Task board relations: blockers, people, mentions, comments, overview (2026-11-23)

Scope: `Heimdall.Shared/Data/TaskBoardDependencies.cs`, `TaskMentions.cs`, `TaskBoardOverview.cs` (shared rules),
`TaskBoardService`, `TaskBoardOverviewService`, `TaskBoardPeople`, `Services/TaskTracking/Mentions/*` (registry),
`TaskBoardController`, `LuaTaskBoardBridge`, Lua `tasks.block|unblock|blockers|comment|comments|mention|overview`;
migration `TaskBoardRelations` (`task_board_task_dependencies`, `task_board_comments`, `task_board_mentions`,
`task_board_tasks.assignee_user_id`); BFF `TASK_BOARD_ROUTES`. Tests: `TaskBoardRelationsTests.cs` (one
`[PostgresFact]` on the migrated schema), `tests/frontend/unit/TicketTaskLinks.test.ts` (BFF routes).

- [x] Dependencies with the shared rules (self, same organization, duplicate, transitive cycle check); Done refused
  with 409 `TaskBlocked` naming the open blockers; `blocked` filter; rows go with either task.
- [x] Assignee as a person (`assigneeUserId`, members of the task's organization by id or e-mail; free text kept).
- [x] Mentions `@[label](kind:id)` for eight kinds (one registry entry each), tenant- and organization-checked on
  every save, reverse lookup (`mentions=kind:id`), picker over the global search.
- [x] Comments with mentions; author or moderator edits / deletes.
- [x] Organisational overview (mine / team / organization by assignee, personnel group or status).
- [x] SignalR `TaskBoardChanged` (ids only, to the task's organization and platform administrators) after every saved
  task change.
- [x] Web UI (2026-11-23): blockers on the task page (lists, picker, remove), Blocked badge / filter and the Done
  refusal on the board; assignee picker over the user directory, avatars, *My tasks*; `@` mention picker, mentions as
  links (no `v-html`), *Show tasks mentioning this*, *Mentioned in tasks* on ticket and station pages; comments;
  `/dashboard/tasks/overview`; live updates (coalesced). Code: `pages/dashboard/tasks/*`, `components/tasks/*`,
  `utils/taskMentions.ts`, `taskAssignee.ts`, `taskOverview.ts`, `taskBoardLive.ts`. Tests: `TaskMentions`,
  `TaskMentionsUi`, `TaskBoardRelationsUi`, `TaskBoardPeopleAndComments`, `TaskOverviewAndLive` (unit). Not yet run
  in a browser against the migrated backend (click-through in the round's report).
- [ ] The overview's *due soon* window is the default three days; the page has no control for `dueSoonDays` /
  `openTasks`.
- [ ] The assignee picker reads the whole user directory (`GET /api/users`) once per page load; very large directories
  would want a search endpoint limited to the task's organisation.
- [ ] The board's *My tasks* and assignee filters work on the loaded list (as all board filters do); only the mentions
  filter asks the server.
- [ ] No notification of mentioned users or new assignees: the backend has no per-user notification channel
  (SignalR groups are per organization only, no user-addressed hub method, no notification entity or inbox). Needs a
  notification design (in-app inbox and / or e-mail) first.
- [ ] Hierarchy is approximated by personnel groups (no reporting line or group leader in the model): "team" = everyone
  sharing a personnel group with the caller. A leader field on personnel groups (or an org chart) would let a manager
  see the teams below them without being a member.
- [ ] Mention labels are the target's name at save time; a renamed station keeps the old label on the task until the
  text is saved again.
- [ ] Mentions of a deleted target stay on the task (its rows are not cleaned up when the station, ticket, ... is
  deleted); the link then leads nowhere.

## Versioned error catalog (2026-11-14)

Scope: `Heimdall.Infrastructure/Services/ErrorCatalog/*`, `TicketTemplateController`, `MachineRaisedTicketService`,
`MaintenanceTicketRepository.CreateAsync`, migration `ErrorCatalogVersioning`; web `TicketErrorDefinitionCard.vue`,
`pages/dashboard/tickets/templates.vue`. Design and PLC contract: `docs/plc/ERROR_REPORTING.md`.
Tests: `tests/backend/Heimdall.Backend.Tests/ErrorCatalogVersioningTests.cs` (one `[PostgresFact]`),
`tests/frontend/unit/ErrorCatalogFrontend.test.ts`.

- [x] Immutable definition versions (content hash, change kind, catalog revision); one catalog revision per changing
  write; no-op imports record nothing; deletes record a `Retired` version.
- [x] Numeric code next to the symbolic name; imports match by id, name, number (renames / renumbering / swaps).
- [x] Resolution on every ticket-open path (machine-raised, kiosk, generic API, Lua): stated catalog revision, current,
  history, unresolved; raw code kept.
- [x] Ticket detail card, template version history, catalog revision badge, TwinCAT export with numeric codes and the
  revision attribute.
- [ ] Catalogs per source (PLC project / machine type) instead of one per organization: the resolver would pick the
  catalog from the station's machine type. Today a stated `catalogVersion` always means the organization's catalog
  (the shared catalog is only searched at its current state and through history).
- [ ] Severity / default priority on definitions, so a resolved machine-raised ticket can take its priority from the
  catalog when the PLC sends none (the request still defaults to High).
- [x] Concurrent catalog writes allocated the next revision as max + 1 and one of two simultaneous writes failed on the
  unique (organization, revision) index. Writers of one catalog now queue on a transaction-scoped advisory lock
  (`ErrorCatalogVersioning.BeginWriteAsync`, no migration); `[PostgresFact]` with ten simultaneous writers.
- [ ] Swapping two *names* within one import passes the application check but trips the (organization, error_code)
  unique index statement by statement; rename through a temporary name or make the index deferrable.
- [ ] The edge agent has no alarm-to-ticket path of its own; when it gets one, send `errorNumber` + `catalogVersion`.
- [ ] Ticket list and search read `alarmCode` only; filtering by resolved definition (`errorDefinitionId`) is not wired.

## Ticket assignee and reporter identity (2026-11-26)

`MaintenanceTicket.AssignedTo` and `CreatedBy` are display text: the assignee as sent (checked against the ticket's
organisation by id, name or e-mail), the reporter's name. The web app sends the assignee's name and keeps the picked
user id in the BFF cache only (`assignedTechnicianId`).

- [ ] An `AssignedToUserId` / `CreatedByUserId` column (migration): exact "my tickets", the current name after a
  rename, and no ambiguity between two members of the same name.
