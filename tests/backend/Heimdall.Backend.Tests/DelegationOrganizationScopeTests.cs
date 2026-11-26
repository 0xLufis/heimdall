using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Personnel;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Personnel groups take their organisation from the caller's claims, never from the request body.</summary>
public class DelegationOrganizationScopeTests
{
    private static IAuthorizationService Authorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddPlantScopePolicies());
        return services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
    }

    private static (DelegationController Controller, AppDbContext Db) ControllerFor(string role, string? org)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("delegation-org-" + Guid.NewGuid().ToString("N")).Options);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u-1"), new(ClaimTypes.Role, role) };
        if (org != null) claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, org));
        var controller = new DelegationController(new DelegationRecipeService(db), db)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) }
            }
        };
        return (controller, db);
    }

    private static PersonnelGroupDto Body() => new() { Name = "Night shift", OrganizationId = "org-victim" };

    [Fact]
    public async Task CallerWithOrganization_GetsTheirOwn_NotTheBodyValue()
    {
        var (controller, db) = ControllerFor(HeimdallRoles.Engineer, "org-a");
        var result = await controller.CreatePersonnelGroup(Body(), Authorization());
        Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Equal("org-a", (await db.PersonnelGroups.SingleAsync()).OrganizationId);
    }

    [Fact]
    public async Task CallerWithoutOrganization_IsRefused()
    {
        var (controller, db) = ControllerFor(HeimdallRoles.Engineer, null);
        var result = await controller.CreatePersonnelGroup(Body(), Authorization());
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(db.PersonnelGroups);
    }

    [Fact]
    public async Task PlatformAdminWithoutOrganization_CreatesAGlobalGroup()
    {
        var (controller, db) = ControllerFor(HeimdallRoles.SystemAdmin, null);
        Assert.IsType<CreatedAtActionResult>((await controller.CreatePersonnelGroup(Body(), Authorization())).Result);
        Assert.Null((await db.PersonnelGroups.SingleAsync()).OrganizationId);
    }

    [Fact]
    public async Task NamelessGroup_IsRefused()
    {
        var (controller, db) = ControllerFor(HeimdallRoles.Engineer, "org-a");
        var result = await controller.CreatePersonnelGroup(new PersonnelGroupDto { Name = "  " }, Authorization());
        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(db.PersonnelGroups);
    }

    /// <summary>Initial members follow the add-member rule: existing users of the group's organisation only.</summary>
    [Fact]
    public async Task InitialMembers_MustBelongToTheOrganization()
    {
        var (controller, db) = ControllerFor(HeimdallRoles.Engineer, "org-a");
        db.AuthUsers.AddRange(new Heimdall.Shared.Entities.AuthUser { Id = "u-own", Name = "Own" }, new Heimdall.Shared.Entities.AuthUser { Id = "u-other", Name = "Other" });
        db.AuthMembers.AddRange(
            new Heimdall.Shared.Entities.AuthMember { Id = "m-1", OrganizationId = "org-a", UserId = "u-own" },
            new Heimdall.Shared.Entities.AuthMember { Id = "m-2", OrganizationId = "org-b", UserId = "u-other" });
        await db.SaveChangesAsync();

        foreach (var refused in new[] { "u-other", "u-unknown" })
        {
            var result = await controller.CreatePersonnelGroup(new PersonnelGroupDto { Name = "Team", MemberUserIds = new() { "u-own", refused } }, Authorization());
            Assert.IsType<BadRequestObjectResult>(result.Result);
        }
        Assert.Empty(db.PersonnelGroups);

        Assert.IsType<CreatedAtActionResult>((await controller.CreatePersonnelGroup(new PersonnelGroupDto { Name = "Team", MemberUserIds = new() { "u-own" } }, Authorization())).Result);
        Assert.Equal(new[] { "u-own" }, (await db.PersonnelGroups.Include(g => g.Members).SingleAsync()).Members.Select(m => m.UserId));
    }
}
