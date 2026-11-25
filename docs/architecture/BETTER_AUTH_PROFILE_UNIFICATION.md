# Better-Auth Profile Unification & Universal User Enforcement

This document specifies the architectural model and runtime guarantees ensuring that **no user can exist or be referenced anywhere in Heimdall without a registered Better-Auth user profile** (`auth.user` / `Heimdall.Shared.Entities.AuthUser`).

---

## 1. Context & Architectural Challenge

Prior to unification, several subsystems across the Heimdall platform referenced user identifiers that originated outside the primary Better-Auth database:

- **Active Directory & Entra ID Security Group Mapping / Org Sync**: External directory user IDs (e.g. `usr-test-entra-001`) synced into Heimdall organizations caused database-level foreign key constraint failures (`member_user_id_user_id_fk`) in PostgreSQL when enrolled into `auth.member` before an `auth.user` row was provisioned.
- **Legacy OU Approval Mappings**: Default approver strings (`it_admin`) or hardcoded mock references (`usr-sally-01`) lacked formal user profiles.
- **Maintenance Ticketing**: Tickets and comments referenced author, reporter, and assigned technician IDs (`usr-op-01`..`06`, `usr-tech-01`..`04`, `usr-admin`) that were held only in client-side stores or mock arrays.
- **Technician Routing & Candidate Management**: Routing rules and out-of-office delegations referenced candidate technician IDs (`tech-01`..`05`, `tech-alice`, `usr-sally`, `usr-kovacs`, etc.) that were not guaranteed to exist in the database.
- **Dev principals**: the telemetry agent bot (`usr-autonomous-agent`) and the development bypass principal (`dev-admin-id`) operated without guaranteed database records. (The former `outside-it-automation-bot` / `usr-automation-bot` system-administrator profiles were removed: automation API keys carry scopes only, never a user.)

---

## 2. Current Model: Referencing a User Never Creates One

The original design provisioned an `auth.user` row (`<id>@factory.corp`, default role) for any id a ticket comment, an alert or a directory sync referenced (`ensureBetterAuthProfile`). That turned every reference into an account and was removed. Accounts are now created only by sign-up, invitation, SSO provisioning, the seed scripts (`just db-seed`, `just demo-seed`) and, in dev builds, the dev boot (`ensureAllBetterAuthProfiles`). A reference to an unknown id is recorded as given (comments) or refused (directory sync answers 404).

---

## 3. Implementation Details

### 3.1 Central Master Registry & Provisioning Engine

- **Module**: `frontend/web/server/utils/authProfiles.ts`
- **Master Profile Catalog (`MASTER_SYSTEM_USER_PROFILES`)**:
  - **14 Demo Personas**: `usr-sysadmin-1`, `usr-director-1`, `usr-plant-eng-1`, `usr-senior-eng-1`, `usr-heimdall-admin-1`, `usr-itadmin-1`, `usr-itsiteadmin-1`, `usr-engadmin-1`, `usr-op-planner-1`, `usr-gl-assy-1`, `usr-ferenc`, `usr-eng-robotics-1`, `usr-tech-welding-1`, `usr-manager-andras`.
  - **11 Ticketing Actors**: `usr-op-01` through `usr-op-06`, `usr-tech-01` through `usr-tech-04`, `usr-admin`.
  - **14 Technician Candidates & Dedication Users**: `tech-01` through `tech-05`, `tech-alice`, `tech-sally`, `tech-orwell`, `tech-kovacs`, `usr-sally`, `usr-orwell`, `usr-katalin`, `usr-varga`, `usr-nemeth`, `usr-horvath`, `usr-pap`.
  - **2 Agent & Dev Identities**: `usr-autonomous-agent`, `dev-admin-id` (the two automation bot profiles were removed later).
- **Functions** (dev boot only; no production route imports the module):
  - `ensureAllBetterAuthProfiles()`: inserts the catalogued identities that are missing from `auth.user` on a dev Nitro boot (`server/dev/plugins/ensureAdminUser.ts`); existing rows are never modified.
  - `getAllKnownUserProfiles()`: the catalogue plus the plant dataset users, as read by `ensureAllBetterAuthProfiles`.

### 3.2 Directory Sync & Foreign Key Protection

- **Module**: `frontend/web/server/utils/securityGroupOrgSync.ts`
- `syncUserSecurityGroupsToOrganizations` enrols an existing account only: an unknown user id is refused with 404 before any organisation or `auth.member` row is written. A database failure is thrown to the caller (it used to be answered with invented `mock-org-<slug>` enrolments).
- Active Directory OU governance lives in the backend (`ad_ou_governances`); the approver is the signed-in caller, so no profile is provisioned for it (approvers used to be created as `it_admin`).

### 3.3 Maintenance Ticketing Hardening

- **Frontend BFF**: `frontend/web/server/utils/ticketsStore.ts`, `api/tickets/index.post.ts`, `api/tickets/[id]/comments.post.ts`
- **Backend API**: `backend/Heimdall.Backend.Api/Controllers/V1/MaintenanceTicketController.cs`
- Creating a ticket or a comment creates no account: the BFF records the comment author as given (the session user on `POST /api/tickets/{id}/comments`), and the backend refuses unknown assignees with 400.

### 3.4 Technician Candidates & Assignment Rules

- **Backend API**: `backend/Heimdall.Backend.Api/Controllers/V1/TechnicianController.cs` stores the rules; the BFF route `POST /api/technicians/rules` checks the dedication governance (`server/utils/technicianRulesStore.ts`) and forwards. The BFF keeps no rules or absences of its own.
- Rules name existing people only: the backend refuses unknown `technicianId` / `backupTechnicianId` with 400.

### 3.5 Pipeline & Database Initialization

- **Seed Pipeline**: `seed_data/seed_pipeline.py`
- Incorporates `ADDITIONAL_SYSTEM_USERS` to generate transactional `INSERT ... ON CONFLICT DO UPDATE` statements in `seed_data/incremental_seed.sql`.
- Applied seed yields **107 users** in `auth.user` (60 synthetic factory users + 47 system/persona/technician identities) and **196 organization memberships** in `auth.member`.

---

## 4. Verification & Quality Gates

All assertions and database integrity rules are validated across both frontend and backend suites:

1. **.NET Backend Suite (`dotnet test`)**: 208/208 tests passed (0 failures).
2. **Frontend & BFF Suite (`npx vitest run`)**: 41/41 test files passed, 332/332 tests passed (0 failures).
3. **Database Constraints**: Zero `member_user_id_user_id_fk` errors during full Entra SSO integration runs (`AzureSsoAndEntraIntegration.test.ts`).
