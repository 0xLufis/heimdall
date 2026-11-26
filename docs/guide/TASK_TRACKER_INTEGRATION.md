# Task Tracker Integration (Task Board, Jira, Generic Trackers)

Maintenance tickets are SLA tickets: they measure how fast a machine fault is handled. The follow-up work
that is not part of the SLA (order a spare part, a software change, a vendor visit, a process change)
lives on a task board: the built-in Heimdall task board, Jira, or another tracker. Heimdall links SLA
tickets to those tasks and keeps the ticket open until the work is done:

* a ticket can be **Resolved** at any time (the SLA stops when the fault is fixed);
* it can only be **Closed** when every linked task that *blocks closure* is done;
* optionally (default on) it **closes by itself** once the last blocking task is done.

Endpoints are listed in the [API Reference](../api/API_REFERENCE.md#116-task-tracking-linked-tasks-task-board-tracker-connections).

## 1. Concepts

| Term | Meaning |
| --- | --- |
| Task board | Heimdall's own kanban board (`/dashboard/tasks`): tasks with key `TASK-000012`, columns To do / In progress / Done, priority, severity, assignee, due date. Needs no setup. |
| Priority | How **urgent** a board task is: `Low`, `Medium` (default), `High`, `Critical`, the same scale as ticket priority. |
| Severity | How big the **impact** is if the work is not done: `Minor` (cosmetic, no effect on output), `Moderate` (default: degraded operation, a workaround exists), `Major` (a station or quality is significantly affected), `Critical` (production stopped or a safety risk). |
| Connection | An external tracker of one organization (`/dashboard/integrations`): Jira Cloud, Jira Data Center / Server, or a generic REST tracker (GitHub, GitLab, Azure DevOps, ...). |
| Link | A ticket's reference to one task: tracker, key, URL, title, cached status, **blocks closure** (default yes). A ticket can have several links; a task can be linked to several tickets. |
| Status category | The tracker's status normalized to `ToDo`, `InProgress`, `Done` or `Unknown`. Only `Done` releases the gate; `Unknown` (not synced yet, tracker unreachable at link time, issue deleted) blocks like an open task. |

## 2. The closure gate

The backend checks one rule (`TicketClosureGate`) on **every** path that closes a ticket: the status
change (`PATCH /tickets/{id}/status`), the ticket edit (`PUT /tickets/{id}`), the kiosk retract, Lua
scripts (`tickets.update_status` returns `false`), the ticket board, drawer and detail page. A refused
close answers **409** with `code: TicketClosureBlocked` and the open tasks:

```json
{ "codeName": "TicketClosureBlocked", "message": "The ticket cannot be closed while its linked task MAINT-42 (In Progress) is not done.",
  "ticketId": "…", "openTasks": [ { "linkId": "…", "provider": "jira", "key": "MAINT-42", "status": "In Progress", "statusCategory": "InProgress", "url": "https://…/browse/MAINT-42" } ] }
```

* The UI disables *Close* and shows the reason in the ticket's **Linked tasks** panel.
* **Machine auto-close** (`POST /tickets/{id}/auto-close`, the PLC condition cleared, the simulator's
  restart clean-up): with open blocking tasks the ticket is moved to **Resolved** instead, with a history
  entry "closure waits for linked tasks"; it closes when the tasks are done.
* Only the transition *into* Closed is gated. Open / In progress / Pending / Resolved transitions and
  re-opening are never affected; editing an already closed ticket is not affected either.
* To release the gate without finishing the task: unlink it, or switch off *blocks closure* on the link
  (lock icon). Neither is written to the ticket history yet (see `docs/TODO/ticketing.TODO.md`).
* **Force close**: platform administrators (SystemAdministration policy) can close despite open tasks with
  `POST /api/v1/tickets/{id}/force-close` `{ "reason": "…" }` (5-1000 characters). The reason and the open
  tasks are written to the ticket history and a comment. There is no UI button on purpose; everyone else
  gets the 409.

### Auto-close

When a link's status becomes Done (board move, webhook, poll, manual refresh) and the ticket is
**Resolved** and no blocking link is open any more, the backend closes the ticket and writes the change
history entry (`Auto-closed: linked tasks done (MAINT-42, TASK-000003)`) and a comment, as the tracker
(`Plant Jira (webhook)`, `Plant Jira (sync)`) or the user who moved the board task. Tickets in other
states are not closed (they can then be closed by hand). Auto-close is per connection
(*Close Resolved tickets automatically*, default on); if any blocking link belongs to a connection with
auto-close off, the ticket waits for a person. Native board tasks always allow it. Unlinking or
un-blocking a task never closes a ticket by itself.

## 3. Built-in task board

1. Open **Maintenance → Task Board** to create tasks, or create one from a ticket: *Linked tasks → New*
   with "Heimdall task board" (title defaults to `TKT-000042: <ticket title>`).
2. Move tasks between columns by drag and drop or the column selector on the card. Linked tickets update
   at once; moving the last blocking task to Done closes a Resolved ticket.
3. A board task can only be linked to tickets of its own organization. A task that is linked cannot be
   deleted (unlink it first), so no ticket silently loses a blocking task.
4. **Priority and severity.** Every task has both (badges on the card: a flag for priority, a pulse for
   severity, always with the level as text). A task created from a ticket inherits the ticket's priority
   (Medium when the ticket's priority is not on the scale) and gets severity Critical when the ticket is a
   line stop, otherwise Moderate; the *New* form of the ticket's *Linked tasks* panel can override both.
   Tasks that existed before these fields were added were migrated to Medium / Moderate
   (migration `TaskBoardPriorityAndSeverity`).
5. **Views and sorting.** *Board* shows the kanban columns; *List* shows every task in one table (key,
   title, state, priority, severity, assignee, due date, linked tickets). Sort by *Manual order* (the
   column and drag order, the default), *Priority*, *Severity*, *State* (To do, In progress, Done),
   *Due date*, *Created*, *Key* or *Title*, ascending or descending. On the board the sort orders the cards
   within each column; in the list, clicking a column header sorts by it (again: reverse). Priority and
   severity start highest first, created newest first, due soonest first; tasks without a due date always
   come last. Ties are broken the same way everywhere (priority -> severity -> due date, then creation time),
   so the board, the API and Lua agree. The view and sort are kept in the URL (`?view=list&sort=priority`,
   shareable) and remembered per browser.
6. **Filters**: text (title, key, description, assignee, linked ticket number), assignee (or *Unassigned*),
   priority, severity, linked to a ticket or not, overdue only. Column headers count the tasks shown (`2/5`
   while filtered) and the overdue ones. Cards and rows show the linked tickets (number and status, links to
   the ticket) and flag overdue due dates with the word *Overdue*.
7. **Quick edit**: in the list, state, priority, severity and assignee are edited in place; the detail panel
   (click a card or row) edits every field.

### Blockers, people, mentions, comments and the overview

These describe the board's behaviour; the REST contract is in the
[API Reference](../api/API_REFERENCE.md#116-task-tracking-linked-tasks-task-board-tracker-connections) (section
*Task board*), the Lua functions in the [Lua reference, section 4.11](../api/LUA_REFERENCE.md#411-tasks).

1. **Blockers.** A task can wait for other tasks of the same organization ("blocked by"). While any of them is not
   Done, the task is *blocked*: it can still move between To do and In progress, but moving it to Done is refused
   with the list of open blockers (as a ticket's close is refused while its blocking tasks are open). A task cannot
   block itself, the same pair is recorded once, and a dependency that would close a loop (A waits for B, B for C,
   C for A) is refused. Deleting a task removes its dependencies in both directions. The board can filter blocked
   and unblocked tasks.
2. **Assignee as a person.** Assigning a user id or the e-mail address of a member of the task's organization
   stores that person (the task shows their name and can be found by "my tasks" and in the team overview). Any
   other text is kept as a free-text assignee, as before; tasks assigned before this change keep their text and
   are matched to a person by name or e-mail in the overview.
3. **Mentions.** Descriptions and comments can mention people, tickets, stations, parts (inventory items), other
   tasks, client PCs, machine groups and personnel groups with the token `@[label](kind:id)`, e.g.
   `@[Line 1 press](machine:0f1e...)`. The picker offers candidates as you type (at least two characters) and
   inserts the token. On every save Heimdall checks each mention against what the writer may see and the task's
   organization; a mention it cannot resolve (unknown, another organization's, not visible) simply stays text and
   never reveals whether the object exists. Resolved mentions show the object's current name and make the task
   findable from the object ("tasks mentioning this station": filter `mentions=machine:<id>`).
4. **Comments.** Every task has a comment thread (newest at the bottom, mentions as in descriptions). The author can
   edit or delete a comment; so can comment moderators (Heimdall administrators, the plant director, engineering
   administration and management, group leaders, managers and shift leaders). An edited comment shows when it was
   edited. On a shared task (one without an organization) a moderator of an organization moderates only the comments
   of that organization's people; platform administrators moderate all.
5. **Organisational overview.** The overview counts tasks per person, per personnel group or per column: open, to
   do, in progress, done, overdue, due soon (default three days), blocked and unassigned, and lists each group's most
   pressing open tasks (overdue first, then priority). Its scopes: *mine* (assigned to me), *team* (assigned to me or
   to anyone who shares a personnel group with me: a shift or group leader sees their crew, a technician their
   colleagues) and *organization* (every task of the organization). Heimdall has no reporting line, so "team" is
   defined by personnel groups (managed under personnel / delegations); keep crews in personnel groups for the team
   view to be useful. The overview only counts tasks the viewer could already see on the board.
6. **Notifications.** Heimdall does not notify a mentioned person or a new assignee yet (there is no per-user
   notification channel); see `docs/TODO/ticketing.TODO.md`.
7. **Shared tasks.** A platform administrator without an active organization creates tasks without an organization.
   Every organization sees them and may comment on them, but only platform administrators (platform-wide roles)
   edit, move, delete them or change their blockers; an organization user gets 403. The web app shows such a task
   read-only to that user, with the reason, instead of offering those actions (`taskReadOnlyReason`).

**In the web app** (`/dashboard/tasks`, a task's page `/dashboard/tasks/<key>`, `/dashboard/tasks/overview`):

* *Blocked by* / *Blocks* are on the task's page; *Add a blocker* offers the board's tasks of the same organisation
  except the task itself, its blockers and the tasks already waiting for it (a longer loop is refused by the server
  with its message, as are a duplicate and another organisation's task). Cards and list rows of a blocked task carry a
  **Blocked** badge whose tooltip names the open blockers; the board refuses a move to Done before asking the server
  and names them, the server's 409 being the fallback.
* The assignee picker lists the members of the task's organisation who are not suspended (the user directory); a
  stored free-text assignee stays selectable and is not changed by saving other fields. *My tasks* uses the rule of
  the *mine* overview (user id, or a free-text assignee equal to your name or e-mail).
* Typing `@` and two characters in a description or comment opens the picker (`GET /api/v1/tasks/mention-targets`,
  queried 250 ms after the last keystroke; kind chips narrow it). Saved text is rendered with resolved mentions as
  links (icon and current name), unresolved tokens as grey text without a link, and `` `code` `` literally (a token
  inside code is not a mention). The right-click menu of a mention has *Show tasks mentioning this*
  (`/dashboard/tasks?mentions=<kind>:<id>`); tickets and stations list *Mentioned in tasks*.
* The overview's scope and grouping are kept in the URL (`?scope=team&groupBy=personnelGroup`, default team by
  assignee) and the page states the *team* rule.
* The board, the task page and the overview listen to `TaskBoardChanged`; events of one burst are collected for a
  moment and the named tasks re-read once (a burst of more than 20 reloads the list once).

### Scripting the board (Lua)

Scripts reach the board through the `tasks` global ([Lua reference 4.11](../api/LUA_REFERENCE.md#411-tasks)): list with
filters and the same sort keys, read, create (optionally for a ticket: linked, with the ticket's priority),
edit, move, assign, read or add ticket links, block / unblock tasks, comment, build mention tokens
(`tasks.mention`) and read the overview. `tasks.move(id, 'Done')` takes the same path as a move on the board, so
linked tickets update at once, a Resolved ticket closes when its last blocking task is done, and a blocked task is
refused (nil).
Scripts run in their owner's tenant scope; tasks of other organizations are invisible to them.

## 4. Jira

### 4.1 Credentials

| Deployment | API | Authentication | Fill in |
| --- | --- | --- | --- |
| Jira Cloud (`*.atlassian.net`) | REST v3 | Basic: account e-mail + [API token](https://id.atlassian.com/manage-profile/security/api-tokens) | Account e-mail, API token |
| Jira Data Center / Server | REST v2 | Bearer personal access token (Profile → Personal Access Tokens) | Token (user name only for legacy basic auth with a password) |

Use a dedicated service account with *Browse projects* on the projects whose issues you link (and
*Create issues* in the default project if Heimdall should create issues). The token is stored AES-GCM
encrypted (`HEIMDALL_ENCRYPTION_KEY`, like other secrets) and never returned by the API; leaving the token
field empty when editing keeps it.

### 4.2 Create the connection

**Automation & Configuration → Integrations → Add connection** (functional-settings rights:
`system_admin`, `heimdall_admin`, `admin`, `engineering_admin`, `plant_engineering_manager`):

* Provider *Jira*, name, base URL (`https://your-site.atlassian.net`, or the Data Center URL incl. context
  path), deployment, credentials.
* *Project key for new issues* and *Issue type* (default `Task`) if tickets should create issues.
* *Poll interval* (default 300 s, minimum 60 s).
* **Test** checks the credentials (`/rest/api/{2|3}/myself`) or reads one issue key you enter.
  The result line shows the server's answer only: the key, the status and its category, or why it failed.
* A base URL on a loopback, link-local or private address is refused when saved; the form keeps the
  server's reason next to *Save*. An on-premise tracker on a private network works once the deployment
  lists that network in `TaskTrackers:AllowedPrivateNetworks` (`CONFIGURATION_REFERENCE.md` 2).

Heimdall reads an issue with `GET /rest/api/{2|3}/issue/{key}?fields=status,summary,assignee` and maps
`fields.status.statusCategory.key`: `new` → To do, `indeterminate` → In progress, `done` → Done. The
workflow's own status name ("Code Review", "Waiting for vendor") is shown on the chip. Any workflow works
without configuration, because every Jira status belongs to one of the three categories.

### 4.3 Status updates: webhook or polling

Without webhooks the poller reads every linked issue whose ticket is not closed once per poll interval.
It backs off exponentially on errors (interval × 2^failures, at most 6 hours) and shows the last error and
the next try on the integrations page.

With webhooks status changes arrive within seconds; the poller then runs at most every 30 minutes as a
safety net.

1. Tick **Receive webhooks** on the connection and save. Copy the **webhook secret** shown once after the
   connection was created (or generate a new one with *New secret*; the old one stops working at once).
2. The webhook URL is `https://<heimdall web origin>/api/integrations/task-trackers/webhooks/<connection id>`
   (shown on the integrations page; the BFF forwards it to the backend's
   `/api/v1/integrations/task-trackers/webhooks/<id>` without any session credentials).
3. In Jira: **Settings → System → WebHooks → Create a WebHook**
   * **Jira Cloud**: URL as above; put the secret in the *Secret* field, Jira then signs each delivery
     (`X-Hub-Signature: sha256=…`, HMAC-SHA256 of the body).
   * **Jira Data Center / Server** (no signing): URL with the secret as query parameter,
     `…/webhooks/<id>?secret=<secret>`. Use HTTPS.
   * Events: *Issue → updated* (and *deleted*, so deleted issues show as "Deleted" and keep blocking until
     unlinked). Created is not needed.
   * **JQL filter**: optional. Without one Jira sends every issue update and Heimdall ignores issues that
     are not linked (cheap, but more traffic). With one, keep it broad enough to include every project
     whose issues you link, e.g. `project in (MAINT, AUTO)`; an issue outside the filter is still updated
     by the poller.

Deliveries are refused (401) when the connection is unknown, disabled, has webhooks off, or the secret /
signature does not match, in every environment (there is no unsigned development mode). Bodies above
1 MB are refused (413).

### 4.4 Linking and creating issues

In a ticket's **Linked tasks** panel choose the Jira connection and enter a key (`MAINT-42`) or paste a
URL (`…/browse/MAINT-42`, board URLs with `selectedIssue=MAINT-42`). If Jira cannot be reached at that
moment the link is kept with status *Unknown* (it blocks) and the error, and the next sync fills it in.
*New* creates an issue in the connection's default project (`POST /rest/api/{2|3}/issue`; summary
`TKT-000042: <title>`, description with the ticket number, due date when given; Cloud gets the
description as Atlassian Document Format). The assignee is not set in Jira (Jira needs account ids).

## 5. Generic REST trackers

For trackers without a dedicated provider, a *Generic REST tracker* connection reads one task with a GET
and maps its status by value. Settings (JSON, presets for GitHub Issues, GitLab Issues and Azure DevOps
on the integrations page):

| Setting | Example | Meaning |
| --- | --- | --- |
| `statusUrlTemplate` | `{baseUrl}/issues/{key}` | GET URL of one task (`{baseUrl}`: the connection's base URL, `{key}`: the linked key, URL-encoded). Required. |
| `browseUrlTemplate` | `https://github.com/acme/line/issues/{key}` | Link shown to users (default: the status URL). |
| `statusPath` / `titlePath` / `assigneePath` / `idPath` | `fields.System.State` | Dot paths into the JSON answer; array indices allowed (`assignees.0.login`), property names may contain dots (`System.State`). |
| `doneValues` / `inProgressValues` | `["closed"]` | Status values (case-insensitive) for Done / In progress; any other value is To do, none is Unknown. |
| `authHeader` / `authScheme` | `Authorization` / `Bearer` | How the token is sent: `Bearer <token>`, `Basic` (base64 of `user:token`), `Token`, or `""` for the bare token (GitLab: header `PRIVATE-TOKEN`, scheme `""`). |
| `keyPattern` | `issues/(\d+)` | Regex with one group to extract the key from a pasted URL (default: the URL's last path segment). |
| `webhookKeyPath` / `webhookStatusPath` / `webhookTitlePath` | `issue.number` / `issue.state` | Where a webhook payload names the task and its status. Without a status path, Heimdall re-reads the task through `statusUrlTemplate`. |

Examples:

* **GitHub Issues**: base URL `https://api.github.com/repos/<owner>/<repo>`, fine-grained token with
  *Issues: read*. Webhook: *Issues* events, content type JSON, secret = the connection secret (GitHub signs
  with `X-Hub-Signature-256`).
* **GitLab Issues**: base URL `https://gitlab.example.com/api/v4/projects/<id>`, token with `read_api`.
  Webhook: *Issues events*, *Secret token* = the connection secret (sent as `X-Gitlab-Token`).
* **Azure DevOps work items**: base URL `https://dev.azure.com/<organization>/<project>`, PAT with *Work
  Items (Read)*, `authScheme: "Basic"` with an empty user name. Service hook *Work item updated* → Web
  Hooks, URL with `?secret=<secret>`.
* Trello, YouTrack and others work the same way when one GET returns the status as a value; trackers that
  express "done" only as a timestamp or a nested custom field need a dedicated provider (see
  `docs/TODO/ticketing.TODO.md`).

Generic connections are read-only: create the task in the tracker and link it by key or URL.

Webhook authentication for all providers: an HMAC-SHA256 signature of the raw body in `X-Hub-Signature-256`
or `X-Hub-Signature` (`sha256=<hex>`), or the secret itself in `X-Heimdall-Webhook-Token`, `X-Gitlab-Token`
or the `secret` query parameter.

## 6. Operations and security notes

* Outbound calls use one named HTTP client (15 s timeout, no redirects, so credentials never follow a
  redirect to another host, at most 2 MB per answer). Connections are per organization and invisible to
  other tenants; a ticket can only link through a connection of its own organization. Platform
  administrators without an active organization create platform-level connections usable for tickets
  without an organization.
* Base URLs are chosen by administrators with functional-settings rights; prefer HTTPS (plain HTTP is
  accepted for plant-internal trackers, the token then travels unencrypted).
* A connection with links cannot be deleted (409): disable it instead, or unlink first. Disabled
  connections are neither polled nor accept webhooks; their links keep their last status.
* Troubleshooting: the integrations page shows the last poll, the last webhook delivery, consecutive
  failures and the last error; each link shows its own sync error. *Refresh* in the Linked tasks panel
  re-reads all links of the ticket immediately.
