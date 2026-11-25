# UI

## Navigation

- [x] Sidebar grouped by task (Overview, Maintenance, Assets, Monitoring, Automation & Configuration, People & Access, Administration), collapsible sections with the state kept per browser.
- [x] Group views in the sidebar: Personnel Groups and Dedications (Maintenance, next to Delegations); the machine-group overview and detail pages live under Machine Groups (Assets).
- [x] "Integrations" entry (external task boards, Jira) under Automation & Configuration (`/dashboard/integrations`).

## Loading states

- [x] Shared skeleton components and a route-level skeleton in the dashboard layout while a navigation loads.
- [x] Server-rendered skeletons for client-loaded pages (overview, tickets, machines, Client PCs, inventory, telemetry, analytics, users, scripts, organisations, detail pages).
- [x] Skeletons for pages whose data loads in child components: machine groups (overview and structure editor), delegations, ticket templates, plant map (canvas, anchors, KPI ticker), security groups (mappings, OUs, API keys), PKI, system settings, telemetry configure / stream / templates, template studio; tab bodies loaded on a click (certificates and security tabs, trend chart). `SkeletonCoverage.test.ts` sweeps every dashboard page and the components it renders, with an allow-list carrying the reason for each page that renders without data.
- [ ] Server-side data for the dashboard pages (`useAsyncData` with the request cookie forwarded) so SSR can render content instead of skeletons where the data is cheap.
