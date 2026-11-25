# Backup and Recovery

What a Heimdall installation must back up, how, and how to restore it. Settings are explained in the
[Configuration Reference](CONFIGURATION_REFERENCE.md); the production stack in the
[Production & Staging Guide](PRODUCTION_AND_STAGING_GUIDE.md) and [Deployment & HA](../DEPLOYMENT_HA.md).

## 1. What holds state

| Store | Contents | Back up? |
| --- | --- | --- |
| **PostgreSQL** (one database, schemas `backend` and `auth`) | everything durable: plant model, tickets, inventory and its usage ledger, telemetry minute history, alerts, users, sessions, MFA enrollments, organisations, PKI (CA certificates **and their private keys**), trust store, plugins, uploaded files (attachments, 3D models), automation key hashes, audit records | **yes**, the primary backup |
| **Secrets** (environment / secret store) | `HEIMDALL_ENCRYPTION_KEY`, `HEIMDALL_MASTER_PRIVATE_KEY`, `BETTER_AUTH_SECRET`, `HEIMDALL_AGENT_KEY`, `HEIMDALL_BFF_SERVICE_KEY`, `COPIA_WEBHOOK_SECRET` | **yes**, separately from the database |
| **Redis** | cache, cache namespaces, shared station freshness | no: rebuilt automatically after a restart |
| **Edge agents** (per controller) | `agent.json`, the state directory (identity, `local-api.key`, `spool.key`, `command-nonces.json`, OPC UA PKI) and the spool | per controller, see section 5 |

**The encryption key is part of the database backup.** Columns such as the Heimdall CA private keys, the
software licence keys and MFA secrets are AES-256-GCM encrypted with keys derived from
`HEIMDALL_ENCRYPTION_KEY` (backend and BFF). A database restored without the same key loses the CA (no new
certificates, no CRL signing), the licence keys and every MFA enrollment. Store the key with the backups'
access controls but not inside the same file.

**The command-signing key is trusted by every agent.** Losing `HEIMDALL_MASTER_PRIVATE_KEY` means agents
reject all new commands until each one is given the new public key (`ServerPublicKey`); keep it in the
secret store and its backup.

## 2. Database backups

Logical backups with `pg_dump` in custom format (one file, restorable per table):

```bash
# production compose (container heimdall_prod_postgres)
docker exec heimdall_prod_postgres pg_dump -U "$POSTGRES_USER" -Fc "$POSTGRES_DB" \
  > "backups/heimdall-$(date +%Y%m%d-%H%M).dump"

# roles and grants (once, and after role changes)
docker exec heimdall_prod_postgres pg_dumpall -U "$POSTGRES_USER" --roles-only > backups/roles.sql
```

- Run it at least daily and before every upgrade (migrations change the schema; see the changelog's
  *Operator action* entries). Keep several generations off the database host.
- Uploaded files live in the database (`StoredFiles`), so dumps grow with attachments and 3D models.
- The telemetry minute history is pruned by `Telemetry:HistoryRetentionDays`; dumps contain only what is
  retained.
- For point-in-time recovery, add WAL archiving (e.g. `pgBackRest`, `wal-g`) on top; the logical dump is
  the portable baseline and works across PostgreSQL major versions.

## 3. Restore

```bash
just prod-down
docker compose -f docker-compose.prod.yml up -d postgres
docker exec -i heimdall_prod_postgres psql -U "$POSTGRES_USER" -d postgres < backups/roles.sql   # if roles are missing
docker exec -i heimdall_prod_postgres pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists \
  < backups/heimdall-<time>.dump
just prod-up
```

Then check:

1. The backend starts without migration errors (`dotnet ef database update` only applies migrations newer
   than the dump). A dump taken before the EF migrations were squashed (its history ends with
   `20261118194559_AuditLogImmutability`) is baselined once with `infra/database/baseline-existing-database.sql`
   first ([Admin guide, section 9](ADMIN_GUIDE.md#9-upgrades)).
2. `/dashboard/admin/pki` shows the active Heimdall CA (the encryption key matches; otherwise its key cannot
   be read) and an MFA-enrolled user can sign in.
3. Agents reconnect (`GET /api/v1/admin/mqtt-ingestion` counts devices) and queued commands are accepted
   (the signing key matches).
4. Sessions issued after the dump are gone; users sign in again.

Restoring into a newer PostgreSQL major version is the same procedure (the dump is portable); for the
in-place 16 → 18 upgrade of an existing volume use `just prod-pg-upgrade`.

## 4. Practise it

Restore the latest dump into a scratch instance regularly, for example a throwaway container, and run the
checks above. A backup that has never been restored is an assumption, not a backup. (`--no-owner --no-privileges` because the
scratch instance lacks the runtime roles; rehearsed on 2026-11-13 with a dev dump: restore without errors.)

```bash
docker run -d --name heimdall-restore-test -e POSTGRES_PASSWORD=x postgres:18-alpine
docker exec -i heimdall-restore-test psql -U postgres -c "create database heimdall_db"
docker exec -i heimdall-restore-test pg_restore -U postgres -d heimdall_db --no-owner --no-privileges < backups/heimdall-<time>.dump
docker exec heimdall-restore-test psql -U postgres -d heimdall_db -c "select count(*) from backend.maintenance_tickets"
docker rm -f heimdall-restore-test
```

## 5. Edge agents

- **Configuration** (`agent.json`, `agent.env`) is ordinary configuration management; keep it in your
  deployment tooling.
- **Identity** (`state/identity.json`) records the machine identifier that ties the controller to its
  client PC record. The identifier is read from the hardware or the OS (SMBIOS UUID, Windows `MachineGuid`,
  `/etc/machine-id`) whenever one of them answers, so it survives a reinstall on the same board; the file
  matters when none answers (the identifier was generated) or a source is temporarily unreadable. A
  controller that comes back under another identifier registers as a new client PC, without the old one's
  history, station bindings and certificates.
- **Keys**: losing `state/spool.key` makes the spool unreadable (the data is lost, the agent continues);
  losing `state/local-api.key` only means a new key is generated; `state/command-nonces.json` is replay
  protection and can be lost safely.
- On Windows HMIs with the Unified Write Filter, these paths must be excluded
  (`Set-HeimdallUwfExclusions.ps1`), otherwise every reboot "restores" them to the image state.

## 6. Dev machine

`just dev-setup` rebuilds a dev database from migrations and seeds. Before risky experiments on a dev
database you want to keep, dump it the same way:
`docker exec postgres_heimdall pg_dump -U postgres -Fc heimdall_dev_db > /var/tmp/heimdall_dev_db.dump`.
