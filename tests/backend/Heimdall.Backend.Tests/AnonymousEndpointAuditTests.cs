using Heimdall.Backend.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Every endpoint without a user session is deliberate: it is on <see cref="AnonymousAllowList"/> with the
/// credential that replaces the session, and everything else falls under [Authorize] or the deny-by-default
/// fallback policy.
/// </summary>
public class AnonymousEndpointAuditTests : IClassFixture<CustomWebApplicationFactory>
{
    /// <summary>Controller.Action of each [AllowAnonymous] action, with what protects it instead.</summary>
    private static readonly Dictionary<string, string> AnonymousAllowList = new()
    {
        ["CopiaController.HandleWebhook"] = "HMAC signature (COPIA_WEBHOOK_SECRET), 503 when unset outside Development / Test",
        ["DiagnosticSnapshotController.IngestCrashTelemetry"] = "device signature or agent key (AgentRequestAuthenticator)",
        ["DiagnosticSnapshotController.IngestRecipeChangeEvent"] = "device signature or agent key (AgentRequestAuthenticator)",
        ["CertificateManagementController.GetTrustBundle"] = "public CA certificates",
        ["CertificateManagementController.GetCrl"] = "public certificate revocation list",
        ["CertificateManagementController.Ocsp"] = "public OCSP responder (CA-signed answers)",
        ["CertificateManagementController.OcspGet"] = "public OCSP responder (CA-signed answers)",
        ["PkiWorkstationController.ResolveWorkstation"] = "BFF service key",
        ["TerminalTicketController.Create"] = "BFF service key",
        ["TerminalStationController.Get"] = "BFF service key (+ workstation identity, bound stations only)",
        ["MaintenanceTicketController.CreateMachineRaisedTicket"] = "device signature, agent key or BFF service key",
        ["TaskTrackerWebhookController.Receive"] = "per-connection webhook secret (HMAC-SHA256 signature or token), refused without one in every environment",
    };

    private readonly CustomWebApplicationFactory _factory;

    public AnonymousEndpointAuditTests(CustomWebApplicationFactory factory) => _factory = factory;

    private IEnumerable<(string Name, EndpointMetadataCollection Metadata)> ControllerEndpoints() =>
        _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => (Action: e.Metadata.GetMetadata<ControllerActionDescriptor>(), e.Metadata))
            .Where(e => e.Action != null)
            .Select(e => ($"{e.Action!.ControllerTypeInfo.Name}.{e.Action.ActionName}", e.Metadata));

    [Fact]
    public void FallbackPolicy_RequiresAnAuthenticatedUser()
    {
        var options = _factory.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        Assert.NotNull(options.FallbackPolicy);
        Assert.Contains(options.FallbackPolicy!.Requirements, r => r is Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement);
    }

    [Fact]
    public void OnlyAllowListedActionsAreAnonymous()
    {
        var anonymous = ControllerEndpoints()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() != null)
            .Select(e => e.Name)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

        var unexpected = anonymous.Where(n => !AnonymousAllowList.ContainsKey(n)).ToList();
        Assert.True(unexpected.Count == 0, "Anonymous actions not on the allow list: " + string.Join(", ", unexpected));
    }

    [Fact]
    public void SessionlessMachineEndpoints_CarryTheirKeyFilter()
    {
        var endpoints = ControllerEndpoints().ToList();
        bool Has<T>(string name) => endpoints.Any(e => e.Name == name) && endpoints.Where(e => e.Name == name).All(e => e.Metadata.Any(m => m is T));

        Assert.True(Has<RequireAgentOrBffServiceKeyAttribute>("MaintenanceTicketController.CreateMachineRaisedTicket"));
        Assert.True(Has<RequireBffServiceKeyAttribute>("TerminalTicketController.Create"));
        Assert.True(Has<RequireBffServiceKeyAttribute>("TerminalStationController.Get"));
        Assert.True(Has<RequireBffServiceKeyAttribute>("PkiWorkstationController.ResolveWorkstation"));
    }
}
