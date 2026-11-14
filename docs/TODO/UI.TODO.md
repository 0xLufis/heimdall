# UI

## Navigation
- [x] Sidebar grouped by task (Overview, Maintenance, Assets, Monitoring, Automation & Configuration, People & Access, Administration), collapsible sections with the state kept per browser.
- [x] Group views in the sidebar: Personnel Groups and Dedications (Maintenance, next to Delegations); the machine-group overview and detail pages live under Machine Groups (Assets).
- [ ] "Integrations" entry (external task boards, Jira) under Automation & Configuration once the page exists.

## Loading states
- [x] Shared skeleton components and a route-level skeleton in the dashboard layout while a navigation loads.
- [x] Server-rendered skeletons for client-loaded pages (overview, tickets, machines, Client PCs, inventory, telemetry, analytics, users, scripts, organisations, detail pages).
- [ ] Skeletons inside `components/tickets/*` (machine groups manager, delegations manager, ticket templates) and the plant map, security groups and PKI pages - today they get the route-level skeleton only.
- [ ] Server-side data for the dashboard pages (`useAsyncData` with the request cookie forwarded) so SSR can render content instead of skeletons where the data is cheap.
