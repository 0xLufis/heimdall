using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// A client PC without an organisation (auto-registered, unassigned) may belong to any organisation: only system
/// administrators open remote sessions to it (the remote-access answer the dashboard and the BFF gateway use) or run
/// commands on it (agent commands, plugin pushes, diagnostic snapshots). Tenants and platform-wide roles without system
/// administration (the plant director) are refused (remote-01 remainder, SECURITY_AND_COMPLIANCE 9.1a).
/// </summary>
public class OrganizationlessClientPcControlTests
{
    private static readonly CommandSigner Signer = new(privateKeyPem: null, allowTemporaryKey: true);

    private static IAuthorizationService Authorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddPlantScopePolicies());
        return services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
    }

    private static async Task<(TestDbContextFactory Factory, ClientPc Shared, ClientPc Owned)> SeedAsync()
    {
        var factory = TestSupport.NewFactory("orgless-control");
        var shared = new ClientPc { Id = Guid.NewGuid(), Name = "PC-G", Hostname = "pc-g", MacAddress = "02:00:00:00:00:0D", MachineIdentifier = "m-g" };
        var owned = new ClientPc { Id = Guid.NewGuid(), Name = "PC-A", Hostname = "pc-a", MacAddress = "02:00:00:00:00:0A", MachineIdentifier = "m-a", OrganizationId = "org-a" };
        foreach (var pc in new[] { shared, owned })
        {
            pc.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithVnc(null, new Heimdall.Contracts.Inventory.RemoteAccessEndpointDto { Host = pc.Hostname, Port = 6080 });
        }
        await using var db = factory.CreateDbContext();
        db.ClientPcs.AddRange(shared, owned);
        await db.SaveChangesAsync();
        return (factory, shared, owned);
    }

    private static System.Security.Claims.ClaimsPrincipal PlantDirector() => TestSupport.Caller(null, "u-director", HeimdallRoles.PlantDirector);

    private static AgentCommandController Commands(TestDbContextFactory factory, System.Security.Claims.ClaimsPrincipal user) =>
        new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, Signer, Authorization()).As(user);

    [Fact]
    public async Task AgentCommands_ToAPcWithoutOrganisation_NeedSystemAdministration()
    {
        var (factory, shared, owned) = await SeedAsync();

        // The plant director reaches every organisation's PCs, but not the unassigned ones.
        var refused = Assert.IsType<ObjectResult>(await Commands(factory, PlantDirector()).FileCheck(shared.Id, "C:\\Recipes\\a.csv"));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal(ErrorCode.AccessDenied, Assert.IsType<ApiError>(refused.Value).Code);
        Assert.IsType<OkObjectResult>(await Commands(factory, PlantDirector()).FileCheck(owned.Id, "C:\\Recipes\\a.csv"));
        // A tenant does not find it to command (as before).
        Assert.IsType<NotFoundObjectResult>(await Commands(factory, TestSupport.Caller("org-a", "u-eng", HeimdallRoles.Engineer)).FileCheck(shared.Id, "C:\\a.csv"));
        Assert.IsType<OkObjectResult>(await Commands(factory, TestSupport.PlatformAdmin()).FileCheck(shared.Id, "C:\\Recipes\\a.csv"));

        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.QueuedAgentCommands.CountAsync(c => c.ClientPcId == shared.Id));
    }

    [Fact]
    public async Task RemoteAccess_ToAPcWithoutOrganisation_IsOpenedBySystemAdministratorsOnly()
    {
        var (factory, shared, owned) = await SeedAsync();
        async Task<ActionResult<Heimdall.Contracts.Inventory.ControllerRemoteAccessDto>> Read(System.Security.Claims.ClaimsPrincipal user, string? scope, Guid id)
        {
            var db = factory.CreateDbContext();
            db.CurrentOrganizationId = scope;
            return await new ClientPcController(new ControllerRepository(db), NullLogger<ClientPcController>.Instance).As(user).GetRemoteAccess(id, Authorization());
        }

        var tenant = TestSupport.Caller("org-a", "u-eng", HeimdallRoles.Engineer);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>((await Read(tenant, "org-a", shared.Id)).Result).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>((await Read(PlantDirector(), null, shared.Id)).Result).StatusCode);
        Assert.IsType<OkObjectResult>((await Read(tenant, "org-a", owned.Id)).Result);
        var admin = Assert.IsType<OkObjectResult>((await Read(TestSupport.PlatformAdmin(), null, shared.Id)).Result);
        Assert.Equal("pc-g", Assert.IsType<Heimdall.Contracts.Inventory.ControllerRemoteAccessDto>(admin.Value).Vnc?.Host);
    }

    [Fact]
    public async Task DiagnosticSnapshots_OfAPcWithoutOrganisation_AreCapturedBySystemAdministratorsOnly()
    {
        var (factory, shared, _) = await SeedAsync();
        await using var db = factory.CreateDbContext();
        var controller = new ClientPcController(new ControllerRepository(db, Signer), NullLogger<ClientPcController>.Instance).As(PlantDirector());
        var refused = Assert.IsType<ObjectResult>((await controller.CaptureDiagnosticSnapshot(shared.Id, Authorization())).Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.False(await db.QueuedAgentCommands.AnyAsync());
        Assert.False(await db.DiagnosticSnapshots.AnyAsync());
    }

    [Fact]
    public async Task MayControl_RefusesAnonymousAndNonAdministrators_ForPcsWithoutOrganisation()
    {
        Assert.False(await OrganizationlessClientPcControl.MayControlAsync(null, null, null));
        Assert.False(await OrganizationlessClientPcControl.MayControlAsync(new System.Security.Claims.ClaimsPrincipal(), null, null));
        Assert.False(await OrganizationlessClientPcControl.MayControlAsync(PlantDirector(), null, null));
        Assert.True(await OrganizationlessClientPcControl.MayControlAsync(TestSupport.PlatformAdmin(), null, null));
        Assert.True(await OrganizationlessClientPcControl.MayControlAsync(PlantDirector(), Authorization(), "org-a"));
    }
}
