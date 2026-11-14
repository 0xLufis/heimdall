using System.Reflection;
using App.Contracts.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace App.Backend.Tests;

/// <summary>
/// Dev features are compiled in only with <c>HEIMDALL_DEV</c> (<c>HeimdallDevFeatures</c> in Directory.Build.props:
/// Debug yes, Release no). Reflects over the built backend and agent assemblies: a build without the flag must not
/// contain the dev endpoints, the anonymous dev administrator or the agent's simulation servers, and a dev build
/// must contain them (so the list below cannot go stale). Runs in both configurations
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

    private static readonly Assembly Backend = typeof(App.Backend.Api.Program).Assembly;
    private static readonly Assembly Agent = typeof(App.Agent.Daemon.Worker).Assembly;
    private static readonly Assembly Contracts = typeof(HeimdallBuild).Assembly;

    /// <summary>Dev-only types, by assembly and full name (nested types with '+').</summary>
    public static TheoryData<string, string> DevTypes => new()
    {
        { "backend", "App.Backend.Api.Security.DevAdministratorFallback" },
        { "backend", "App.Backend.Api.Dtos.DevLoginRequest" },
        { "backend", "App.Backend.Api.Dtos.DevOverrideSettingDto" },
        { "backend", "App.Backend.Api.Controllers.V1.PluginController+RegisterPluginDto" },
        { "agent", "App.Agent.Daemon.Infrastructure.Beckhoff.AdsSimulationServer" },
        { "agent", "App.Agent.Daemon.Infrastructure.Beckhoff.IAdsSimulationServer" },
        { "agent", "App.Agent.Daemon.Infrastructure.Beckhoff.AdsMemoryReporter" },
        { "agent", "App.Agent.Daemon.Infrastructure.Beckhoff.IAdsMemoryReporter" },
        { "agent", "App.Agent.Daemon.Infrastructure.Opc.MinimalOpcServer" },
        { "agent", "App.Agent.Daemon.Infrastructure.Opc.IMinimalOpcServer" },
        { "agent", "App.Agent.Daemon.LocalApi.DevSimulationApi" },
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
    };

    [Fact]
    public void EveryAssembly_WasBuiltWithTheSameDevFeatureSetting()
    {
        // HeimdallBuild is compiled into App.Contracts; a mismatch means the test and the product were built differently.
        Assert.Equal(ExpectDevFeatures, HeimdallBuild.DevFeatures);
        Assert.Equal(ExpectDevFeatures ? "dev" : "release", HeimdallBuild.Flavor);
        Assert.Equal(ExpectDevFeatures, Contracts.GetType("App.Contracts.Configuration.HeimdallBuild") != null && HeimdallBuild.DevFeatures);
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
        var controller = Backend.GetType($"App.Backend.Api.Controllers.V1.{parts[0]}", throwOnError: true)!;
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
