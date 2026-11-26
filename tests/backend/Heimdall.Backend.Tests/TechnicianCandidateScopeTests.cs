using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Technician candidates of <c>api/v1/Technician</c> (review r9 C-5).</summary>
public class TechnicianCandidateScopeTests
{
    /// <summary>C-5: a tenant's candidates are its own members, whatever <c>organizationId</c> asks for.</summary>
    [Fact]
    public async Task Candidates_AreTheCallersOrganisationMembers()
    {
        var factory = await AbsenceScopeTests.SeedAsync();
        var tech = AbsenceScopeTests.Controller(factory, "u-tech", HeimdallRoles.Technician);

        foreach (var requested in new string?[] { null, "org-b" })
        {
            var listed = Assert.IsAssignableFrom<IEnumerable<TechnicianCandidateDto>>(Assert.IsType<OkObjectResult>((await tech.GetCandidates(null, null, default, requested)).Result).Value);
            Assert.Equal(new[] { "u-shift", "u-tech", "u-tech2" }, listed.Select(c => c.Id).OrderBy(id => id));
        }

        var orphan = AbsenceScopeTests.Controller(factory, "u-x", HeimdallRoles.Technician, TenantScopeMiddleware.NoOrganizationSentinel);
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<TechnicianCandidateDto>>(Assert.IsType<OkObjectResult>((await orphan.GetCandidates(null, null, default)).Result).Value));
    }
}
