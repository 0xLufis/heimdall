namespace App.Agent.Daemon.LocalApi;

/// <summary>
/// The agent's self-contained diagnostic dashboard (<c>GET /</c>), served without external dependencies.
/// Read-only calls go straight to the local API; calls that change state send the local API key the
/// operator types into the page (kept in <c>sessionStorage</c> for the tab only).
/// </summary>
public static class AgentDashboardPage
{
    /// <summary>The complete HTML document.</summary>
    public const string Html = @"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Heimdall Industrial Edge Node</title>
    <style>
        :root {
            --bg-base: #0c0e12;
            --bg-card: #15181e;
            --bg-card-header: #1e232b;
            --border: #232730;
            --text-primary: #f4f5f6;
            --text-secondary: #8b949e;
            --accent-steel: #495464;
            --accent-sage: #57715b;
            --accent-emerald: #10b981;
            --accent-amber: #a37238;
            --accent-rose: #992828;
            --code-bg: #0d1117;
        }
        * { box-sizing: border-box; margin: 0; padding: 0; }
        body {
            font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif;
            background: var(--bg-base);
            color: var(--text-primary);
            padding: 1.5rem;
            line-height: 1.5;
        }
        .container { max-width: 1280px; margin: 0 auto; }
        header {
            display: flex;
            align-items: center;
            justify-content: space-between;
            padding-bottom: 1.25rem;
            border-bottom: 1px solid var(--border);
            margin-bottom: 1.5rem;
            flex-wrap: wrap;
            gap: 1rem;
        }
        .brand { display: flex; align-items: center; gap: 0.85rem; }
        .logo-box {
            width: 44px; height: 44px; border-radius: 10px;
            background: rgba(73, 84, 100, 0.25); border: 1px solid rgba(73, 84, 100, 0.5);
            display: flex; align-items: center; justify-content: center;
            font-weight: 900; color: #cbd5e1; font-size: 1.3rem; letter-spacing: -0.05em;
        }
        .title h1 { font-size: 1.25rem; font-weight: 800; letter-spacing: -0.025em; color: #ffffff; }
        .title p { font-size: 0.75rem; color: var(--text-secondary); text-transform: uppercase; font-weight: 700; letter-spacing: 0.05em; }
        .header-actions { display: flex; gap: 0.6rem; align-items: center; flex-wrap: wrap; }
        .pill {
            display: inline-flex; align-items: center; gap: 0.4rem;
            font-size: 0.7rem; font-weight: 700; text-transform: uppercase;
            padding: 0.25rem 0.65rem; border-radius: 9999px;
            background: rgba(87, 113, 91, 0.2); color: #86efac; border: 1px solid rgba(87, 113, 91, 0.4);
        }
        .pill-dot { width: 7px; height: 7px; border-radius: 50%; background: #4ade80; }
        .pill-muted {
            background: rgba(73, 84, 100, 0.2); color: #94a3b8; border: 1px solid rgba(73, 84, 100, 0.4);
        }
        .pill-muted .pill-dot { background: #64748b; }
        .pill-amber {
            background: rgba(163, 114, 56, 0.2); color: #fcd34d; border: 1px solid rgba(163, 114, 56, 0.4);
        }
        .pill-amber .pill-dot { background: #f59e0b; }
        .grid {
            display: grid;
            grid-template-columns: repeat(auto-fit, minmax(380px, 1fr));
            gap: 1.25rem;
            margin-bottom: 1.5rem;
        }
        .card {
            background: var(--bg-card);
            border: 1px solid var(--border);
            border-radius: 12px;
            overflow: hidden;
        }
        .card-header {
            padding: 0.85rem 1.15rem;
            background: var(--bg-card-header);
            border-bottom: 1px solid var(--border);
            display: flex; align-items: center; justify-content: space-between;
        }
        .card-title { font-size: 0.8rem; font-weight: 800; text-transform: uppercase; letter-spacing: 0.05em; color: #e2e8f0; }
        .card-body { padding: 1.15rem; font-size: 0.8125rem; }
        .data-row {
            display: flex; justify-content: space-between; align-items: center;
            padding: 0.35rem 0; border-bottom: 1px solid rgba(35, 39, 48, 0.8);
        }
        .data-row:last-child { border-bottom: none; }
        .data-label { color: var(--text-secondary); font-size: 0.75rem; text-transform: uppercase; font-weight: 700; }
        .data-val { font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace; font-weight: 600; color: #cbd5e1; }
        .btn {
            background: var(--accent-steel); color: white; border: none;
            padding: 0.45rem 0.85rem; border-radius: 6px; font-size: 0.78rem; font-weight: 700;
            cursor: pointer; transition: all 0.15s; display: inline-flex; align-items: center; gap: 0.4rem;
        }
        .btn:hover { background: #374151; }
        .btn-outline {
            background: transparent; border: 1px solid var(--border); color: var(--text-primary);
        }
        .btn-outline:hover { background: rgba(35, 39, 48, 0.6); }
        .btn-sm { padding: 0.25rem 0.55rem; font-size: 0.72rem; }
        .tag-grid { display: grid; grid-template-columns: repeat(2, 1fr); gap: 0.5rem; margin-top: 0.75rem; }
        .tag-item {
            background: var(--code-bg); border: 1px solid var(--border);
            padding: 0.4rem 0.6rem; border-radius: 6px; font-family: monospace; font-size: 0.75rem;
        }
        .tag-item .k { color: var(--text-secondary); font-size: 0.65rem; text-transform: uppercase; }
        .tag-item .v { font-weight: 700; color: #93c5fd; }
        .input-group { margin-bottom: 0.85rem; }
        .input-group label { display: block; font-size: 0.72rem; font-weight: 700; text-transform: uppercase; color: var(--text-secondary); margin-bottom: 0.3rem; }
        .input-group input {
            width: 100%; padding: 0.5rem 0.7rem; background: #0c0e12;
            border: 1px solid var(--border); border-radius: 6px; color: white; font-size: 0.8125rem; font-family: monospace;
        }
        .alert-box {
            padding: 0.65rem 0.9rem; border-radius: 6px; background: rgba(73, 84, 100, 0.15);
            border: 1px solid rgba(73, 84, 100, 0.3); font-size: 0.75rem; color: #cbd5e1; margin-bottom: 1rem;
        }
    </style>
</head>
<body>
    <div class=""container"">
        <header>
            <div class=""brand"">
                <div class=""logo-box"">H</div>
                <div class=""title"">
                    <h1 id=""lblHostname"">Heimdall Edge Node</h1>
                    <p id=""lblSub"">Industrial Edge Daemon &bull; OT Simulator Suite</p>
                </div>
            </div>
            <div class=""header-actions"">
                <span class=""pill"" id=""badgeDaemon""><span class=""pill-dot""></span> <span id=""lblDaemonStatus"">Online</span></span>
                <span class=""pill pill-muted"" id=""badgeDevMode""><span class=""pill-dot""></span> <span id=""lblDevMode"">Production</span></span>
                <button class=""btn btn-sm btn-outline"" onclick=""triggerReport()"">&#9654; Dispatch Telemetry</button>
            </div>
        </header>

        <div class=""grid"">
            <!-- 1. Node Identity -->
            <div class=""card"">
                <div class=""card-header"">
                    <span class=""card-title"">Host Environment</span>
                </div>
                <div class=""card-body"">
                    <div class=""data-row""><span class=""data-label"">Hostname</span><span class=""data-val"" id=""valHost"">—</span></div>
                    <div class=""data-row""><span class=""data-label"">Machine UUID</span><span class=""data-val"" id=""valUuid"">—</span></div>
                    <div class=""data-row""><span class=""data-label"">MAC Address</span><span class=""data-val"" id=""valMac"">—</span></div>
                    <div class=""data-row""><span class=""data-label"">OS Runtime</span><span class=""data-val"" id=""valOs"">—</span></div>
                    <div class=""data-row""><span class=""data-label"">Cores / RAM</span><span class=""data-val"" id=""valHardware"">—</span></div>
                    <div class=""data-row""><span class=""data-label"">Disk Free / Total</span><span class=""data-val"" id=""valDisk"">—</span></div>
                </div>
            </div>

            <!-- 2. Beckhoff TwinCAT ADS Simulation -->
            <div class=""card"">
                <div class=""card-header"">
                    <span class=""card-title"">TwinCAT ADS Subsystem</span>
                    <button class=""btn btn-sm btn-outline"" id=""btnAdsToggle"" onclick=""toggleAdsState()"">Toggle State</button>
                </div>
                <div class=""card-body"">
                    <div class=""data-row""><span class=""data-label"">AMS Net ID</span><span class=""data-val"" id=""valNetId"">5.80.201.44.1.1:851</span></div>
                    <div class=""data-row""><span class=""data-label"">Runtime State</span><span class=""data-val"" id=""valAdsState"" style=""color: #86efac;"">RUN</span></div>
                    <div class=""data-row""><span class=""data-label"">Requests Handled</span><span class=""data-val"" id=""valAdsReq"">0</span></div>
                    <div class=""tag-grid"" id=""adsTags"">
                        <div class=""tag-item""><div class=""k"">MAIN.CycleCounter</div><div class=""v"" id=""tagCycle"">—</div></div>
                        <div class=""tag-item""><div class=""k"">MAIN.TemperatureDegC</div><div class=""v"" id=""tagTemp"">—</div></div>
                        <div class=""tag-item""><div class=""k"">MAIN.PressureBar</div><div class=""v"" id=""tagPress"">—</div></div>
                        <div class=""tag-item""><div class=""k"">MAIN.PartsProduced</div><div class=""v"" id=""tagParts"">—</div></div>
                    </div>
                </div>
            </div>

            <!-- 3. Minimal OPC UA Client & Server -->
            <div class=""card"">
                <div class=""card-header"">
                    <span class=""card-title"">Minimal OPC UA Subsystem</span>
                    <span class=""pill"" id=""pillOpc""><span class=""pill-dot""></span> Connected</span>
                </div>
                <div class=""card-body"">
                    <div class=""data-row""><span class=""data-label"">Endpoint URL</span><span class=""data-val"" id=""valOpcEndpoint"">opc.tcp://127.0.0.1:4840</span></div>
                    <div class=""data-row""><span class=""data-label"">Driver Mode</span><span class=""data-val"" id=""valOpcMode"">Virtual Simulator</span></div>
                    <div class=""tag-grid"" id=""opcNodes"">
                        <div class=""tag-item""><div class=""k"">Line01.DriveSpeed</div><div class=""v"" id=""nodeSpeed"">1480.0 RPM</div></div>
                        <div class=""tag-item""><div class=""k"">Line01.MotorCurrent</div><div class=""v"" id=""nodeCurrent"">12.4 A</div></div>
                        <div class=""tag-item""><div class=""k"">Line01.QualityOk</div><div class=""v"" id=""nodeQuality"">Yield OK</div></div>
                        <div class=""tag-item""><div class=""k"">Line01.PartCount</div><div class=""v"" id=""nodeCount"">2450</div></div>
                    </div>
                </div>
            </div>

            <!-- 4. MQTT Client & Offline Spooler -->
            <div class=""card"">
                <div class=""card-header"">
                    <span class=""card-title"">Edge Egress &amp; Spool Buffer</span>
                </div>
                <div class=""card-body"">
                    <div class=""data-row""><span class=""data-label"">MQTT Transport</span><span class=""data-val"" id=""valMqttStatus"">Active</span></div>
                    <div class=""data-row""><span class=""data-label"">Broker Address</span><span class=""data-val"" id=""valMqttBroker"">—</span></div>
                    <div class=""data-row""><span class=""data-label"">Spooled Telemetry</span><span class=""data-val"" id=""valSpoolPending"">0 queued</span></div>
                    <div class=""data-row""><span class=""data-label"">Extensions Active</span><span class=""data-val"" id=""valExtensions"">0</span></div>
                    <div class=""data-row""><span class=""data-label"">Installed Plugins</span><span class=""data-val"" id=""valPlugins"">0</span></div>
                </div>
            </div>

            <!-- 5. Reporting Trigger Engine -->
            <div class=""card"">
                <div class=""card-header"">
                    <span class=""card-title"">Reporting Trigger Engine</span>
                </div>
                <div class=""card-body"">
                    <div class=""data-row""><span class=""data-label"">Active Triggers</span><span class=""data-val"">Heartbeat, Threshold, StateChange</span></div>
                    <div class=""data-row""><span class=""data-label"">Total Evaluations</span><span class=""data-val"" id=""valTrigEvals"">0</span></div>
                    <div class=""data-row""><span class=""data-label"">Reports Dispatched</span><span class=""data-val"" id=""valTrigDispatches"">0</span></div>
                    <div class=""data-row""><span class=""data-label"">Last Trigger Reason</span><span class=""data-val"" id=""valTrigReason"" style=""color: #cbd5e1;"">Heartbeat interval</span></div>
                </div>
            </div>

            <!-- 6. Daemon Connection Settings -->
            <div class=""card"">
                <div class=""card-header"">
                    <span class=""card-title"">Connection Settings</span>
                </div>
                <div class=""card-body"">
                    <div class=""alert-box"" id=""statusAlert"">
                        Configuration changes are persisted locally to agent.json. Changes, report triggers and the
                        ADS toggle need the local API key (HEIMDALL_LOCAL_API_KEY, or local-api.key in the agent state
                        directory, readable by administrators only).
                    </div>
                    <div class=""input-group"">
                        <label>Local API Key</label>
                        <input id=""inputLocalKey"" type=""password"" autocomplete=""off"" onchange=""rememberLocalKey()"" />
                    </div>
                    <div class=""input-group"">
                        <label>Backend URL (MQTT / HTTP)</label>
                        <input id=""inputBackendUrl"" type=""text"" />
                    </div>
                    <div class=""input-group"">
                        <label>Auth Type</label>
                        <input id=""inputAuthType"" type=""text"" readonly style=""opacity: 0.6; cursor: not-allowed;"" />
                    </div>
                    <button class=""btn"" onclick=""saveConfig()"">Save Configuration</button>
                </div>
            </div>
        </div>
    </div>

    <script>
        async function fetchStatus() {
            try {
                const res = await fetch('/api/status');
                if (!res.ok) return;
                const d = await res.json();

                document.getElementById('lblHostname').innerText = d.hostname || 'Heimdall Edge Node';
                document.getElementById('valHost').innerText = d.hostname || '—';
                document.getElementById('valUuid').innerText = d.machineIdentifier || '—';
                document.getElementById('valMac').innerText = d.macAddress || '—';
                document.getElementById('valOs').innerText = d.osVersion || '—';
                document.getElementById('valHardware').innerText = d.hardware ? (d.hardware.cpu || '') + ' (' + (d.hardware.ram || '') + ')' : '—';
                if (d.disk) {
                    document.getElementById('valDisk').innerText = (d.disk.free || '—') + ' / ' + (d.disk.total || '—');
                }

                // Mode badges
                const devBadge = document.getElementById('badgeDevMode');
                const lblDev = document.getElementById('lblDevMode');
                if (d.devFeaturesEnabled) {
                    devBadge.className = 'pill pill-amber';
                    lblDev.innerText = 'Dev Mode Active';
                } else {
                    devBadge.className = 'pill pill-muted';
                    lblDev.innerText = 'Production Mode';
                }

                if (d.ads) {
                    document.getElementById('valNetId').innerText = (d.ads.amsNetId || '') + ':' + (d.ads.amsPort || 851);
                    document.getElementById('valAdsState').innerText = d.ads.state || 'RUN';
                    document.getElementById('valAdsState').style.color = d.ads.state === 'RUN' ? '#86efac' : '#f87171';
                    document.getElementById('valAdsReq').innerText = d.ads.requestsHandled || 0;
                    if (d.ads.symbols) {
                        document.getElementById('tagCycle').innerText = d.ads.symbols['MAIN.CycleCounter'] ?? '—';
                        document.getElementById('tagTemp').innerText = (d.ads.symbols['MAIN.TemperatureDegC'] ?? '—') + ' °C';
                        document.getElementById('tagPress').innerText = (d.ads.symbols['MAIN.PressureBar'] ?? '—') + ' bar';
                        document.getElementById('tagParts').innerText = d.ads.symbols['MAIN.PartsProduced'] ?? '—';
                    }
                }

                if (d.opc) {
                    document.getElementById('valOpcEndpoint').innerText = d.opc.endpointUrl || 'opc.tcp://127.0.0.1:4840';
                    document.getElementById('valOpcMode').innerText = d.opc.isSimulated ? 'Virtual Simulator' : 'Live Industrial Server';
                    if (d.opc.nodes) {
                        document.getElementById('nodeSpeed').innerText = (d.opc.nodes['ns=2;s=Line01.DriveSpeed'] ?? '—') + ' RPM';
                        document.getElementById('nodeCurrent').innerText = (d.opc.nodes['ns=2;s=Line01.MotorCurrent'] ?? '—') + ' A';
                        document.getElementById('nodeQuality').innerText = d.opc.nodes['ns=2;s=Line01.QualityOk'] ? 'Yield OK' : 'Reject Alert';
                        document.getElementById('nodeCount').innerText = d.opc.nodes['ns=2;s=Line01.PartCount'] ?? '—';
                    }
                }

                if (d.mqtt) {
                    document.getElementById('valMqttStatus').innerText = d.mqtt.isConnected ? 'Connected' : 'Disconnected';
                    document.getElementById('valMqttBroker').innerText = d.mqtt.brokerHost + ':' + d.mqtt.brokerPort;
                }

                if (d.spooler) {
                    document.getElementById('valSpoolPending').innerText = (d.spooler.pendingRecords || 0) + ' queued';
                }

                if (d.extensionsCount !== undefined) {
                    document.getElementById('valExtensions').innerText = d.extensionsCount + ' active';
                }
                if (d.pluginsCount !== undefined) {
                    document.getElementById('valPlugins').innerText = d.pluginsCount + ' installed';
                }

                if (d.triggers) {
                    document.getElementById('valTrigEvals').innerText = d.triggers.totalEvaluations || 0;
                    document.getElementById('valTrigDispatches').innerText = d.triggers.totalReports || 0;
                    document.getElementById('valTrigReason').innerText = d.triggers.lastReason || 'None';
                }
            } catch (e) { console.debug(e); }
        }

        const localKeyHeader = 'X-Heimdall-Local-Key';

        function readLocalKey() {
            try { return sessionStorage.getItem('heimdallLocalKey') || ''; } catch (e) { return ''; }
        }

        function rememberLocalKey() {
            const value = document.getElementById('inputLocalKey').value;
            try { sessionStorage.setItem('heimdallLocalKey', value); } catch (e) {}
        }

        function setNotice(text) {
            document.getElementById('statusAlert').innerText = text;
        }

        // Calls that change state carry the local API key; a 401 asks for it.
        async function authorizedPost(url, body) {
            const headers = {};
            headers[localKeyHeader] = document.getElementById('inputLocalKey').value || readLocalKey();
            if (body !== undefined) headers['Content-Type'] = 'application/json';
            const res = await fetch(url, { method: 'POST', headers, body: body === undefined ? undefined : JSON.stringify(body) });
            if (res.status === 401) setNotice('Local API key missing or wrong: enter it under Connection Settings.');
            return res;
        }

        async function triggerReport() {
            try {
                const res = await authorizedPost('/api/trigger-report');
                if (res.ok) {
                    fetchStatus();
                }
            } catch (e) { console.error('Error triggering telemetry:', e); }
        }

        async function toggleAdsState() {
            try {
                const res = await authorizedPost('/api/ads/toggle');
                if (res.ok) {
                    fetchStatus();
                }
            } catch (e) { console.error('Error toggling ADS state:', e); }
        }

        async function loadConfig() {
            try {
                document.getElementById('inputLocalKey').value = readLocalKey();
                const res = await fetch('/api/config');
                const config = await res.json();
                document.getElementById('inputBackendUrl').value = config.backendUrl || '';
                document.getElementById('inputAuthType').value = config.authType || 'NoAuth';
            } catch (e) {}
        }

        async function saveConfig() {
            const backendUrl = document.getElementById('inputBackendUrl').value;
            try {
                const res = await authorizedPost('/api/config', { backendUrl });
                if (res.ok) {
                    setNotice('Configuration saved.');
                } else if (res.status !== 401) {
                    const problem = await res.json().catch(() => ({}));
                    setNotice('Configuration rejected: ' + ((problem.problems || []).join('; ') || res.status));
                }
            } catch (e) { setNotice('Error saving: ' + e); }
        }

        loadConfig();
        fetchStatus();
        setInterval(fetchStatus, 2500);
    </script>
</body>
</html>";
}
