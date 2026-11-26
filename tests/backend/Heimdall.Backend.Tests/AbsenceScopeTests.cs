using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Absences of <c>api/v1/Technician</c> (review r9 C-4).</summary>
public class AbsenceScopeTests
{
    internal static async Task<TestDbContextFactory> SeedAsync()
    {
        var factory = TestSupport.NewFactory("absences");
        await using var seed = factory.CreateDbContext();
        seed.AuthUsers.AddRange(
            new AuthUser { Id = "u-tech", Name = "Tess Tech", Email = "tess@a.test", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-tech2", Name = "Tom Tech", Email = "tom@a.test", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-shift", Name = "Sam Shift", Email = "sam@a.test", Role = HeimdallRoles.ShiftLeader },
            new AuthUser { Id = "u-foreign", Name = "Fay Foreign", Email = "fay@b.test", Role = HeimdallRoles.Technician });
        seed.AuthMembers.AddRange(
            new AuthMember { Id = "m-1", OrganizationId = "org-a", UserId = "u-tech" },
            new AuthMember { Id = "m-2", OrganizationId = "org-a", UserId = "u-tech2" },
            new AuthMember { Id = "m-3", OrganizationId = "org-a", UserId = "u-shift" },
            new AuthMember { Id = "m-4", OrganizationId = "org-b", UserId = "u-foreign" });
        await seed.SaveChangesAsync();
        return factory;
    }

    internal static TechnicianController Controller(TestDbContextFactory factory, string userId, string role, string org = "org-a")
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = org;
        var http = new DefaultHttpContext { User = TestSupport.Caller(org, userId, role) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = org;
        return new TechnicianController(new TechnicianRepository(db), factory) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static ShiftAbsenceWriteDto Absence(string technicianId, string? backup = null) => new()
    {
        TechnicianId = technicianId,
        Reason = "Sick",
        EndDate = DateTimeOffset.UtcNow.AddDays(2),
        BackupTechnicianId = backup
    };

    private static int StatusOf<T>(ActionResult<T> result) => result.Result switch
    {
        CreatedAtActionResult => StatusCodes.Status201Created,
        OkObjectResult => StatusCodes.Status200OK,
        ObjectResult o => o.StatusCode ?? 0,
        _ => 0
    };

    [Fact]
    public async Task Technician_MarksOnlyItself_AndMarkedByIsTheCaller()
    {
        var factory = await SeedAsync();
        var tech = Controller(factory, "u-tech", HeimdallRoles.Technician);

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await tech.CreateAbsence(Absence("u-tech2"), default)));
        var created = Assert.IsType<ShiftAbsence>(Assert.IsType<CreatedAtActionResult>((await tech.CreateAbsence(Absence("u-tech", backup: "u-tech2"), default)).Result).Value);
        Assert.Equal(("u-tech", "Tess Tech", "u-tech"), (created.TechnicianId, created.TechnicianName, created.MarkedBy));

        // Another technician can neither change nor delete it; the shift leader (who manages technicians) can.
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await Controller(factory, "u-tech2", HeimdallRoles.Technician).UpdateAbsence(created.Id, Absence("u-tech2"), default)));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<ObjectResult>(await Controller(factory, "u-tech2", HeimdallRoles.Technician).DeleteAbsence(created.Id, default)).StatusCode);
        Assert.IsType<NoContentResult>(await Controller(factory, "u-shift", HeimdallRoles.ShiftLeader).DeleteAbsence(created.Id, default));
    }

    [Fact]
    public async Task Absences_NameMembersOfTheOrganisationOnly()
    {
        var factory = await SeedAsync();
        var shift = Controller(factory, "u-shift", HeimdallRoles.ShiftLeader);

        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await shift.CreateAbsence(Absence("u-foreign"), default)));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await shift.CreateAbsence(Absence("u-tech", backup: "u-foreign"), default)));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await shift.CreateAbsence(Absence("u-nobody"), default)));
        Assert.Equal(StatusCodes.Status201Created, StatusOf(await shift.CreateAbsence(Absence("u-tech"), default)));
    }

    [Fact]
    public async Task AbsenceDates_WithAnOffset_AreStoredAsUtc()
    {
        // PostgreSQL (Npgsql) writes only UTC offsets to timestamptz: "2026-12-09T23:59:59+01:00" from the web app
        // failed the save with a 500 (review r10). The same instant is stored, in UTC.
        var factory = await SeedAsync();
        var shift = Controller(factory, "u-shift", HeimdallRoles.ShiftLeader);
        var start = new DateTimeOffset(2026, 12, 8, 6, 0, 0, TimeSpan.FromHours(1));
        var end = new DateTimeOffset(2026, 12, 9, 23, 59, 59, TimeSpan.FromHours(1));
        var body = Absence("u-tech");
        body.StartDate = start;
        body.EndDate = end;
        var created = Assert.IsType<ShiftAbsence>(Assert.IsType<CreatedAtActionResult>((await shift.CreateAbsence(body, default)).Result).Value);
        Assert.Equal(TimeSpan.Zero, created.StartDate.Offset);
        Assert.Equal(TimeSpan.Zero, created.EndDate.Offset);
        Assert.Equal(start.UtcDateTime, created.StartDate.UtcDateTime);
        Assert.Equal(end.UtcDateTime, created.EndDate.UtcDateTime);

        var updated = Assert.IsType<ShiftAbsence>(Assert.IsType<OkObjectResult>((await shift.UpdateAbsence(created.Id, body, default)).Result).Value);
        Assert.Equal(TimeSpan.Zero, updated.EndDate.Offset);
    }
}
