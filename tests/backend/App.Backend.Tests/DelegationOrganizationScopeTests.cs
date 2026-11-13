using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using App.Backend.Api.Controllers.V1;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Contracts.Personnel;
using App.Contracts.Security;
using App.Infrastructure.Services;
using App.Shared.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace App.Backend.Tests;

/// <summary>Personnel groups take their organisation from the caller's claims, never from the request body.</summary>
public class DelegationOrganizationScopeTests
{
    private static IAuthorizationService Authorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddPolicy(AuthorizationPolicies.SystemAdministration,
            p => p.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector)));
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
}
