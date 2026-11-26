using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review r9 C-6: escalation targets resolve to the people of the ticket's organisation (for a ticket without one,
/// the caller's), never to another organisation's personnel group, user or role holders.
/// </summary>
public class EscalationTargetScopeTests
{
    [Fact]
    public async Task Targets_DoNotResolveAnotherOrganisationsPeople()
    {
        var factory = TestSupport.NewFactory("escalation-targets");
        var foreignGroup = new PersonnelGroup { Name = "B night shift", OrganizationId = "org-b" };
        await using (var seed = factory.CreateDbContext())
        {
            seed.PersonnelGroups.Add(foreignGroup);
            seed.PersonnelGroupMembers.Add(new PersonnelGroupMember { PersonnelGroupId = foreignGroup.Id, UserId = "u-b", UserName = "Bob B" });
            seed.AuthUsers.AddRange(
                new AuthUser { Id = "u-a", Name = "Ann A", Role = HeimdallRoles.Technician },
                new AuthUser { Id = "u-b", Name = "Bob B", Role = HeimdallRoles.Technician });
            seed.AuthMembers.AddRange(
                new AuthMember { Id = "m-a", OrganizationId = "org-a", UserId = "u-a" },
                new AuthMember { Id = "m-b", OrganizationId = "org-b", UserId = "u-b" });
            await seed.SaveChangesAsync();
        }
        await using var tenant = factory.CreateDbContext();
        tenant.CurrentOrganizationId = "org-a";
        var service = new TicketEscalationService(tenant);
        var own = new MaintenanceTicket { Title = "t", OrganizationId = "org-a" };
        var shared = new MaintenanceTicket { Title = "t", OrganizationId = null };

        var (label, members) = await service.ResolveTargetAsync(own, new EscalationTargetDefinition { Kind = EscalationTargetKinds.PersonnelGroup, Value = foreignGroup.Id.ToString() });
        Assert.Empty(members);
        Assert.DoesNotContain("B night shift", label);
        Assert.Empty((await service.ResolveTargetAsync(own, new EscalationTargetDefinition { Kind = EscalationTargetKinds.User, Value = "u-b" })).Recipients);
        var roleHolders = (await service.ResolveTargetAsync(shared, new EscalationTargetDefinition { Kind = EscalationTargetKinds.Role, Value = HeimdallRoles.Technician })).Recipients;
        Assert.Equal(new[] { "u-a" }, roleHolders.Select(r => r.Id));

        // The platform scope resolves them.
        await using var platform = factory.CreateDbContext();
        Assert.Single((await new TicketEscalationService(platform).ResolveTargetAsync(shared,
            new EscalationTargetDefinition { Kind = EscalationTargetKinds.PersonnelGroup, Value = foreignGroup.Id.ToString() })).Recipients);
    }
}
