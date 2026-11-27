using Heimdall.Agent.Daemon;
#if HEIMDALL_DEV
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
using Heimdall.Agent.Daemon.Infrastructure.Opc;
#endif
using Heimdall.Agent.Daemon.Reporting;
using Heimdall.Agent.Daemon.Reporting.Triggers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Heimdall.Contracts.Configuration;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.LocalApi;
using Microsoft.Extensions.Logging;

#if HEIMDALL_DEV
// Development only: a .env file in the working directory. Release builds take their environment from the
// service manager (systemd EnvironmentFile=/etc/heimdall/agent.env, the Windows service environment), never
// from a file anything with write access to the working directory could drop.
DotNetEnv.Env.Load();
#endif

// Resilience bootstrap, before anything else can fail: file layout, process identity, the crash
// recorder (so an unhandled exception during start-up is still recorded durably) and the recorder of
// stop signals (registered before the host's own handlers, so the reason is known when it stops).
var agentPaths = Heimdall.Agent.Daemon.Infrastructure.Persistence.AgentPaths.Resolve();
var agentSession = new Heimdall.Agent.Daemon.Lifecycle.AgentSession();
var crashRecorder = Heimdall.Agent.Daemon.Lifecycle.CrashRecorder.Install(agentPaths.CrashRecordFile, agentSession);
// Disposed when Main returns (the container does not dispose an instance it was handed).
using var shutdownSignals = new Heimdall.Agent.Daemon.Lifecycle.ShutdownSignalMonitor();

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables();

var featureFlags = builder.Configuration.ToAgentFeatureFlags(builder.Environment.EnvironmentName);
builder.Services.AddSingleton(featureFlags);

// Enable OS native service lifecycle management (Windows Services & Linux systemd)
if (OperatingSystem.IsWindows())
{
    builder.Host.UseWindowsService();
    if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
    {
        // Same lifetime, but it records SERVICE_CONTROL_STOP vs SERVICE_CONTROL_SHUTDOWN for the stop report.
        builder.Services.AddSingleton<IHostLifetime, Heimdall.Agent.Daemon.Lifecycle.AgentWindowsServiceLifetime>();
    }
}
else if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux))
{
    builder.Host.UseSystemd();
}
// Logs to the OS log next to the console: the Application event log as a Windows service (source "Heimdall Agent",
// Warning and above, Logging:EventLog:LogLevel), journal priorities under systemd (journalctl -p warning).
Heimdall.Agent.Daemon.Infrastructure.Logging.AgentOsLogging.Configure(
    builder.Logging, Heimdall.Agent.Daemon.Infrastructure.Logging.AgentLogHost.Detect());

// Local HTTP API: loopback only unless AGENT_URLS says otherwise (containers and test VMs that
// publish the port set it explicitly). Writes require the local API key in any case.
var agentUrls = LocalApiBinding.ResolveUrls(Environment.GetEnvironmentVariable);
builder.WebHost.UseUrls(agentUrls);
builder.Services.AddSingleton<ILocalApiKey>(sp => LocalApiKey.Resolve(
    agentPaths, sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("LocalApi")));

// Recovery journal and persisted machine identity (created first: everything that persists state
// reports damaged files through the journal).
var recoveryJournal = new Heimdall.Agent.Daemon.Infrastructure.Persistence.RecoveryJournal(agentPaths.RecoveryNoticesFile);
builder.Services.AddSingleton(agentPaths);
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Persistence.IRecoveryJournal>(recoveryJournal);
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>(sp =>
    Heimdall.Agent.Daemon.Infrastructure.Identity.MachineIdentityResolver.CreateDefault(
        agentPaths, recoveryJournal,
        sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("MachineIdentity")));

builder.Services.AddSingleton(agentSession);
builder.Services.AddSingleton(crashRecorder);
builder.Services.AddSingleton(shutdownSignals);
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Lifecycle.IOsShutdownEvidenceProvider, Heimdall.Agent.Daemon.Lifecycle.OsShutdownEvidenceProvider>();

// Lifecycle / power report. Registered as the FIRST hosted service: it starts first (session marker,
// last will) and stops last (its goodbye is the agent's final action).
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Lifecycle.AgentLifecycleService>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Lifecycle.IAgentLifecycle>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Lifecycle.AgentLifecycleService>());
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Lifecycle.IAgentAuditOutbox>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Lifecycle.AgentLifecycleService>());
// Every attempted PLC write of a Lua plugin: agent log + durable audit outbox -> MQTT events -> backend agent_events.
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcWriteAudit>(sp => new Heimdall.Agent.Daemon.Infrastructure.Plc.PlcWriteAuditor(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Lifecycle.IAgentAuditOutbox>(),
    () => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>().MachineIdentifier,
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("PlcWriteAudit")));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Lifecycle.AgentLifecycleService>());

builder.Services.AddSingleton<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>(sp => new ConfigurationService(
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ConfigurationService>>(),
    initialConfig: null,
    paths: agentPaths,
    recoveryJournal: recoveryJournal));
builder.Services.AddSingleton<ConfigurationService>(sp => (ConfigurationService)sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>());

// One protector (one data key in <state>/spool.key) for the telemetry spool and the recipe event outbox: two
// instances could each create a key on the first start.
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Spooling.ISpoolPayloadProtector>(sp => new Heimdall.Agent.Daemon.Infrastructure.Spooling.SpoolPayloadProtector(
    agentPaths.SpoolKeyFile,
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("SpoolEncryption")));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Interfaces.ITelemetrySpooler>(sp => new Heimdall.Agent.Daemon.Infrastructure.Spooling.LocalTelemetrySpooler(
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.Infrastructure.Spooling.LocalTelemetrySpooler>>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>(),
    agentPaths.SpoolDirectory,
    recoveryJournal,
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Spooling.ISpoolPayloadProtector>()));

builder.Services.AddSingleton<Heimdall.Agent.Daemon.Extensions.IExtensionRegistry, Heimdall.Agent.Daemon.Extensions.ExtensionRegistry>();
// Extension API: every caller presents the key (agent.json, HEIMDALL_EXTENSION_KEY, or <state>/extension-api.key generated
// on the first start), and what plugins post as telemetry and events is forwarded on the device's MQTT topics.
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Extensions.IExtensionApiKey>(sp => Heimdall.Agent.Daemon.Extensions.ExtensionApiKey.Resolve(
    Environment.GetEnvironmentVariable, agentPaths.ExtensionApiKeyFile,
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("ExtensionApi")));
builder.Services.AddHostedService(sp => new Heimdall.Agent.Daemon.Extensions.ExtensionForwarder(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Extensions.IExtensionRegistry>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IMqttAgentClient>(),
    () => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>().MachineIdentifier,
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.Extensions.ExtensionForwarder>>()));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginSandboxService, Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginSandboxService>();
// Plugins: installed bundles persist under <state>/plugins (re-verified at start); built-in plugins are
// first-party features with a manifest (kiosk browser). PluginHost runs and supervises service plugins.
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginProcessLauncher, Heimdall.Agent.Daemon.Infrastructure.Plugins.SystemPluginProcessLauncher>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginSecretProvider>(_ => new Heimdall.Agent.Daemon.Infrastructure.Plugins.EnvironmentPluginSecretProvider());
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginStore>(sp => new Heimdall.Agent.Daemon.Infrastructure.Plugins.FilePluginStore(
    agentPaths.PluginsDirectory, sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("PluginStore")));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser.IBrowserLocator, Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser.BrowserLocator>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser.IInteractiveSessionProbe, Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser.InteractiveSessionProbe>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser.KioskBrowserPlugin>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IBuiltInPlugin>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser.KioskBrowserPlugin>());
// Lua plugins (RuntimeType "Lua"): run in-process in the shared MoonSharp sandbox with the native API of
// docs/api/LUA_AGENT_API.md, gated by each plugin's granted capabilities. The agent's own directories stay closed to fs.*.
builder.Services.AddSingleton(sp => new Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.LuaPluginServices(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>())
{
    Plc = sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost>(),
    Extensions = sp.GetRequiredService<Heimdall.Agent.Daemon.Extensions.IExtensionRegistry>(),
    PlcWriteAudit = sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcWriteAudit>(),
    MachineIdentifier = () => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>().MachineIdentifier,
    ProtectedDirectories = new[] { agentPaths.ConfigDirectory, agentPaths.StateDirectory, agentPaths.SpoolDirectory, AppContext.BaseDirectory }
});
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.ILuaPluginEngine>(sp => new Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.LuaPluginEngine(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.LuaPluginServices>(),
    agentPaths.PluginsDirectory,
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginSecretProvider>()));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginManager>(sp => new Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginManager(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginSandboxService>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Extensions.IExtensionRegistry>(),
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginManager>>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginStore>(),
    sp.GetServices<Heimdall.Agent.Daemon.Infrastructure.Plugins.IBuiltInPlugin>(),
    luaEngine: sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.ILuaPluginEngine>()));
builder.Services.AddSingleton(sp => new Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginHost(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginManager>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginSandboxService>(),
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginHost>>(),
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginProcessLauncher>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginSecretProvider>(),
    dataRoot: agentPaths.PluginsDirectory,
    extensionKey: sp.GetRequiredService<Heimdall.Agent.Daemon.Extensions.IExtensionApiKey>(),
    luaEngine: sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.ILuaPluginEngine>()));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginHost>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginHost>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginHost>());

builder.Services.AddSingleton<Heimdall.Contracts.Drivers.IDriverDiscoveryService, Heimdall.Agent.Daemon.Infrastructure.Drivers.DriverDiscoveryService>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.CommandHandling.ICommandReplayGuard>(sp =>
    new Heimdall.Agent.Daemon.CommandHandling.CommandReplayGuard(agentPaths.CommandNonceFile,
        sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("CommandReplayGuard")));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.CommandHandling.ICommandAuthenticator>(sp =>
    new Heimdall.Agent.Daemon.CommandHandling.CommandAuthenticator(
        sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.IConfigurationService>(),
        sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>(),
        sp.GetRequiredService<Heimdall.Agent.Daemon.CommandHandling.ICommandReplayGuard>(),
        logger: sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.CommandHandling.CommandAuthenticator>>()));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Interfaces.ICommandHandler, Heimdall.Agent.Daemon.CommandHandling.CommandHandler>();

builder.Services.AddSingleton<IComponentContributor, HardwareComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, SoftwareComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, PhysicalDrivesComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, DriversComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, EventsComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, ExtensionComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, PluginStatusComponentContributor>();
builder.Services.AddSingleton<IComponentContributor, IndustrialOtComponentContributor>();

builder.Services.AddSingleton<Heimdall.Agent.Daemon.Interfaces.ISystemInfoService, SystemInfoService>();
builder.Services.AddSingleton<SystemInfoService>(sp => (SystemInfoService)sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.ISystemInfoService>());

// The MQTT device certificate: key generated in <state>/mqtt, certificate pushed by the backend (security review r10 C-1).
builder.Services.AddSingleton(sp => new Heimdall.Agent.Daemon.Infrastructure.MqttDeviceCertificateStore(
    agentPaths.StateDirectory,
    () => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>().MachineIdentifier,
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("MqttDeviceCertificate")));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Interfaces.IMqttAgentClient, Heimdall.Agent.Daemon.Infrastructure.MqttAgentClient>();
// HTTP calls to the backend are signed with the device key once the agent has its certificate (shared key before).
builder.Services.AddSingleton(sp => new Heimdall.Agent.Daemon.Infrastructure.AgentRequestCredentials(
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.MqttDeviceCertificateStore>(),
    sp.GetRequiredService<ConfigurationService>()));

builder.Services.AddSingleton<TelemetrySanityFilter>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Interfaces.ISystemInfoReporter, SystemInfoReporter>();
builder.Services.AddSingleton<SystemInfoReporter>(sp => (SystemInfoReporter)sp.GetRequiredService<Heimdall.Agent.Daemon.Interfaces.ISystemInfoReporter>());

#if HEIMDALL_DEV
// Dev-only industrial OT simulation (TwinCAT ADS server, minimal OPC UA server, simulated PLC memory);
// started by the Worker only when HEIMDALL_ENABLE_DEV / Development allows it. Not in release builds.
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Beckhoff.IAdsMemoryReporter, Heimdall.Agent.Daemon.Infrastructure.Beckhoff.AdsMemoryReporter>();
builder.Services.AddSingleton<IAdsSimulationServer, AdsSimulationServer>();
builder.Services.AddSingleton<AdsSimulationServer>(sp => (AdsSimulationServer)sp.GetRequiredService<IAdsSimulationServer>());
builder.Services.AddSingleton<IMinimalOpcServer, MinimalOpcServer>();
builder.Services.AddSingleton<MinimalOpcServer>(sp => (MinimalOpcServer)sp.GetRequiredService<IMinimalOpcServer>());
#endif

// Industrial OT Subsystems
builder.Services.AddSingleton<ITelemetryTriggerEngine, TelemetryTriggerEngine>();
builder.Services.AddSingleton<TelemetryTriggerEngine>(sp => (TelemetryTriggerEngine)sp.GetRequiredService<ITelemetryTriggerEngine>());

// Supervisor Watchdog & Recipe Change Watcher
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Supervisor.IDaemonSupervisor>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService>());

// Recipe change events: queued on disk (<state>/recipe-outbox) and sent in order, retried while the backend is unreachable.
builder.Services.AddSingleton(sp => new Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox(
    agentPaths.RecipeOutboxDirectory,
    sp.GetRequiredService<ConfigurationService>(),
    sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Spooling.ISpoolPayloadProtector>(),
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox>>(),
    recoveryJournal,
    identity: sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity>(),
    credentials: sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.AgentRequestCredentials>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox>());
builder.Services.AddSingleton(sp => new Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeWatcherService(
    sp.GetRequiredService<ConfigurationService>(),
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeWatcherService>>(),
    sp.GetService<Heimdall.Agent.Daemon.Interfaces.ISystemInfoService>(),
    outbox: sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox>()));
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.FileSystem.IRecipeWatcherService>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeWatcherService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeWatcherService>());

// Real PLC drivers (OPC UA, Modbus TCP, ADS) from AgentConfig.PlcDrivers, publishing on plc_memory.
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Beckhoff.AdsRouterService>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Beckhoff.IAdsConnectionFactory, Heimdall.Agent.Daemon.Infrastructure.Beckhoff.BeckhoffAdsConnectionFactory>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverFactory, Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverFactory>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverHost>();
builder.Services.AddSingleton<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost>(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverHost>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverHost>());

// Hosted Worker Service
builder.Services.AddSingleton<Worker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Worker>());

var app = builder.Build();

LogSecurityPosture(app, agentUrls);

// DNS rebinding: a web page that points its own domain at 127.0.0.1 reaches the API same-origin, but
// carries its domain as Host. Only IP addresses, localhost, this machine's name, the listen URLs' host
// names and AGENT_ALLOWED_HOSTS are answered; everything else gets 400 before any route runs.
app.UseLocalApiHostFilter(
    LocalApiBinding.AllowedHostNames(agentUrls, Environment.GetEnvironmentVariable, Environment.MachineName),
    app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("LocalApi"));

// Local HTTP API: dashboard, status, diagnostics, configuration (writes need the local API key).
app.MapLocalApi();

Heimdall.Agent.Daemon.Extensions.ExtensionApiEndpoints.MapExtensionApi(app);

// Resolved before Run: Run disposes the host and its service provider when it returns.
var supervisor = app.Services.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService>();

app.Run();

// A supervised restart (persistent memory overrun) exits non-zero so the service manager starts the agent
// again (systemd Restart=always). As a Windows service the SCM takes the service exit code instead, which
// AgentWindowsServiceLifetime sets before it reports SERVICE_STOPPED.
if (supervisor.RestartRequested)
{
    Environment.ExitCode = Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService.SupervisedRestartExitCode;
}

// Resolves the local API key eagerly (so a generated key exists before the first call) and states
// where the API listens, where its key comes from and whether dev or debug features were refused.
static void LogSecurityPosture(WebApplication app, string urls)
{
    var logger = app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("LocalApi");
    var key = app.Services.GetRequiredService<ILocalApiKey>();
    var agentFlags = app.Services.GetRequiredService<AgentFeatureFlags>();
    if (agentFlags.DevFeaturesNotInBuild)
    {
        logger.LogWarning("Dev features (ADS / OPC UA simulation, ADS toggle) were requested but this is a release build without them (build with -p:HeimdallDevFeatures=true for a dev-feature build).");
    }
    if (agentFlags.DebugFeaturesNotInBuild)
    {
        logger.LogWarning("Debug features (diagnostic dump, live OPC UA node values in /api/status) were requested ({Variable}) but this is a release build without them (build with -p:HeimdallDevFeatures=true for a dev-feature build).", AgentFeatureFlags.EnableDebugEnvVar);
    }
    if (agentFlags.DevFeaturesRefusedInProduction)
    {
        logger.LogWarning("Dev features (ADS / OPC UA simulation, ADS toggle) were requested but stay off in the Production environment.");
    }
    var exposed = LocalApiBinding.NonLoopbackUrls(urls);
    if (exposed.Count > 0)
    {
        logger.LogWarning("Local API listens on non-loopback address(es) {Urls} ({Variable}); state-changing routes still require {Header}.",
            string.Join(", ", exposed), LocalApiBinding.UrlsEnvironmentVariable, LocalApiKey.HeaderName);
    }
    logger.LogInformation("Local API key source: {Source} ({Path}).", key.Source,
        key.Source == LocalApiKeySource.Environment ? LocalApiKey.EnvironmentVariable : key.KeyFilePath);
}

namespace Heimdall.Agent.Daemon
{
    public partial class Program { }
}
