namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Security;
using Heimdall.Contracts.Plugins;

/// <summary>
/// Runtime of an installed (bundle) service plugin: stages the signed files into the sandbox, starts the
/// entrypoint as a child process with the scrubbed environment plus its plugin variables, and waits for
/// it. Stopping kills the process tree. The plugin receives:
/// <list type="bullet">
/// <item><c>HEIMDALL_PLUGIN_ID</c>, <c>HEIMDALL_SANDBOXED</c>, <c>HEIMDALL_PLUGIN_CAPABILITIES</c> (comma-separated),</item>
/// <item><c>HEIMDALL_PLUGIN_DATA_DIR</c> (its writable directory) and <c>HEIMDALL_PLUGIN_CONFIG_FILE</c> (effective configuration, JSON, owner-only),</item>
/// <item>with <c>localapi</c> only: <c>HEIMDALL_AGENT_URL</c> and <c>HEIMDALL_EXTENSION_KEY</c>,</item>
/// <item>for each granted <c>secret:&lt;name&gt;</c>: <c>HEIMDALL_PLUGIN_SECRET_&lt;NAME&gt;</c> when the agent has it; no other plugin secret.</item>
/// </list>
/// </summary>
public sealed class ProcessPluginRuntime : IPluginRuntime
{
    private readonly PluginPackageBundle _bundle;
    private readonly IPluginSandboxService _sandbox;
    private readonly PluginContext _context;
    private readonly IPluginProcessLauncher _launcher;
    private readonly string? _agentUrl;
    private readonly string? _extensionKey;
    private IPluginProcess? _process;
    private PluginConfinementPlan? _confinement;
    private PluginConfinement? _running;

    public ProcessPluginRuntime(PluginPackageBundle bundle, IPluginSandboxService sandbox, PluginContext context,
        IPluginProcessLauncher launcher, string? agentUrl = null, string? extensionKey = null)
    {
        _bundle = bundle;
        _sandbox = sandbox;
        _context = context;
        _launcher = launcher;
        _agentUrl = agentUrl;
        _extensionKey = extensionKey;
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var staged = await _sandbox.StageAsync(_bundle).ConfigureAwait(false);
        if (staged.Error != null) throw new InvalidOperationException(staged.Error.StandardError);

        var startInfo = _sandbox.CreateStartInfo(_bundle.Manifest, staged.SandboxDirectory, staged.EntrypointPath, null);
        Directory.CreateDirectory(_context.DataDirectory);
        string configFile = Path.Combine(_context.DataDirectory, "config.json");
        // The plugin's secret values are in it: readable by the service account only, on Windows too (review docs-08:
        // AtomicFile's owner-only mode is ignored there, so the file inherited %ProgramData%'s "Users: read").
        RestrictedFile.Write(configFile, Encoding.UTF8.GetBytes(_context.Configuration.ToJsonString()));

        startInfo.Environment["HEIMDALL_PLUGIN_CAPABILITIES"] = string.Join(",", _context.GrantedCapabilities);
        startInfo.Environment["HEIMDALL_PLUGIN_DATA_DIR"] = _context.DataDirectory;
        startInfo.Environment["HEIMDALL_PLUGIN_CONFIG_FILE"] = configFile;
        // Only the plugin secrets its granted secret:<name> capabilities name (security review r9 N2).
        PluginSandboxService.GrantSecrets(startInfo.Environment, _context.GrantedCapabilities);
        if (_context.Has(PluginCapabilityNames.LocalApi))
        {
            if (_agentUrl != null) startInfo.Environment["HEIMDALL_AGENT_URL"] = _agentUrl;
            if (!string.IsNullOrEmpty(_extensionKey)) startInfo.Environment["HEIMDALL_EXTENSION_KEY"] = _extensionKey;
        }

        // The OS confinement the signed manifest declares; a plugin this host cannot confine is not started.
        var confinement = _sandbox.Confine(_bundle.Manifest, startInfo, staged.SandboxDirectory, _context.DataDirectory);
        _confinement = confinement.Plan;
        if (confinement.Plan.Refusal is { } refusal) throw new InvalidOperationException("Confinement: " + refusal);
        // Linux: the plugin runs as its unprivileged account, which has to read its configuration and write its data.
        confinement.HandOverDataDirectory(_context.DataDirectory, configFile);

        confinement.StopLeftoverUnit();
        using var process = _launcher.Start(confinement.StartInfo, _context.Logger);
        IDisposable confinedHandle;
        try
        {
            confinedHandle = confinement.Attach(process.Id);
        }
        catch
        {
            // Review plugins-08: a process the agent could not place in its Job object must not run on outside it while
            // the supervisor starts another one.
            process.Kill();
            throw;
        }
        using var confined = confinedHandle;
        _process = process;
        _running = confinement;
        try
        {
            await process.WaitForExitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        finally
        {
            _process = null;
            _running = null;
        }

        int exitCode = process.ExitCode ?? -1;
        if (exitCode != 0) throw new PluginExitedException(exitCode);
    }

    /// <summary>Kills the process tree and, when confined, the plugin's transient unit (whose processes are not children of the agent).</summary>
    public void Kill()
    {
        _process?.Kill();
        _running?.StopUnitNow();
    }

    public Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        var process = _process;
        return Task.FromResult(process == null || process.HasExited
            ? PluginHealth.Unhealthy("The plugin process is not running.")
            : PluginHealth.Healthy);
    }

    /// <summary>The process id while running and the confinement applied to (or refused for) the last start.</summary>
    public System.Text.Json.Nodes.JsonObject? DescribeStatus()
    {
        var plan = _confinement ?? _sandbox.PlanConfinement(_bundle.Manifest, _context.DataDirectory);
        var status = new System.Text.Json.Nodes.JsonObject { ["confinement"] = plan.ToJson() };
        if (_process is { } p) status["processId"] = SafeId(p);
        return status;
    }

    private static int? SafeId(IPluginProcess process)
    {
        try { return process.Id; }
        catch (InvalidOperationException) { return null; }
    }
}
