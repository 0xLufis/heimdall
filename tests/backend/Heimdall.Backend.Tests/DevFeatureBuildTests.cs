using System.Reflection;
using Heimdall.Contracts.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Dev and debug features are compiled in only with <c>HEIMDALL_DEV</c> (<c>HeimdallDevFeatures</c> in
/// Directory.Build.props: Debug yes, Release no). Reflects over the built backend and agent assemblies: a build without
/// the flag must not contain the dev endpoints, the anonymous dev administrator, the agent's simulation servers or the
/// debug dumps / exports, and a dev build must contain them (so the lists below cannot go stale). Runs in both configurations
/// (<c>dotnet test</c> and <c>dotnet test -c Release</c>).
/// </summary>
public class DevFeatureBuildTests
{
    private static readonly bool ExpectDevFeatures =
#if HEIMDALL_DEV
        true;
#else
        false;
#endif

    private static readonly Assembly Backend = typeof(Heimdall.Backend.Api.Program).Assembly;
    private static readonly Assembly Agent = typeof(Heimdall.Agent.Daemon.Worker).Assembly;
    private static readonly Assembly Contracts = typeof(HeimdallBuild).Assembly;

    /// <summary>Dev-only types, by assembly and full name (nested types with '+').</summary>
    public static TheoryData<string, string> DevTypes => new()
    {
        { "backend", "Heimdall.Backend.Api.Security.DevAdministratorFallback" },
        { "backend", "Heimdall.Backend.Api.Dtos.DevLoginRequest" },
        { "backend", "Heimdall.Backend.Api.Dtos.DevOverrideSettingDto" },
        { "backend", "Heimdall.Backend.Api.Controllers.V1.PluginController+RegisterPluginDto" },
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Beckhoff.AdsSimulationServer" },
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Beckhoff.IAdsSimulationServer" },
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Beckhoff.AdsMemoryReporter" },
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Beckhoff.IAdsMemoryReporter" },
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Opc.MinimalOpcServer" },
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Opc.IMinimalOpcServer" },
        { "agent", "Heimdall.Agent.Daemon.LocalApi.DevSimulationApi" },
        // Debug features (same build flag): GET /api/diagnostics/dump and the live OPC UA node values.
        { "agent", "Heimdall.Agent.Daemon.LocalApi.DebugDiagnosticsApi" },
        // AllowUnsignedCommands: accepting unsigned commands without a ServerPublicKey.
        { "agent", "Heimdall.Agent.Daemon.CommandHandling.UnsignedCommandsDevBypass" },
        // Plugin dev mode: installing, loading and running plugins without the double signature.
        { "agent", "Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginDevMode" },
    };

    /// <summary>Dev-only controller actions (Controller.Action).</summary>
    public static TheoryData<string> DevActions => new()
    {
        "AuthController.DevLogin",
        "AuthController.DevImpersonate",
        "SystemSettingsController.DevOverrideSetting",
        "SystemSettingsController.DevResetDefaults",
        "DiagnosticSnapshotController.DevSeedSnapshot",
        "ActiveDirectoryController.GetOrganizationalUnits",
        "ActiveDirectoryController.TestConnection",
        "ActiveDirectoryController.PreviewImport",
        "PluginController.RegisterPlugin",
        // Debug features (same build flag).
        "DiagnosticSnapshotController.GetRawDump",
        "ClientPcController.DownloadDiagnosticSnapshot",
        "ClientPcController.GetRawTelemetryDump",
    };

    [Fact]
    public void EveryAssembly_WasBuiltWithTheSameDevFeatureSetting()
    {
        // HeimdallBuild is compiled into Heimdall.Contracts; a mismatch means the test and the product were built differently.
        Assert.Equal(ExpectDevFeatures, HeimdallBuild.DevFeatures);
        Assert.Equal(ExpectDevFeatures ? "dev" : "release", HeimdallBuild.Flavor);
        Assert.Equal(ExpectDevFeatures, Contracts.GetType("Heimdall.Contracts.Configuration.HeimdallBuild") != null && HeimdallBuild.DevFeatures);
    }

    [Theory]
    [MemberData(nameof(DevTypes))]
    public void DevType_IsPresentOnlyInDevBuilds(string assembly, string typeName)
    {
        var type = (assembly == "agent" ? Agent : Backend).GetType(typeName, throwOnError: false);
        Assert.Equal(ExpectDevFeatures, type != null);
    }

    [Theory]
    [MemberData(nameof(DevActions))]
    public void DevAction_IsPresentOnlyInDevBuilds(string action)
    {
        var parts = action.Split('.');
        var controller = Backend.GetType($"Heimdall.Backend.Api.Controllers.V1.{parts[0]}", throwOnError: true)!;
        var method = controller.GetMethod(parts[1], BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(ExpectDevFeatures, method != null);
    }

    [Fact]
    public void NoControllerRouteNamesADevEndpoint_InABuildWithoutDevFeatures()
    {
        // Catches a dev route added outside the list above: any action template "dev-..." or ".../dev/...".
        var devRoutes = Backend.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                    .Select(a => (Action: $"{t.Name}.{m.Name}", Template: a.Template ?? string.Empty))))
            .Where(r => r.Template.StartsWith("dev-", StringComparison.OrdinalIgnoreCase)
                        || r.Template.Contains("/dev-", StringComparison.OrdinalIgnoreCase)
                        || r.Template.StartsWith("dev/", StringComparison.OrdinalIgnoreCase)
                        || r.Template.Contains("/dev/", StringComparison.OrdinalIgnoreCase))
            .Select(r => $"{r.Action} ({r.Template})")
            .ToList();

        if (ExpectDevFeatures)
            Assert.NotEmpty(devRoutes);
        else
            Assert.True(devRoutes.Count == 0, "Dev routes in a release build: " + string.Join(", ", devRoutes));
    }

    [Fact]
    public void NoControllerRouteNamesADebugDump_InABuildWithoutDevFeatures()
    {
        // Catches a debug export added outside the list above: any action template "...dump..." or ".../download"
        // of a diagnostic snapshot.
        var debugRoutes = Backend.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                    .Select(a => (Action: $"{t.Name}.{m.Name}", Template: a.Template ?? string.Empty))))
            .Where(r => r.Template.Contains("dump", StringComparison.OrdinalIgnoreCase)
                        || (r.Template.Contains("snapshots/", StringComparison.OrdinalIgnoreCase)
                            && r.Template.EndsWith("/download", StringComparison.OrdinalIgnoreCase)))
            .Select(r => $"{r.Action} ({r.Template})")
            .ToList();

        if (ExpectDevFeatures)
            Assert.Equal(3, debugRoutes.Count);
        else
            Assert.True(debugRoutes.Count == 0, "Debug routes in a release build: " + string.Join(", ", debugRoutes));
    }

    [Fact]
    public void Agent_LoadsADotEnvFile_OnlyInDevBuilds()
    {
        // Env.Load() was the agent's only use of DotNetEnv: a release build no longer references it, so it cannot
        // read a .env from its working directory (/var/lib/heimdall-agent under systemd).
        bool referencesDotNetEnv = Agent.GetReferencedAssemblies().Any(a => a.Name == "DotNetEnv");
        Assert.Equal(ExpectDevFeatures, referencesDotNetEnv);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void UnsignedCommands_AreAcceptedOnlyByDevBuilds_OutsideProduction(string environment)
    {
        var config = new Heimdall.Agent.Daemon.AgentConfig { AllowUnsignedCommands = true, ServerPublicKey = null, Environment = environment };
        var authenticator = new Heimdall.Agent.Daemon.CommandHandling.CommandAuthenticator(
            new Heimdall.Agent.Daemon.ConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Heimdall.Agent.Daemon.ConfigurationService>.Instance, config));

        var unsigned = new Heimdall.Shared.Protos.ServerCommand { Type = "UPDATE_CONFIG", Payload = "{\"ServerPublicKey\":\"attacker\"}" };
        Assert.Equal(ExpectDevFeatures && environment != "Production", authenticator.Authenticate(unsigned).Accepted);
    }

    [Theory]
    [InlineData("Development", false, true)]
    [InlineData("Test", false, true)]
    [InlineData("Staging", false, false)]
    [InlineData("Staging", true, true)]
    [InlineData("Production", false, false)]
    [InlineData("Production", true, false)]
    public async Task UnsignedPlugins_AreInstalledOnlyByDevBuilds_InDevelopmentTestOrWithTheLocalSwitch(string environment, bool allowUnsigned, bool devBuildInstalls)
    {
        // Review plugins-02: every environment but Production was plugin dev mode (Staging included), in every build.
        var config = new Heimdall.Agent.Daemon.AgentConfig
        {
            Environment = environment,
            AllowUnsignedPlugins = allowUnsigned,
            AllowUnconfinedPlugins = true,
            SandboxesDirectory = Path.Combine(Path.GetTempPath(), "heimdall_devmode_" + Guid.NewGuid().ToString("N"))
        };
        var configService = new Heimdall.Agent.Daemon.ConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Heimdall.Agent.Daemon.ConfigurationService>.Instance, config);
        var sandbox = new Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginSandboxService(configService, Microsoft.Extensions.Logging.Abstractions.NullLogger<Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginSandboxService>.Instance);
        var manager = new Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginManager(configService, sandbox,
            new Heimdall.Agent.Daemon.Extensions.ExtensionRegistry(configService, Microsoft.Extensions.Logging.Abstractions.NullLogger<Heimdall.Agent.Daemon.Extensions.ExtensionRegistry>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginManager>.Instance);
        var unsigned = new Heimdall.Contracts.Plugins.PluginPackageBundle
        {
            Manifest = new Heimdall.Contracts.Plugins.PluginManifest { PluginId = "unsigned", Name = "Unsigned", Version = "1.0.0", Entrypoint = "main.py" },
            Files = new Dictionary<string, string> { ["main.py"] = "print('x')" }
        };

        var result = await manager.InstallPluginAsync(unsigned);
        var executed = await sandbox.ExecuteSandboxedAsync(unsigned);

        bool expected = ExpectDevFeatures && devBuildInstalls;
        Assert.Equal(expected, result.Success);
        if (!expected) Assert.Equal(Heimdall.Contracts.Errors.ErrorCode.PluginSignatureInvalid, result.ErrorCode);
        // The sandbox refuses an unsigned plugin outside dev mode on its own as well.
        if (!expected) Assert.Equal(Heimdall.Contracts.Errors.ErrorCode.PluginSignatureInvalid, executed.ErrorCode);
        Assert.Equal(allowUnsigned && !(ExpectDevFeatures && environment != "Production"),
            Heimdall.Agent.Daemon.Infrastructure.Plugins.PluginManager.UnsignedPluginsIgnoredBecause(config) != null);
        TestDirectory.TryDelete(config.SandboxesDirectory);
    }

    [Fact]
    public void FeatureFlags_RequestedDebugFeatures_AreOffInABuildWithoutThem()
    {
        var backend = new BackendFeatureFlags { EnableDebugFeatures = true }.EnforceProductionPolicy("Staging");
        var agent = new AgentFeatureFlags { EnableDebugFeatures = true }.EnforceProductionPolicy("Staging");

        Assert.Equal(ExpectDevFeatures, backend.EnableDebugFeatures);
        Assert.Equal(!ExpectDevFeatures, backend.DebugFeaturesNotInBuild);
        Assert.Equal(ExpectDevFeatures, agent.EnableDebugFeatures);
        Assert.Equal(!ExpectDevFeatures, agent.DebugFeaturesNotInBuild);

        // Not requested: nothing to report.
        Assert.False(new BackendFeatureFlags().EnforceProductionPolicy("Staging").DebugFeaturesNotInBuild);
        Assert.False(new AgentFeatureFlags().EnforceProductionPolicy("Staging").DebugFeaturesNotInBuild);
    }

    [Fact]
    public void FeatureFlags_RequestedDevFeatures_AreOffInABuildWithoutThem()
    {
        var backend = new BackendFeatureFlags { EnableDevFeatures = true }.EnforceProductionPolicy("Development");
        var agent = new AgentFeatureFlags { EnableDevFeatures = true }.EnforceProductionPolicy("Development");

        Assert.Equal(ExpectDevFeatures, backend.EnableDevFeatures);
        Assert.Equal(!ExpectDevFeatures, backend.DevFeaturesNotInBuild);
        Assert.Equal(ExpectDevFeatures, agent.EnableDevFeatures);
        Assert.Equal(!ExpectDevFeatures, agent.DevFeaturesNotInBuild);
    }
}
