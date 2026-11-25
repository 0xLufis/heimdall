using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Module gating in the backend (<see cref="ModuleGateMiddleware"/>): every controller and hub names its module,
/// a disabled module's endpoints answer 503 <c>ModuleDisabled</c> to every caller, and the backend agrees with the
/// web app's BFF on the module switches and on the backend paths the BFF gates.
/// </summary>
public class PlatformModuleGateTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public PlatformModuleGateTests(CustomWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Heimdall.Backend.Api.Program> WithModules(PlatformModuleFlags modules) =>
        _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<PlatformModuleFlags>();
            s.AddSingleton(modules);
        }));

    private static IEnumerable<RouteEndpoint> Endpoints(IServiceProvider services) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

    private static ControllerActionDescriptor? Action(Endpoint e) => e.Metadata.GetMetadata<ControllerActionDescriptor>();

    // ------------------------------------------------------------------ every endpoint is mapped

    [Fact]
    public void EveryControllerAndHub_NamesItsModule()
    {
        var controllers = typeof(MaintenanceHub).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t))
            .ToList();
        Assert.NotEmpty(controllers);
        var unmapped = controllers.Where(t => t.GetCustomAttributes(typeof(PlatformModuleAttribute), true).Length == 0).Select(t => t.Name).ToList();
        Assert.True(unmapped.Count == 0, "Controllers without [PlatformModule] (name the module, or PlatformModuleId.Core for always-on): " + string.Join(", ", unmapped));

        var hubs = typeof(MaintenanceHub).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Microsoft.AspNetCore.SignalR.Hub).IsAssignableFrom(t)).ToList();
        Assert.NotEmpty(hubs);
        Assert.All(hubs, h => Assert.NotEmpty(h.GetCustomAttributes(typeof(PlatformModuleAttribute), true)));
    }

    [Fact]
    public void EveryControllerAndHubEndpoint_CarriesAModule_AndActionOverridesSayWhy()
    {
        var endpoints = Endpoints(_factory.Services).ToList();
        var unmapped = endpoints
            .Where(e => Action(e) != null || e.RoutePattern.RawText?.StartsWith("/hubs", StringComparison.OrdinalIgnoreCase) == true)
            .Where(e => ModuleGateMiddleware.ModuleOf(e) == null)
            .Select(e => e.DisplayName).ToList();
        Assert.True(unmapped.Count == 0, "Endpoints without a module: " + string.Join(", ", unmapped));
        Assert.Contains(endpoints, e => e.RoutePattern.RawText == "/hubs/maintenance" && ModuleGateMiddleware.ModuleOf(e) == PlatformModuleId.Core);

        // An action that leaves its controller's module must give the reason.
        foreach (var e in endpoints.Where(e => Action(e) != null))
        {
            var action = Action(e)!;
            var own = action.MethodInfo.GetCustomAttributes(typeof(PlatformModuleAttribute), false).Cast<PlatformModuleAttribute>().SingleOrDefault();
            var controller = action.ControllerTypeInfo.GetCustomAttributes(typeof(PlatformModuleAttribute), true).Cast<PlatformModuleAttribute>().Single();
            if (own != null && own.Module != controller.Module)
            {
                Assert.False(string.IsNullOrWhiteSpace(own.Reason), $"{action.DisplayName} overrides its controller's module without a reason");
                Assert.Equal(own.Module, ModuleGateMiddleware.ModuleOf(e)); // the action's attribute wins
            }
        }
    }

    /// <summary>The module table (docs/MODULE_ARCHITECTURE.md section 4C); a change here is a change of that table.</summary>
    [Fact]
    public void ModuleTable_IsAsDocumented()
    {
        var expected = new Dictionary<string, PlatformModuleId>
        {
            ["MaintenanceTicketController"] = PlatformModuleId.Ticketing,
            ["TicketAttachmentController"] = PlatformModuleId.Ticketing,
            ["TicketTaskLinkController"] = PlatformModuleId.Ticketing,
            ["TicketTemplateController"] = PlatformModuleId.Ticketing,
            ["DelegationController"] = PlatformModuleId.Ticketing,
            ["TechnicianController"] = PlatformModuleId.Ticketing,
            ["TaskBoardController"] = PlatformModuleId.Ticketing,
            ["TaskTrackerConnectionController"] = PlatformModuleId.Ticketing,
            ["TaskTrackerWebhookController"] = PlatformModuleId.Ticketing,
            ["TerminalTicketController"] = PlatformModuleId.Ticketing,
            ["EscalationController"] = PlatformModuleId.Ticketing,
            ["InventoryController"] = PlatformModuleId.Inventory,
            ["ComponentController"] = PlatformModuleId.Inventory,
            ["PartsCatalogueController"] = PlatformModuleId.Inventory,
            ["AnalyticsController"] = PlatformModuleId.Telemetry,
            ["DiagnosticSnapshotController"] = PlatformModuleId.Telemetry,
        };
        var actual = typeof(MaintenanceHub).Assembly.GetTypes()
            .Select(t => (t.Name, Attr: t.GetCustomAttributes(typeof(PlatformModuleAttribute), true).Cast<PlatformModuleAttribute>().SingleOrDefault()))
            .Where(t => t.Attr != null && t.Attr.Module != PlatformModuleId.Core)
            .ToDictionary(t => t.Name, t => t.Attr!.Module);
        Assert.Equal(expected.OrderBy(k => k.Key), actual.OrderBy(k => k.Key));

        // Action-level exceptions.
        var endpoints = Endpoints(_factory.Services).Where(e => Action(e) != null).ToList();
        PlatformModuleId? Of(string controller, string action) =>
            endpoints.Where(e => Action(e)!.ControllerName == controller && Action(e)!.ActionName == action).Select(ModuleGateMiddleware.ModuleOf).Distinct().Single();
        Assert.Equal(PlatformModuleId.Core, Of("DiagnosticSnapshot", "IngestCrashTelemetry"));
        Assert.Equal(PlatformModuleId.Core, Of("DiagnosticSnapshot", "IngestRecipeChangeEvent"));
        Assert.Equal(PlatformModuleId.Inventory, Of("ReportExport", "ExportInventory"));
        Assert.Equal(PlatformModuleId.Core, Of("ReportExport", "ExportTelemetry"));
    }

    // ------------------------------------------------------------------ the gate at run time

    private static readonly Regex RouteParameter = new(@"\{(\*\*?)?([^}:=?]+)(:[^}=?]*)?(=[^}]*)?\??\}", RegexOptions.Compiled);

    /// <summary>A concrete URL for a route template: GUIDs, integers or a word for its parameters.</summary>
    private static string Url(RouteEndpoint e)
    {
        var template = e.RoutePattern.RawText ?? string.Empty;
        var path = RouteParameter.Replace(template, m =>
            m.Groups[3].Value.Contains("guid") ? Guid.NewGuid().ToString()
            : m.Groups[3].Value.Contains("int") ? "1"
            : "x");
        return "/" + path.TrimStart('/');
    }

    private static string Method(RouteEndpoint e) =>
        e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods.FirstOrDefault() ?? "GET";

    private static async Task<(HttpStatusCode Status, string? CodeName, string Body)> SendAsync(HttpClient client, string method, string url)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        string? codeName = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("codeName", out var c)) codeName = c.GetString();
        }
        catch (JsonException)
        {
        }
        return (response.StatusCode, codeName, body);
    }

    [Theory]
    [InlineData(PlatformModuleId.Ticketing)]
    [InlineData(PlatformModuleId.Inventory)]
    [InlineData(PlatformModuleId.Telemetry)]
    public async Task DisabledModule_RefusesEveryOneOfItsEndpoints_With503ModuleDisabled(PlatformModuleId module)
    {
        var others = new[] { PlatformModuleId.Ticketing, PlatformModuleId.Inventory, PlatformModuleId.Telemetry }.Where(m => m != module).ToArray();
        await using var host = WithModules(PlatformModuleFlags.Only(others));
        var client = host.CreateClient();
        var gated = Endpoints(host.Services).Where(e => ModuleGateMiddleware.ModuleOf(e) == module).ToList();
        Assert.NotEmpty(gated);
        foreach (var e in gated)
        {
            var (method, url) = (Method(e), Url(e));
            var (status, codeName, body) = await SendAsync(client, method, url);
            Assert.True(status == HttpStatusCode.ServiceUnavailable && codeName == "ModuleDisabled",
                $"{method} {url} ({e.DisplayName}) answered {(int)status} {body}");
            Assert.Contains($"Module '{PlatformModuleFlags.Name(module)}' is currently disabled on this instance.", body);
        }
    }

    [Fact]
    public async Task DisabledModules_LeaveCoreAndTheAgentReportEndpointsAvailable()
    {
        await using var host = WithModules(PlatformModuleFlags.Only());
        var client = host.CreateClient();
        foreach (var (method, url) in new[]
        {
            ("GET", "/api/v1/Machine"),
            ("GET", "/api/v1/ClientPc"),
            ("POST", "/api/v1/DiagnosticSnapshot/crash-telemetry"),
            ("POST", "/api/v1/DiagnosticSnapshot/recipe-changed"),
            ("GET", "/api/v1/ReportExport/odata/machines"),
            ("POST", "/hubs/maintenance/negotiate?negotiateVersion=1"),
        })
        {
            var (status, codeName, body) = await SendAsync(client, method, url);
            Assert.True(codeName != "ModuleDisabled" && status != HttpStatusCode.ServiceUnavailable, $"{method} {url} answered {(int)status} {body}");
        }
    }

    [Theory]
    [InlineData(PlatformModuleId.Ticketing, "GET", "/api/v1/tickets")]
    [InlineData(PlatformModuleId.Ticketing, "GET", "/api/v1/tasks")]
    [InlineData(PlatformModuleId.Inventory, "GET", "/api/v1/parts-catalogue/suppliers")]
    [InlineData(PlatformModuleId.Telemetry, "GET", "/api/v1/Analytics/kpis")]
    public async Task EnabledModule_ReachesTheAction(PlatformModuleId module, string method, string url)
    {
        await using var host = WithModules(PlatformModuleFlags.Only(module));
        var (status, _, body) = await SendAsync(host.CreateClient(), method, url);
        Assert.True(status == HttpStatusCode.OK, $"{method} {url} answered {(int)status} {body}");

        await using var off = WithModules(PlatformModuleFlags.Only());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(off.CreateClient(), method, url)).Status);
    }

    // ------------------------------------------------------------------ the module switches

    private static PlatformModuleFlags Resolve(params (string Key, string? Value)[] env)
    {
        var map = env.ToDictionary(e => e.Key, e => e.Value);
        return PlatformModuleFlags.FromProvider(k => map.TryGetValue(k, out var v) ? v : null);
    }

    private static string Enabled(PlatformModuleFlags flags) =>
        string.Join(",", flags.Enabled.Where(m => m != PlatformModuleId.Core).Select(PlatformModuleFlags.Name));

    [Fact]
    public void Switches_FollowTheBffPrecedence()
    {
        Assert.Equal("ticketing,inventory,telemetry", Enabled(Resolve()));
        Assert.Equal("ticketing,telemetry", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", "telemetry-ticketing"))));
        Assert.Equal("ticketing", Enabled(Resolve(("HEIMDALL_PRESET", " Dispatch "))));
        Assert.Equal("telemetry", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", "edge"))));
        Assert.Equal("", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", "lean"))));
        Assert.Equal("ticketing,inventory,telemetry", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", "unknown"))));
        // An empty preset falls through to the alias (TS ||).
        Assert.Equal("telemetry", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", ""), ("HEIMDALL_PRESET", "telemetry-only"))));

        // Inclusion list replaces the preset; unlisted add-ons are off.
        Assert.Equal("ticketing", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", "all"), ("HEIMDALL_MODULES", "core, Tickets"))));
        Assert.Equal("", Enabled(Resolve(("HEIMDALL_MODULES", "core"))));
        Assert.Equal("", Enabled(Resolve(("HEIMDALL_MODULES", ","))));
        Assert.Equal("ticketing,inventory,telemetry", Enabled(Resolve(("HEIMDALL_MODULES", "   "))));
        Assert.Equal("inventory,telemetry", Enabled(Resolve(("HEIMDALL_ENABLED_MODULES", "parts,industrial-telemetry"))));

        // Exclusion list.
        Assert.Equal("ticketing", Enabled(Resolve(("HEIMDALL_DISABLED_MODULES", "inventory-assets,telemetry"))));
        Assert.Equal("ticketing,telemetry", Enabled(Resolve(("HEIMDALL_DISABLE_MODULES", "parts"))));

        // Single switches win; the first variable that is set decides, even when empty (TS ??).
        Assert.Equal("ticketing,telemetry", Enabled(Resolve(("HEIMDALL_MODULE_PRESET", "core-only"), ("HEIMDALL_MODULE_TICKETING", "yes"), ("ENABLE_TELEMETRY", "On"))));
        Assert.Equal("inventory,telemetry", Enabled(Resolve(("NUXT_PUBLIC_ENABLE_TICKETING", "disabled"))));
        Assert.Equal("ticketing,inventory,telemetry", Enabled(Resolve(("HEIMDALL_MODULE_TICKETING", ""), ("HEIMDALL_ENABLE_TICKETING", "false"))));
        Assert.Equal("ticketing,inventory,telemetry", Enabled(Resolve(("HEIMDALL_MODULE_TICKETING", "maybe"), ("HEIMDALL_ENABLE_TICKETING", "false"))));
        Assert.Equal("inventory,telemetry", Enabled(Resolve(("HEIMDALL_MODULE_TICKETING", "0"))));

        // Typos are ignored (as by the BFF) but reported for the start-up warning.
        Assert.Empty(Resolve(("HEIMDALL_MODULES", "core,ticketing"), ("HEIMDALL_MODULE_TELEMETRY", "off")).Unrecognised);
        var typos = Resolve(("HEIMDALL_MODULE_PRESET", "core_only"), ("HEIMDALL_DISABLED_MODULES", "inventry"), ("HEIMDALL_MODULE_TICKETING", "flase"));
        Assert.Equal("ticketing,inventory,telemetry", Enabled(typos));
        Assert.Equal(new[] { "HEIMDALL_MODULE_PRESET=core_only", "HEIMDALL_DISABLED_MODULES entry inventry", "HEIMDALL_MODULE_TICKETING=flase" }, typos.Unrecognised);
    }

    // ------------------------------------------------------------------ parity with the BFF (TypeScript source as text)

    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "frontend", "web"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Web(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot(), "src", "frontend", "web" }.Concat(parts).ToArray()));

    [Fact]
    public void Switches_UseTheSameVariablesPresetsAliasesAndWordsAsTheBff()
    {
        var ts = Web("app", "utils", "moduleFlags.ts");
        var resolver = ts[ts.IndexOf("export function resolveModuleFlagsFromEnv", StringComparison.Ordinal)..];

        var tsVariables = Regex.Matches(resolver, @"env\.([A-Z_]+)").Select(m => m.Groups[1].Value).ToHashSet();
        var netVariables = PlatformModuleFlags.PresetVariables.Concat(PlatformModuleFlags.EnabledListVariables)
            .Concat(PlatformModuleFlags.DisabledListVariables).Concat(PlatformModuleFlags.SwitchVariables.Values.SelectMany(v => v)).ToHashSet();
        Assert.Equal(tsVariables.OrderBy(v => v), netVariables.OrderBy(v => v));
        foreach (var (module, names) in PlatformModuleFlags.SwitchVariables)
        {
            // Same order (precedence) as the TS `??` chain of that module.
            var chain = Regex.Match(resolver, @"const explicit" + module + @" = parseEnvBoolean\(([^)]*)\)").Groups[1].Value;
            Assert.Equal(names, Regex.Matches(chain, @"env\.([A-Z_]+)").Select(m => m.Groups[1].Value).ToList());
        }

        var tsPresets = Regex.Matches(resolver, @"preset === '([^']+)'").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(tsPresets.OrderBy(p => p), PlatformModuleFlags.Presets.Keys.OrderBy(p => p));
        // Each preset enables the same modules: the assignments after the matching `if`.
        foreach (Match branch in Regex.Matches(resolver, @"if \(((?:preset === '[^']+'(?: \|\| )?)+)\) \{\s*ticketing = (true|false)\s*inventory = (true|false)\s*telemetry = (true|false)"))
        {
            var expected = new List<PlatformModuleId>();
            if (branch.Groups[2].Value == "true") expected.Add(PlatformModuleId.Ticketing);
            if (branch.Groups[3].Value == "true") expected.Add(PlatformModuleId.Inventory);
            if (branch.Groups[4].Value == "true") expected.Add(PlatformModuleId.Telemetry);
            foreach (Match preset in Regex.Matches(branch.Groups[1].Value, @"'([^']+)'"))
            {
                Assert.Equal(expected, PlatformModuleFlags.Presets[preset.Groups[1].Value].OrderBy(m => m));
            }
        }
        Assert.Equal(5, Regex.Matches(resolver, @"if \(((?:preset === '[^']+'(?: \|\| )?)+)\) \{\s*ticketing").Count);

        foreach (var (module, aliases) in PlatformModuleFlags.ListAliases)
        {
            var line = Regex.Match(resolver, @"\n\s*" + PlatformModuleFlags.Name(module) + @" = allowed\.includes[^\n]*").Value;
            Assert.Equal(aliases.OrderBy(a => a), Regex.Matches(line, @"includes\('([^']+)'\)").Select(m => m.Groups[1].Value).OrderBy(a => a));
        }

        Assert.Contains("['" + string.Join("', '", PlatformModuleFlags.TrueWords) + "'].includes(trimmed)", ts);
        Assert.Contains("['" + string.Join("', '", PlatformModuleFlags.FalseWords) + "'].includes(trimmed)", ts);
    }

    /// <summary>
    /// Backend route prefixes the backend gates but the BFF's generic proxy does not (its map is per first path segment,
    /// and these share theirs with core endpoints or are missing): a BFF follow-up, kept exact so it is noticed when
    /// the BFF catches up. The BFF gates its own routes of the first two (<c>/api/integrations/task-trackers</c>,
    /// <c>/api/terminal/ticket</c>) in <c>02.moduleGating.ts</c>.
    /// </summary>
    private static readonly string[] GatedOnlyByTheBackend = { "escalations", "integrations/task-trackers", "terminal/tickets" };

    [Fact]
    public void BackendPathMap_AgreesWithTheBffProxy()
    {
        var ts = Web("server", "utils", "featureFlags.ts");
        var block = Regex.Match(ts, @"PROXY_MODULE_SEGMENTS[^{]*\{([^}]*)\}").Groups[1].Value;
        var bff = Regex.Matches(block, @"'?([A-Za-z-]+)'?\s*:\s*'(ticketing|inventory|telemetry)'")
            .ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => Enum.Parse<PlatformModuleId>(m.Groups[2].Value, ignoreCase: true));
        Assert.NotEmpty(bff);

        // The controller-level module of every /api/v1 endpoint, by its path below /api/v1.
        var routes = Endpoints(_factory.Services).Where(e => Action(e) != null)
            .Select(e => (Path: (e.RoutePattern.RawText ?? string.Empty).TrimStart('/').ToLowerInvariant(),
                Module: Action(e)!.ControllerTypeInfo.GetCustomAttributes(typeof(PlatformModuleAttribute), true).Cast<PlatformModuleAttribute>().Single().Module))
            .Where(r => r.Path.StartsWith("api/v1/", StringComparison.Ordinal))
            .Select(r => (Path: r.Path["api/v1/".Length..], r.Module))
            .ToList();

        // Every segment the BFF gates belongs to that module here, for every controller under it.
        foreach (var (segment, module) in bff)
        {
            var under = routes.Where(r => r.Path.Split('/')[0] == segment).ToList();
            Assert.True(under.Count > 0, $"The BFF gates '{segment}', which is no backend path");
            Assert.All(under, r => Assert.True(r.Module == module, $"api/v1/{r.Path} is {r.Module} here, {module} in the BFF"));
        }

        // Every gated backend controller is covered by the BFF, or listed as a known gap.
        var uncovered = routes.Where(r => r.Module != PlatformModuleId.Core && !bff.ContainsKey(r.Path.Split('/')[0]))
            .Select(r => GatedOnlyByTheBackend.FirstOrDefault(p => r.Path == p || r.Path.StartsWith(p + "/", StringComparison.Ordinal)) ?? r.Path)
            .Distinct().OrderBy(p => p).ToList();
        Assert.Equal(GatedOnlyByTheBackend.OrderBy(p => p), uncovered);
    }
}
