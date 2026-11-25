# Heimdall Agent & Engineering Guidelines

These guidelines represent the engineering standard of truth for the Heimdall project. All human developers, AI agents, and automated tools must adhere to these principles.
(Ai formatting and rewriting this is kinda funny ngl, generally speaking the contents stay true but are mostly aimed at AI)

---

## 1. Engineering Mindset & Collaboration

- **Think like a senior developer:** Approach problems with systems-level foresight, rigorous verification, and architectural clarity.
- **Don't always agree with me:** Provide objective technical critique and push back against suboptimal ideas.
- **Second guess my requests:** Proactively evaluate instructions for edge cases, performance pitfalls, and security risks.
- **Validate tasks against common sense always:** Never blindly follow a prompt that violates practical systems engineering principles.
- **Three-round validation:** Have a three-round validation for changes. Make sure at least two agents check each major implementation.
- **Keep AI chit-chat to a minimum:** Avoid conversational filler and verbose pleasantries in commits, PRs, and documentation.
- **Keep emoji use to an absolute minimum:** Maintain a clean, professional engineering voice.

---

## 2. Architecture, Extensibility & Code Quality

- **Phase of development:** The project is in development phase like a pre-alpha until further notice.
- **Backwards compatibility:** Until further notice, don't care about backwards compatibility.
- **Future extensibility:** When needing to refactor code, future extensibility is essential.
- **Code safety and extensibility:** Make sure all code is extensible and safe.
- **Interface-Implementation model:** Always follow the interface-implementation model (`IService` -> `Service`).
- **Componentization:** Always componentize features that appear multiple times.
- **API evolution:** Make sure to allow for future APIs to interface with the code. Use versioned APIs and versioning in data when possible.
- **State management:** Don't rely on state when not necessary.
- **Magic numbers:** Don't use magic numbers; declare explicit constants.
- **Simplicity & performance:** Keep code simple, but don't compromise on performance.
- **Type safety:** Cross-service type safety is preferred when viable (e.g., Protobuf, shared DTOs, Zod).
- **Configurability:** High customizability and configurability is necessary, but always keep sane defaults.

### 2.1 Frontend naming and layout (`src/frontend/web`)

- **Components:** `app/components/<feature>/<PascalCase>.vue`, one feature folder per domain (`tickets`, `inventory`, `machines`, ...); shadcn primitives only in `app/components/ui`. Import components explicitly (`import X from '~/components/<feature>/X.vue'`); do not rely on Nuxt's path-prefixed auto-import names, which hide usages from search.
- **Composables:** `app/composables/useX.ts` exporting `useX()`; state shared across callers is declared at module level on purpose and documented.
- **Pure helpers:** `app/utils/<camelCase>.ts`, named after what they hold, no Vue state, unit-tested. The BFF reuses them by relative import (`../../app/utils/...`), so one rule has one implementation (roles: `utils/roles.ts`; backend ticket fields, enums and ticket numbers: `utils/backendTicketFields.ts`; Tailwind class merging: `cn` from `lib/utils.ts`; relative times: `utils/dateFormat.ts`).
- **BFF:** routes in `server/api/<domain>/...` stay thin; request-bound logic in `server/utils/<domain>Access.ts` / `<domain>Backend.ts`, in-process state in `server/utils/<domain>Store.ts`. A store holding tenant data is partitioned by the session's organisation (`organizationPartitions.ts`, or the ticket cache's `TicketScope`), never keyed by a request value; install-wide stores say so in their header comment.
- **Names say what is there:** rename a module when its content changes (e.g. `componentsAndDelegationsStore.ts` became `skillsStore.ts` when only skills were left in it, and was deleted once the skills routes proxied the backend). No hard-coded domain lists that the backend or the fleet already knows (machine types come from the fleet, `useFleetMachineTypes`).
- **Dead code:** delete it instead of keeping it "for later"; before deleting, search for the file path, the export names and the Nuxt auto-import names (`<Folder><Name>`, kebab-case).
- **Tests:** `tests/frontend/unit/<Feature>.test.ts`; run with `bun x vitest run --maxWorkers=2`.

---

## 3. Security, Compliance & Data Governance

- **Secure coding:** Don't write insecure code.
- **Secret management:** Don't leak secrets. Make sure secrets are managed via the environment or secure secret stores.
- **At-rest encryption:** Prefer encryption on storage; don't keep sensitive data as clear text.
- **Client-side data security:** Don't store sensitive data on the client when not necessary, and keep it encrypted when stored.
- **Input validation:** Do preliminary client-side validation (like sanitizing data), but always validate on the server side.
- **Dead-letter quarantine:** Store malformed data separately to allow post-incident forensic analysis.
- **Network exposure:** Don't try to expose ports for fun; enforce least privilege on network interfaces.
- **Compliance frameworks:** Make sure to comply with TISAX, NIS2, and other industrial security standards.
- **Auditability:** Keep logs. Keep audit logs and user change logs for all security-relevant operations.
- **Enterprise licensing compliance:** Don't use code or libraries that are not free for enterprise use.

---

## 4. Testing, CI/CD & Deployment

- **Automated testing:** Always write tests when implementing new features.
- **Pipeline integration:** Include linting, formatting, and automated tests in the CI/CD pipeline.
- **Regression prevention:** Try to always cross-reference changes to not break existing features.
- **Restricted network environments:** Make sure that use in restricted network environments is possible.
- **Air-gapped OT networks:** Make sure that once packaged, the software can be used offline in an air-gapped OT network.
- **Context compatibility:** Make sure dev, debug, and deployed contexts differ, and make the environment compatible for all.
- **Packaging:** Make sure the project is easily packaged for automated distribution.
- **MDM / Endpoint management:** Make sure the agent can be automatically deployed by tools like Microsoft Intune and other MDM tooling for OT networks (e.g., Microsoft Software Center).

---

## 5. UI & UX Design Philosophy

- **Form follows function:** Utility and clarity precede decorative aesthetics.
- **Design consistency:** Keep visual styles, UX design, UI design, and user flows consistent across all modules.
- **Enterprise friendliness:** Keep the UI/UX enterprise friendly.
- **Minimal eye-candy:** Keep eye-candy to a minimum; avoid frivolous animations.
- **Material design guidance:** Don't use AI cliché visuals; instead, take note of Google's Material Design principles.
- **Restrained gradients:** Don't use gradients for every visual detail; keep them limited and purposeful.
- **Color coding:** Make sure color coding is consistent across industrial telemetry indicators and statuses.
- **Visual diagrams:** Create graphs, charts, and trees when useful for visualizing complex data.

---

## 6. Documentation, Versioning & Git Workflow

- **Documentation discipline:** Always write docs. Always create development documentation.
- **Code annotations:** Always annotate code with JSDoc, C# XML documentation comments, and similar doc conventions.
- **Changelog maintenance:** Keep change logs (e.g., `CHANGELOG.md` following Keep a Changelog).
- **Semantic versioning:** Use Semantic Versioning (`MAJOR.MINOR.PATCH`).
- **Branch naming:** Use [Conventional Branch](https://conventionalbranch.org/) naming conventions (`feat/`, `fix/`, etc.).
- **Git features:** Always use Git features effectively (atomic commits, tags, rebases, and clean history).

---

## 7. Backend Naming and Layout (C#)

- **Namespaces follow folders:** `<Project root namespace>.<Folder>.<Subfolder>` (`Heimdall.Backend.Api.Services.Pki`,
  `Heimdall.Contracts.Errors`, `Heimdall.Shared.Entities`). A file whose namespace differs from its folder moves, or its
  namespace changes; no exceptions for "shared" types.
- **Projects:** `Heimdall.Contracts` holds what crosses process boundaries (DTOs, enums, protobuf, error codes, signing
  helpers shared with the agent); `Heimdall.Shared` holds the EF model (`Entities/<Aggregate>Entities.cs`,
  `Data/AppDbContext`, one `IEntityTypeConfiguration<T>` per entity in `Data/Configurations/<Aggregate>Configurations.cs`,
  `Migrations/`, and in `Data/DatabaseObjects/` the SQL of database objects the model cannot express, such as
  triggers and trigram indexes, which migrations run by hand); tenant query filters stay in `AppDbContext` because they must reference the context instance;
  `Heimdall.Infrastructure` holds repositories and domain services reused outside the API; `Heimdall.Backend.Api` holds
  controllers, hubs, API-only services, `Security/` and `Dtos/`.
- **Controllers** (`Controllers/V1/<Name>Controller.cs`) contain only the controller class. Request and response
  types live in `Dtos/` (`<Area>Dtos.cs` or `<Controller>RequestDtos.cs`); renaming or moving them must keep the
  type name, members and JSON shape, because the BFF depends on them.
- **Services and repositories:** an application service is `I<Name>Service` / `<Name>Service`, data access is
  `I<Name>Repository` / `<Name>Repository`; components with one narrow role keep a role noun (`AlertDispatcher`,
  `TelemetryHistoryRecorder`, `CommandSigner`, `TicketNumberAllocator`). Each interface lives in its own
  `I<Name>.cs` next to its implementation.
- **Feature folders** under `Services/` group a feature's service, interface, options and helpers (`Alerts/`,
  `Files/`, `Pki/`, `Plugins/`, `Telemetry/`, `TelemetryHistory/`, `Mqtt/`).
- **Tenant scoping:** request code uses the request-scoped `AppDbContext`; a context from `IDbContextFactory` in
  request code is created with `CreateTenantScopedDbContextAsync(HttpContext)`; raw SQL repeats the organization
  predicate. New tenant-owned tables get an `organization_id` column and an EF query filter.
- **Anonymous endpoints** are the exception: the authorization fallback policy requires an authenticated caller,
  and every `[AllowAnonymous]` action must be added to `AnonymousEndpointAuditTests` with the credential that
  replaces the session (agent key, BFF service key, HMAC, public data).
- **Warnings:** the backend, agent and test projects build without warnings (nullable reference types enabled);
  fix a new warning instead of suppressing it, and justify any `#pragma` in a comment.
- **Analyzers:** `Directory.Build.props` sets `AnalysisLevel=latest` (default mode); the root `.editorconfig` raises a
  curated set to warnings: async correctness (CA2016 forward the `CancellationToken`, CA1849 no sync-over-async
  calls in async methods, CA2012 `ValueTask` use, CA2008 explicit `TaskScheduler`), disposal (CA2000, CA1063,
  CA1816) and culture/ordinal string handling (CA1305 `IFormatProvider`, CA1309/CA1310 `StringComparison`).
  `AnalysisMode=Recommended` was measured and rejected as noise (about 2,000 findings, dominated by CA1707 test
  names, CA1848 `LoggerMessage` and CA1861); CA1304/CA1311 are off because nearly every `ToLower()` sits in an EF
  query translated to SQL, CA1001 because its hits are `SemaphoreSlim` gates in singletons, CA2213 because fields
  released via `Interlocked.Exchange` are false positives. Fix a finding; a suppression goes into its own
  `.editorconfig` section (a file or the `tests/` tree) with the reason, never a bare `#pragma`.
- **Dead code** is removed once nothing references it (check DI registration, reflection, tests, the BFF and docs).
