using System.Security.Claims;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Tests;

/// <summary>Shared builders for controller-level tests (in-memory database, signed-in callers).</summary>
internal static class TestSupport
{
    /// <summary>A factory over a fresh, uniquely named in-memory database.</summary>
    public static TestDbContextFactory NewFactory(string prefix = "test") =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"{prefix}_{Guid.NewGuid():N}").Options);

    /// <summary>An authenticated caller holding <paramref name="roles"/>, optionally with an active organization.</summary>
    public static ClaimsPrincipal Caller(string? organizationId, string userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Name, userId) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        if (organizationId != null) claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, organizationId));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    /// <summary>Puts <paramref name="user"/> on <paramref name="controller"/>'s request and returns the controller.</summary>
    public static T As<T>(this T controller, ClaimsPrincipal user) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return controller;
    }

    /// <summary>A platform administrator (system_admin) without an active organization.</summary>
    public static ClaimsPrincipal PlatformAdmin(string userId = "u-platform") => Caller(null, userId, HeimdallRoles.SystemAdmin);
}

/// <summary>A <see cref="TimeProvider"/> whose clock only moves when the test advances it.</summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now;

    public ManualClock(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
