using System.Reflection;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// <c>PUT api/v1/Machine/{id}/status</c> (security review r9, B-2): every status value against every role, with the
/// application's own authorization policies. A station is retired only through <c>POST {id}/decommission</c>.
/// </summary>
public class MachineStatusEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly IAuthorizationService _authorization;

    public MachineStatusEndpointTests(CustomWebApplicationFactory factory) =>
        _authorization = factory.Services.GetRequiredService<IAuthorizationService>();

    private static readonly string[] Roles = typeof(HeimdallRoles)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToArray();

    private static readonly string[] Statuses =
    {
        "active", "maintenance", "inactive", "decommissioned", "dismantled",
        "ACTIVE", "Maintenance", " Inactive ", "Decommissioned", "DISMANTLED", "retired", "broken<script>"
    };

    public static IEnumerable<object[]> StatusByRole() =>
        from role in Roles from status in Statuses select new object[] { status, role };

    private async Task<bool> Allows(string role, string policy) =>
        (await _authorization.AuthorizeAsync(TestSupport.Caller("org-a", "u-a", role), policy)).Succeeded;

    private (MachineController Controller, AppDbContext Db, Guid StationId) Build(string role, string currentStatus)
    {
        var db = TestSupport.NewFactory("machine-status").CreateDbContext();
        db.CurrentOrganizationId = "org-a";
        var station = new Machine { Id = Guid.NewGuid(), Name = "OP-10", Status = currentStatus, OrganizationId = "org-a" };
        db.Machines.Add(station);
        db.SaveChanges();
        var controller = new MachineController(new StationRepository(db), db, null, _authorization)
            .As(TestSupport.Caller("org-a", "u-a", role));
        return (controller, db, station.Id);
    }

    [Theory]
    [MemberData(nameof(StatusByRole))]
    public async Task StatusEndpoint_SetsOnlyOperationalStatuses_ForTheRolesAllowedToSetThem(string status, string role)
    {
        // The endpoint's own [Authorize] policy is applied by the pipeline before the action runs.
        if (!await Allows(role, AuthorizationPolicies.MaintenanceOperations)) return;

        var (controller, db, stationId) = Build(role, "active");
        var result = await controller.UpdateMachineStatus(stationId, new MachineStatusUpdateDto { Status = status });
        var normalized = status.Trim().ToLowerInvariant();
        var stored = (await db.Machines.AsNoTracking().SingleAsync(m => m.Id == stationId)).Status;

        if (normalized is "decommissioned" or "dismantled" or "retired" or "broken<script>")
        {
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal("active", stored);
        }
        else if (normalized == "inactive" && !await Allows(role, AuthorizationPolicies.EndpointConfigManagement))
        {
            Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.Equal("active", stored);
        }
        else
        {
            Assert.IsType<OkObjectResult>(result);
            Assert.Equal(normalized, stored);
        }
    }

    [Theory]
    [InlineData(HeimdallRoles.User, false)]
    [InlineData(HeimdallRoles.Operator, false)]
    [InlineData(HeimdallRoles.Technician, false)]
    [InlineData(HeimdallRoles.Engineer, true)]
    [InlineData(HeimdallRoles.SystemAdmin, true)]
    public async Task RetiredStation_IsBroughtBack_OnlyByRolesThatConfigureStations(string role, bool allowed)
    {
        var (controller, db, stationId) = Build(role, "Decommissioned");
        var result = await controller.UpdateMachineStatus(stationId, new MachineStatusUpdateDto { Status = "active" });
        var stored = (await db.Machines.AsNoTracking().SingleAsync(m => m.Id == stationId)).Status;
        if (allowed)
        {
            Assert.IsType<OkObjectResult>(result);
            Assert.Equal("active", stored);
        }
        else
        {
            Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.Equal("Decommissioned", stored);
        }
    }

    [Fact]
    public async Task WithoutAnAuthorizationService_PrivilegedStatusesFailClosed()
    {
        var db = TestSupport.NewFactory("machine-status-noauthz").CreateDbContext();
        var station = new Machine { Id = Guid.NewGuid(), Name = "OP-10", Status = "active", OrganizationId = "org-a" };
        db.Machines.Add(station);
        db.SaveChanges();
        var controller = new MachineController(new StationRepository(db), db).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.SystemAdmin));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.UpdateMachineStatus(station.Id, new MachineStatusUpdateDto { Status = "inactive" })).StatusCode);
        Assert.IsType<OkObjectResult>(await controller.UpdateMachineStatus(station.Id, new MachineStatusUpdateDto { Status = "maintenance" }));
    }
}
