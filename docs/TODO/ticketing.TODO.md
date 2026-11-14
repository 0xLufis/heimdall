# Ticketing TODO

## Versioned error catalog (2026-11-14)

Scope: `App.Infrastructure/Services/ErrorCatalog/*`, `TicketTemplateController`, `MachineRaisedTicketService`,
`MaintenanceTicketRepository.CreateAsync`, migration `ErrorCatalogVersioning`; web `TicketErrorDefinitionCard.vue`,
`pages/dashboard/tickets/templates.vue`. Design and PLC contract: `docs/plc/ERROR_REPORTING.md`.
Tests: `tests/backend/App.Backend.Tests/ErrorCatalogVersioningTests.cs` (one `[PostgresFact]`),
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
- [ ] Concurrent catalog writes allocate the next revision as max + 1; two writes at the same moment make one of them
  fail on the unique (organization, revision) index (409/500 retry). A counter row with `UPDATE ... RETURNING` would
  serialise them.
- [ ] Swapping two *names* within one import passes the application check but trips the (organization, error_code)
  unique index statement by statement; rename through a temporary name or make the index deferrable.
- [ ] The edge agent has no alarm-to-ticket path of its own; when it gets one, send `errorNumber` + `catalogVersion`.
- [ ] Ticket list and search read `alarmCode` only; filtering by resolved definition (`errorDefinitionId`) is not wired.
