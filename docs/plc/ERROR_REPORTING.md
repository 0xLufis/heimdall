# PLC error reporting and the versioned error catalog

How a PLC (directly through a gateway, through the edge agent, or through the fleet simulator) reports an error that
opens a ticket, and how Heimdall maps the reported code to an error definition. Server side:
`Heimdall.Infrastructure/Services/ErrorCatalog/` (`ErrorCatalogVersioning`, `ErrorCodeResolver`); catalog management in
`TicketTemplateController` (`/api/v1/ticket-templates`), UI on *Tickets > Templates*.

## 1. The error catalog

Each organization has one error catalog (the ticket error templates); a shared catalog (no organization) is the
fallback for every organization. An error definition has:

| Field | Meaning |
| --- | --- |
| `id` | Stable identity. Never changes, also not when the definition is renamed or renumbered. |
| `errorCode` | Symbolic name, the PLC enum member (`E_GRIPPER_TIMEOUT`, `E-MOT-01`). Upper case, unique in the catalog. |
| `numericCode` | Optional number the PLC reports (`4012`). Unique in the catalog among current definitions. |
| descriptions, category, group, tags, ... | Content shown on the ticket. |
| `currentVersion` | Latest version (1, 2, 3 ...). |

**Versions are immutable.** Every change of a definition's content (number, name or any other field) records a new
version (`ticket_error_template_versions`: definition id, version, content snapshot and SHA-256 hash, catalog revision,
valid-from, change kind `Created` / `Renumbered` / `Renamed` / `Content` / `Retired`). Old versions are never changed
or deleted; deleting a definition records a `Retired` version. Saving or importing unchanged content records nothing.

**Catalog revision.** Each write that changes at least one definition gives the catalog the next revision
(1, 2, 3 ..., per organization). `GET /api/v1/ticket-templates/catalog` returns the current revision and its history;
the templates page shows it as *Catalog rev. N*, and the TwinCAT export (`E_HeimdallErrorCode.TcDUT`) carries it as
`{attribute 'heimdall_catalog_revision' := 'N'}`. The enum values of the export are the catalog's `numericCode`s
(falling back to the sample FB error word, then a positional number for definitions without a numeric code: give
every definition a numeric code before compiling it into a PLC).

Imports (`POST /api/v1/ticket-templates/import`) match each entry by `id`, then by `errorCode`, then by
`numericCode`: an entry with a new name and a known number renames that definition; an entry with a known name and a
new number renumbers it; two numbers may be swapped in one import. An import that would leave two definitions with one
name or number is refused (409) as a whole.

## 2. What a PLC may send

`POST /api/v1/tickets/machine-raised` (`MachineRaisedTicketRequestDto`; agent key or BFF service key, see
`docs/api/API_REFERENCE.md` 1.4). Error fields, all optional:

| Field | Since | Meaning |
| --- | --- | --- |
| `alarmCode` | always | Free-form code as the controller has it. A number (`"4012"`, `"0x0FAC"`) is read as the numeric code, anything else as the symbolic name. Stored on the ticket exactly as sent. |
| `errorNumber` | versioned catalog | Numeric code (`4012`). |
| `errorName` | versioned catalog | Symbolic name (`E_GRIPPER_TIMEOUT`). Case-insensitive; `_` and `-` are equivalent (PLC enums cannot contain `-`). |
| `catalogVersion` | versioned catalog | Catalog revision the PLC program was built against (the DUT attribute above). |
| `errorVersion` | versioned catalog | Version of the definition the client knows. |

Kiosk terminals (`POST /api/terminal/ticket`) accept `errorCode`, `errorNumber`, `catalogVersion`, `errorVersion`;
Lua scripts `tickets.create{ alarm_code, error_number, catalog_version }`; the generic ticket API the ticket fields
`alarmCode`, `reportedErrorNumber`, `reportedErrorName`, `reportedCatalogRevision`, `reportedErrorVersion`.

Recommended for new PLC programs: send `errorNumber` (or `errorName`) **and** `catalogVersion`.

## 3. Resolution

The server resolves the reported code when the ticket is opened, on every path (machine-raised, kiosk, generic API,
Lua), searching the ticket organization's catalog and then the shared one. First hit wins:

1. `catalogVersion` stated: the definitions as they were **at that revision**. A PLC with old firmware that still
   sends `4012` after 4012 was reassigned gets the definition 4012 meant at its revision, at the version valid then.
2. The current catalog: by name and number together, then by name, then by number.
3. History: any earlier version whose name or number matches (renamed, renumbered or deleted since), the most
   recent first.
4. Otherwise the ticket is still opened, marked **Unresolved**, with the raw code.

A stated `errorVersion` of the resolved definition is used when that version carries the reported name or number.

The ticket stores what was sent (`alarmCode`, `reportedErrorNumber`, `reportedErrorName`, `reportedCatalogRevision`,
`reportedErrorVersion`) and, server-owned, the result: `errorDefinitionId`, `errorDefinitionVersion`,
`errorCatalogRevision`, `errorResolution` (`CatalogRevision`, `Current`, `History`, `Unresolved`; null when no code
was sent). `GET /api/v1/tickets/{id}` adds the resolved version snapshot as `errorDefinition`; the machine-raised
receipt carries `errorResolution`, `errorDefinitionId`, `errorDefinitionVersion`, `errorCatalogRevision`.
`GET /api/v1/ticket-templates/resolve?code=&number=&name=&catalogVersion=&errorVersion=` answers the same resolution
without opening a ticket (for integrators checking their numbering).

## 4. Compatibility guarantees

- A PLC that sends only `alarmCode` (name or number) keeps working unchanged: same endpoint, same required fields,
  same `201` answer (the receipt only gained fields).
- An unknown code never fails the ticket: it opens with `errorResolution = Unresolved`.
- Renaming or renumbering a definition never breaks an older PLC: the old name or number still resolves through the
  history, and exactly through `catalogVersion` when the PLC sends it.
- A number reassigned to another definition resolves to the **current** owner unless the PLC states the older
  `catalogVersion`: PLCs that may run old firmware after a renumbering should send `catalogVersion`.
- Ticket links to a definition version never dangle: versions are immutable and survive deletion of the definition.
- Existing templates were migrated to version 1 at catalog revision 1 (migration `ErrorCatalogVersioning`); they
  have no numeric code until one is set.
