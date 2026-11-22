# Agent

## Plugins (design: `docs/architecture/AGENT_PLUGINS.md`)
- [x] Manifest schema 2 (kind, capabilities, agent version range, target OS, dependencies, configuration schema, service options); schema-1 manifests still load as Command plugins with the legacy capability set.
- [x] Signed manifest authoritative: kind / capabilities / versions come from the double-signed package, not from the unsigned copy in the bundle.
- [x] Capability policy (`AllowedPluginCapabilities`) enforced at install, rollback, every start / execution and in the plugin context (secrets, process launch, paths); a remote config update cannot widen it.
- [x] Installed plugins persist (`<state>/plugins`, current + previous version, re-verified at start); upgrade keeps the previous version, downgrade refused, rollback swaps back.
- [x] Service plugins supervised by `PluginHost`: reconcile on install / settings change, restart back-off, hang detection by health checks, crash-loop limit, clean stop on shutdown.
- [x] Per-plugin settings (`Plugins.<id>.Enabled` / `.Configuration`), schema-validated, secrets redacted everywhere.
- [x] Status reporting: inventory component `plugin:<id>` per plugin, `/api/plugins`, short list in `/api/status`.
- [x] Signed `PLUGIN_CONTROL` command (start / stop / restart / rollback / configure / action) and backend endpoint `POST api/v1/AgentCommand/{id}/plugin-control`.
- [x] Built-in plugin abstraction (`IBuiltInPlugin`); first built-in: kiosk browser.
- [x] (owner decision 2026-11-16: declared per plugin in the signed manifest, `Confinement.Level` `standard` / `strict` / `none`; systemd-run on Linux, Job object on Windows, fail closed, `AllowUnconfinedPlugins` as the host's opt-in) OS-level confinement of process plugins, derived from the declared level and capabilities.
- [ ] Confinement, not verified on a real host: start a `standard` and a `strict` plugin on a Linux agent running as root (unit properties, loopback-only network, stop behaviour of the transient unit) and on a Windows agent (Job object assignment, process limit, UI restrictions).
- [ ] Confinement on Windows beyond the Job object: run process plugins under a dedicated low-privilege account (ACLs, firewall rule per account) or in an AppContainer, so `strict` and network limits can be applied there; until then such plugins need `AllowUnconfinedPlugins`.
- [ ] The Job object is assigned after the process started (no suspended start through `Process.Start`): a plugin could start a child before the assignment. Use `CreateProcess` with `CREATE_SUSPENDED` (as `WindowsServiceAccountProcess` does for LocalService) to close the gap.
- [ ] PLC access API for plugins (`plc.read` / `plc.write` are declared and policy-checked; there is no plugin-facing PLC read / write endpoint yet).
- [ ] Automatic rollback when an upgraded service plugin crash-loops right after the upgrade.
- [ ] Persist operator stops across agent restarts (today a stopped service plugin starts again after an agent restart if it is enabled).
- [x] Frontend: plugin status per client PC (from the `plugin:<id>` components), start / stop / restart / rollback / configure buttons calling `plugin-control` (BFF `POST /api/clients/{id}/plugin-control`), schema-driven settings form from the registered manifest. (The browser-local `usePlugins.ts` catalogue of invented plugins was removed, review ui-10; agent plugins are on `/dashboard/plugins`.)
- [ ] Configure form for built-in plugins and for callers without `PluginManagement`: the frontend has no configuration schema for them (built-in plugins are not registered; `GET /api/v1/plugin` needs `PluginManagement`), so they get a JSON editor. Backend: report the schema (and the redacted effective configuration) in the `plugin:<id>` status, or an `EndpointConfigManagement` endpoint for a manifest's schema.
- [ ] Plugin actions (`PLUGIN_CONTROL action`, e.g. the kiosk browser's `reload` / `navigate`) have no UI: the status does not list a plugin's actions.
- [ ] Backend: validate uploaded manifests with `PluginManifestRules.Validate` at registration (the agent validates at install); show `capabilities` for review before countersigning.
- [ ] Health endpoint convention for process service plugins (today: alive = healthy).
- [ ] `PLUGIN_CONTROL` configure payloads with secrets (e.g. the kiosk token) are stored in plain text in `queued_agent_commands` like `UPDATE_CONFIG`; encrypt command payloads at rest.

## Kiosk browser (`heimdall.kiosk-browser`)
- [x] Headless / Kiosk / App modes; Edge / Chrome / Chromium discovery on Windows and Linux; dedicated profile; loopback DevTools; health via `/json/version` + page target; restart with back-off; `Browser.close` then kill on stop.
- [x] Token delivered by DevTools navigation (never on the command line), redacted in logs and statuses, in the launch spec only with the local API key.
- [x] Visible modes delegated to the tray runner when the agent cannot show windows (Windows service, session 0); tray re-opens the window; agent monitors and reloads it over DevTools.
- [x] Actions: reload, navigate (same origin only), screenshot (`GET /api/kiosk/screenshot`), status.
- [x] Verified against a real headless Chrome on Linux (`KioskBrowserRealChromeTests`, `HEIMDALL_TEST_CHROME`).
- [x] Verified live on the dev workstation (2026-11-14): dev agent + `nuxi dev` + backend, plugin enabled through `PUT /api/plugins/heimdall.kiosk-browser/settings`: headless Chrome 157 opened `/terminal/machine/<id>`, health Healthy, screenshot over the local API (401 without the key), `kill -9` of the browser restarted it (restarts 1). Found and fixed there: page commands acted on the first tab, which on that machine was a sign-in tab a policy-installed Chrome extension opened in the fresh profile, so the screenshot showed the wrong page. They now select the tab on the kiosk origin, else `about:blank`, else the first tab (`CdpClient.SelectPage`, `KioskPageSelectionTests`). Consider `--disable-extensions` only as an opt-in: policy-forced extensions load anyway.
- [x] Run on the Windows test VM (2026-11-14, `WINDOWS_AGENT_TESTING.md` §7.1): headless from the service (fixed: Edge exits 1002 as LocalSystem, now started as LocalService), App mode via the tray hand-off (fixed: StrictMode crash on an omitted `windowX`, `localhost` -> `::1` timeouts), Edge discovery, topmost docked overlay, re-open after the window is killed. Kiosk (full-screen) mode uses the same hand-off but was not run separately.
- [x] Windows Kiosk (full-screen) and App modes with the real terminal page from the VM (2026-11-14; frontend served on an allowed port). Found there: the tray-opened browser carried the token on its command line; the agent now navigates tray windows to the token URL over DevTools.
- [ ] A physical (non-VM) Windows IPC with a touch display and an HMI underneath the App overlay.
- [ ] Verify under the packaged Linux unit (`heimdall-agent` user, `NoNewPrivileges`, `ProtectHome=read-only`): browser sandbox vs. `noSandbox`, writable profile directory.
- [ ] DevTools over a pipe (`--remote-debugging-pipe`) instead of a loopback port, so other local processes cannot control the browser or read the token.
- [ ] Screenshot / remote view to the backend (upload on request, live view in the client PC panel); today the screenshot is local-API only and `PLUGIN_CONTROL action screenshot` only reports the size.
- [ ] Re-navigate when the page leaves the terminal site or shows a browser error page (today health only checks that a page exists).
- [ ] Session 0 alternative: launch the visible browser into the active console session from the service (`WTSQueryUserToken` + `CreateProcessAsUser`) for IPCs without a tray runner.
