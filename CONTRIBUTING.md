# Contributing to Heimdall

The practical side of working on this repository. The principles are in
[Engineering Guidelines](docs/ENGINEERING_GUIDELINES.md) (frontend layout §2.1, backend layout and analyzers §7);
setting up the stack is in the [Developer Guide](docs/guide/DEV_GUIDE.md).

## 1. Before you start

- Start the stack with `just dev-setup` once, then `just start` (database, backend, frontend, simulator and the Windows test VM; `just start backend` for one); `just tui`
  shows them. `just status` tells you what runs.
- **Do not switch branches in the main checkout while the services run.** `dotnet watch` exits when a
  watched directory disappears and `nuxt dev` loses files mid-reload. Work in a git worktree instead:

  ```bash
  git worktree add -b feat/my-change /var/tmp/heimdall-wt/my-change master
  # ... work, test there ...
  git -C ~/Projects/heimdall merge --ff-only feat/my-change   # land it; the running services reload once
  git worktree remove /var/tmp/heimdall-wt/my-change
  ```

  In a worktree, build the backend with an out-of-repo artifacts path
  (`dotnet test ... --artifacts-path /var/tmp/heimdall-artifacts`) and link `src/frontend/web/node_modules`
  from the main tree (skip `node_modules/.cache`), then `bun x nuxi prepare`.

## 2. Branches and commits

- Branch names follow Conventional Branch: `feat/…`, `fix/…`, `chore/…`, `docs/…`, `refactor/…`, `test/…`.
- Commits follow Conventional Commits with a scope: `fix(bff): …`, `feat(agent): …`, `refactor(shared): …`,
  `docs(guide): …`. One coherent change per commit; the body says *why* and what was verified.
- Keep history linear; land with `--ff-only` (rebase or merge in the worktree first).

## 3. What a change must include

| Change | Also update |
| --- | --- |
| Behaviour visible to users or operators | `CHANGELOG.md` `[Unreleased]` under the one matching heading (Added, Security, Changed, Fixed, Removed); new secrets, migrations or one-off steps as an **Operator action** entry |
| An item from `docs/TODO/` | tick it (`- [x]`) with a short note of what was done and what remains |
| An endpoint, DTO or MQTT / SignalR contract | `docs/api/API_REFERENCE.md` |
| An environment variable or setting | `docs/guide/CONFIGURATION_REFERENCE.md` |
| An architecture decision | the matching document in `docs/architecture/` |
| A database schema change | an EF Core migration (`src/shared/Heimdall.Shared/Migrations`) or a Drizzle migration (`src/frontend/web/server/database/drizzle`); never edit an applied one |

## 4. Checks before landing

| Area | Command | Notes |
| --- | --- | --- |
| Backend + agent | `dotnet test tests/backend/Heimdall.Backend.Tests` | build must stay at 0 warnings (analyzers are on); PostgreSQL-only tests run with `HEIMDALL_TEST_POSTGRES` against a throwaway container |
| Frontend unit | `cd src/frontend/web && bun x vitest run --maxWorkers=2` | `ServerImportCycles.test.ts` guards against BFF import cycles; DB tests use `useTestDatabase()` |
| Frontend types | `vue-tsc -b --noEmit` (per `.nuxt/tsconfig.app.json` / `tsconfig.server.json`) | 0 errors |
| Simulator | `just test-simulator` | |
| Lint | `just lint` | ESLint for the frontend (0 errors; explicit `any` is a warning to work down) and ruff for Python (pyflakes, bugbear, pyupgrade for py311); the C# analyzers run in the build |
| Format | `just fmt`, then `just fmt-check` | `dotnet format` per `.editorconfig`, ESLint stylistic rules, ruff format; CI fails on an unformatted file ([Lint and format](docs/guide/LINT_AND_FORMAT.md)) |
| Docs | `just docs-check` | relative links and anchors |
| Release builds | `just check-release-backend`, `just check-release-frontend` | no dev features in `-c Release` / a production `.output` (Developer Guide 3.8) |
| End to end | `just test-e2e` | against the running stack; suites that write data are opt-in (`E2E_ALLOW_MUTATIONS=1`, `E2E_TERMINAL_TOKEN`) |

Run the suites one after another on a 15 GB machine; parallel runs make timing-sensitive tests flaky.

The table is the full round. While working, run only the tests a change can break and the full round once changes have piled up or the change is cross-cutting; the thresholds and how to pick the tests are in [.claude/CLAUDE.md](.claude/CLAUDE.md) (written for Claude, valid for everyone).

## 5. Things that bite

- **In Development the backend treats unauthenticated requests as the dev administrator.** A BFF route
  that forgets `backendAuthHeaders(event)` works locally and fails with 401 everywhere else; review every
  BFF → backend call for it.
- **Tenancy**: anything a user can read must be scoped to the caller's organisation (backend query filters,
  BFF `organizationPartitions`). Global rows are read-only for tenants.
- **Fail closed**: missing secrets, unverifiable signatures and unknown callers are refused outside
  Development / Test, never accepted with a warning.
- **The live simulator sends ~60 SignalR messages/s per dashboard**: avoid per-message reactive work in
  the UI (batch, coalesce, subscribe per station).
- **Never invent data**: show "no data" instead of a placeholder value (the agent once reported 15 % CPU
  when it could not read the counter).
- Tests must not touch the developer's running stack or dev database (the TUI test uses a fake `just`,
  unit tests use PGlite).
- **Dev and debug features go behind the build flag**, not only a runtime switch: anything that exists for
  local development, demos, tests or debugging (dev endpoints, seeding, simulations, auth shortcuts, mock
  providers, raw dumps and exports, inspection panels, persona simulation) is compiled only into dev builds. C#: `#if HEIMDALL_DEV` (a `<Controller>.Dev.cs` partial for dev actions, the
  file wrapped for dev-only types and their DI registration); add it to `DevFeatureBuildTests`. Nuxt: a dev
  route or Nitro plugin goes under `server/dev/` and is registered in `nuxt.config.ts`; other dev code sits
  behind `__HEIMDALL_DEV__` (a lazily imported component for dev UI; debug UI in `app/components/debug/`,
  imported only through a `__HEIMDALL_DEV__`-guarded `defineAsyncComponent`); a new route or literal goes into
  `tools/check_frontend_release.py`. The runtime switches (`HEIMDALL_ENABLE_DEV`, `HEIMDALL_ENABLE_DEBUG`) stay
  as the second gate.
  Developer Guide section 3.8.

## 6. Reviews

Reviewers check the change against sections 3–5, run the relevant checks, and try the feature in the
running app (the e2e suites and a browser), because unit tests alone have missed start-up failures such as
an import cycle that made every BFF request answer 500.
