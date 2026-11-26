using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Dedication governance on <c>api/v1/Technician/rules</c> (formerly only in the BFF): who may dedicate whom comes
/// from the caller's claims, and the body carries no caller or server fields.
/// </summary>
public class TechnicianRuleGovernanceTests
{
    private static async Task<TestDbContextFactory> SeedAsync()
    {
        var factory = TestSupport.NewFactory("technician-rules");
        await using var seed = factory.CreateDbContext();
        seed.AuthUsers.AddRange(
            new AuthUser { Id = "u-tech", Name = "Tess Tech", Email = "tess@heimdall.local", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-tech2", Name = "Tom Tech", Email = "tom@heimdall.local", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-eng", Name = "Erin Engineer", Email = "erin@heimdall.local", Role = HeimdallRoles.Engineer },
            new AuthUser { Id = "u-manager", Name = "Mona Manager", Email = "mona@heimdall.local", Role = HeimdallRoles.Manager });
        // The rules' machine target must exist (review r9 C-3).
        seed.InventoryItems.Add(new Machine { Name = "Press OP20", CustomIdentifier = "OP20" });
        await seed.SaveChangesAsync();
        return factory;
    }

    private static TechnicianController Controller(TestDbContextFactory factory, string userId, params string[] roles)
    {
        var db = factory.CreateDbContext();
        return new TechnicianController(new TechnicianRepository(db), factory).As(TestSupport.Caller(null, userId, roles));
    }

    private static TechnicianRuleWriteDto Rule(string technicianId, string scopeType = "machine", string? backup = null) => new()
    {
        Name = "Dedication",
        TechnicianId = technicianId,
        TechnicianName = technicianId,
        ScopeType = scopeType,
        TargetId = "OP20",
        BackupTechnicianId = backup
    };

    private static int StatusOf<T>(ActionResult<T> result) => result.Result switch
    {
        CreatedAtActionResult => StatusCodes.Status201Created,
        OkObjectResult => StatusCodes.Status200OK,
        ObjectResult o => o.StatusCode ?? 0,
        NotFoundResult => StatusCodes.Status404NotFound,
        _ => 0
    };

    [Fact]
    public async Task TechniciansAndEngineers_DedicateOnlyThemselves()
    {
        var factory = await SeedAsync();
        var tech = Controller(factory, "u-tech", HeimdallRoles.Technician);

        Assert.Equal(StatusCodes.Status201Created, StatusOf(await tech.CreateRule(Rule("u-tech", "technology"), default)));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await tech.CreateRule(Rule("u-tech2"), default)));
        // Naming somebody else as the backup dedicates them too.
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await tech.CreateRule(Rule("u-tech", backup: "u-tech2"), default)));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await Controller(factory, "u-eng", HeimdallRoles.Engineer).CreateRule(Rule("u-tech"), default)));
        // Roles outside the governance tiers (operators, users) are self-only as well, not unrestricted.
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await Controller(factory, "u-op", HeimdallRoles.Operator).CreateRule(Rule("u-tech"), default)));

        await using var check = factory.CreateDbContext();
        Assert.Equal(new[] { "u-tech" }, await check.TechnicianRules.Select(r => r.TechnicianId).ToArrayAsync());
    }

    [Fact]
    public async Task ShiftLeaders_DedicateTechniciansToMachinesAndLines_NotTechnologies()
    {
        var factory = await SeedAsync();
        var shift = Controller(factory, "u-shift", HeimdallRoles.ShiftLeader);

        Assert.Equal(StatusCodes.Status201Created, StatusOf(await shift.CreateRule(Rule("u-tech", "machine"), default)));
        Assert.Equal(StatusCodes.Status201Created, StatusOf(await shift.CreateRule(Rule("u-tech", "group"), default)));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await shift.CreateRule(Rule("u-tech", "technology"), default)));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await shift.CreateRule(Rule("u-eng", "machine"), default)));
    }

    [Fact]
    public async Task GroupLeaders_DedicateAnyoneButManagement_AndManagersAnyone()
    {
        var factory = await SeedAsync();
        var group = Controller(factory, "u-group", HeimdallRoles.GroupLeader);

        Assert.Equal(StatusCodes.Status201Created, StatusOf(await group.CreateRule(Rule("u-eng", "technology"), default)));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await group.CreateRule(Rule("u-manager"), default)));
        Assert.Equal(StatusCodes.Status201Created, StatusOf(await Controller(factory, "u-manager", HeimdallRoles.Manager).CreateRule(Rule("u-manager", "technology"), default)));
        // A caller with several roles gets the widest tier.
        Assert.Equal(StatusCodes.Status201Created, StatusOf(await Controller(factory, "u-x", HeimdallRoles.Technician, HeimdallRoles.PlantDirector).CreateRule(Rule("u-manager"), default)));
    }

    [Fact]
    public async Task UpdateAndDelete_NeedTheSameAuthority_OverTheStoredRule_AndKeepAssignedByRole()
    {
        var factory = await SeedAsync();
        Guid othersRule;
        await using (var seed = factory.CreateDbContext())
        {
            var rule = new TechnicianRule { Name = "Tom's", TechnicianId = "u-tech2", TechnicianName = "Tom", ScopeType = "machine", TargetId = "OP20", AssignedByRole = "person" };
            seed.TechnicianRules.Add(rule);
            await seed.SaveChangesAsync();
            othersRule = rule.Id;
        }

        var tech = Controller(factory, "u-tech", HeimdallRoles.Technician);
        // Taking over somebody else's dedication by rewriting it to oneself is refused, and so is deleting it.
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await tech.UpdateRule(othersRule, Rule("u-tech"), default)));
        Assert.IsType<ObjectResult>(await tech.DeleteRule(othersRule, default));

        var manager = Controller(factory, "u-manager", HeimdallRoles.Manager);
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await manager.UpdateRule(othersRule, Rule("u-tech"), default)));
        await using (var check = factory.CreateDbContext())
        {
            var stored = await check.TechnicianRules.SingleAsync(r => r.Id == othersRule);
            Assert.Equal(("u-tech", "person"), (stored.TechnicianId, stored.AssignedByRole));
        }

        // Now the technician's own dedication: it may delete it (a fresh request: the first one's context still tracks the old row).
        Assert.IsType<NoContentResult>(await Controller(factory, "u-tech", HeimdallRoles.Technician).DeleteRule(othersRule, default));
    }

    /// <summary>
    /// Review r9 C-3: a tenant's dedication names members of its own organisation only, and a target it can see.
    /// </summary>
    [Fact]
    public async Task TenantRules_NameOwnMembersOnly_AndVisibleTargets()
    {
        var factory = await SeedAsync();
        await using (var seed = factory.CreateDbContext())
        {
            seed.AuthMembers.AddRange(
                new AuthMember { Id = "m-a", OrganizationId = "org-a", UserId = "u-tech" },
                new AuthMember { Id = "m-b", OrganizationId = "org-b", UserId = "u-tech2" });
            seed.InventoryItems.Add(new Machine { Name = "Foreign press", CustomIdentifier = "B-OP10", OrganizationId = "org-b" });
            await seed.SaveChangesAsync();
        }
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = "org-a";
        var http = new DefaultHttpContext { User = TestSupport.Caller("org-a", "u-manager", HeimdallRoles.Manager) };
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = "org-a";
        var manager = new TechnicianController(new TechnicianRepository(db), factory) { ControllerContext = new ControllerContext { HttpContext = http } };

        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await manager.CreateRule(Rule("u-tech2"), default)));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await manager.CreateRule(Rule("u-tech", backup: "u-tech2"), default)));
        var foreignTarget = Rule("u-tech");
        foreignTarget.TargetId = "B-OP10";
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await manager.CreateRule(foreignTarget, default)));
        await using (var check = factory.CreateDbContext()) Assert.Empty(await check.TechnicianRules.ToListAsync());

        Assert.Equal(StatusCodes.Status201Created, StatusOf(await manager.CreateRule(Rule("u-tech"), default)));
    }
}
