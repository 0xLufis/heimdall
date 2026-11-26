using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Time;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Owner decision 2026-11-16: time zones are per organisation, UTC by default. The zone is validated IANA,
/// stored in <c>organization_settings</c>, exposed on the organisation API and used for day buckets.
/// </summary>
public class OrganizationTimeZoneTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    [Theory]
    [InlineData("UTC", "UTC")]
    [InlineData("utc", "UTC")]
    [InlineData(" Europe/Berlin ", "Europe/Berlin")]
    [InlineData("America/New_York", "America/New_York")]
    [InlineData("Asia/Kolkata", "Asia/Kolkata")]
    public void Normalize_AcceptsIanaIds(string given, string expected) => Assert.Equal(expected, OrganizationTimeZones.Normalize(given));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Nowhere/City")]
    [InlineData("W. Europe Standard Time")] // a Windows id: refused, the stored id must mean the same on every host
    [InlineData("+02:00")]
    [InlineData("Europe/Berlin; drop table")]
    public void Normalize_RefusesEverythingElse(string? given) => Assert.Null(OrganizationTimeZones.Normalize(given));

    [Fact]
    public void StartOfDay_FollowsDaylightSaving_23And25HourDays()
    {
        // 2026-03-29: clocks go from 02:00 to 03:00 in Berlin (23 hours). 2026-10-25: 03:00 back to 02:00 (25 hours).
        var spring = new DateOnly(2026, 3, 29);
        Assert.Equal(new DateTimeOffset(2026, 3, 28, 23, 0, 0, TimeSpan.Zero), OrganizationTimeZones.StartOfDay(spring, Berlin));
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 22, 0, 0, TimeSpan.Zero), OrganizationTimeZones.StartOfDay(spring.AddDays(1), Berlin));
        Assert.Equal(TimeSpan.FromHours(23), OrganizationTimeZones.StartOfDay(spring.AddDays(1), Berlin) - OrganizationTimeZones.StartOfDay(spring, Berlin));

        var autumn = new DateOnly(2026, 10, 25);
        Assert.Equal(new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero), OrganizationTimeZones.StartOfDay(autumn, Berlin));
        Assert.Equal(TimeSpan.FromHours(25), OrganizationTimeZones.StartOfDay(autumn.AddDays(1), Berlin) - OrganizationTimeZones.StartOfDay(autumn, Berlin));

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero), OrganizationTimeZones.StartOfDay(spring, TimeZoneInfo.Utc));
    }

    [Fact]
    public void StartOfDay_WhereMidnightDoesNotExist_IsTheFirstInstantAfterTheGap()
    {
        // Cuba switches at 00:00 local: 2026-03-08 00:00 CST (UTC-5) does not exist, the day begins at 01:00 CDT.
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("America/Havana", out var havana)) return;
        var day = new DateOnly(2026, 3, 8);
        if (!havana.IsInvalidTime(day.ToDateTime(TimeOnly.MinValue))) return; // tz data without this rule
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero), OrganizationTimeZones.StartOfDay(day, havana));
    }

    [Fact]
    public void LastDays_AreContiguousLocalDays_AcrossTheChange()
    {
        // 00:30 local on the Monday after the autumn change.
        var now = new DateTimeOffset(2026, 10, 25, 23, 30, 0, TimeSpan.Zero);
        var days = OrganizationTimeZones.LastDays(now, Berlin, 3);
        Assert.Equal(new[] { "2026-10-24", "2026-10-25", "2026-10-26" }, days.Select(d => d.Key));
        Assert.Equal(days[0].End, days[1].Start);
        Assert.Equal(days[1].End, days[2].Start);
        Assert.Equal(TimeSpan.FromHours(25), days[1].End - days[1].Start);
        Assert.True(days[2].Contains(now));
        // 23:30 UTC on the 24th is 01:30 local on the 25th; in UTC it is still the 24th.
        var instant = new DateTimeOffset(2026, 10, 24, 23, 30, 0, TimeSpan.Zero);
        Assert.True(days[1].Contains(instant));
        Assert.Equal(new DateOnly(2026, 10, 24), OrganizationTimeZones.LocalDay(instant, TimeZoneInfo.Utc));
    }

    // ------------------------------------------------------------------ API

    private static async Task<AppDbContext> SeedAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"OrgTz_{Guid.NewGuid():N}").Options);
        db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "Line A" }, new AuthOrganization { Id = "org-b", Name = "Line B" });
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-mgr", Name = "Manager A", Email = "m@factory.test", Role = HeimdallRoles.Manager },
            new AuthUser { Id = "u-tech", Name = "Tech A", Email = "t@factory.test", Role = HeimdallRoles.Technician });
        db.AuthMembers.AddRange(
            new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-mgr" },
            new AuthMember { Id = "m2", OrganizationId = "org-a", UserId = "u-tech" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return db;
    }

    private static OrganizationController Controller(AppDbContext db, string role, string userId, string? organizationId = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddPlantScopePolicies());
        var authorization = services.BuildServiceProvider().GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        return new OrganizationController(db, authorization).As(TestSupport.Caller(organizationId, userId, role));
    }

    [Fact]
    public async Task Settings_DefaultToUtc_AndAreListedInTheDirectory()
    {
        await using var db = await SeedAsync();
        var controller = Controller(db, HeimdallRoles.Technician, "u-tech", "org-a");

        var settings = Assert.IsType<OrganizationSettingsDto>(Assert.IsType<OkObjectResult>((await controller.GetSettings("org-a", default)).Result).Value);
        Assert.Equal("UTC", settings.TimeZone);
        Assert.True(settings.IsDefault);
        Assert.Equal(0, settings.UtcOffsetMinutes);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.GetOrganizations()).Value));
        var listed = Assert.Single(json.RootElement.GetProperty("organizations").EnumerateArray());
        Assert.Equal("UTC", listed.GetProperty("timeZone").GetString());

        // Not a member of org-b, and it does not exist for "nope".
        Assert.IsType<ForbidResult>((await controller.GetSettings("org-b", default)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetSettings("nope", default)).Result);
    }

    [Fact]
    public async Task Update_ValidatesTheZone_ScopesToMembers_AndAudits()
    {
        await using var db = await SeedAsync();
        var manager = Controller(db, HeimdallRoles.Manager, "u-mgr", "org-a");

        Assert.IsType<BadRequestObjectResult>((await manager.UpdateSettings("org-a", new OrganizationSettingsUpdate { TimeZone = "Mars/Olympus" }, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await manager.UpdateSettings("org-a", new OrganizationSettingsUpdate { TimeZone = null }, default)).Result);
        Assert.IsType<ForbidResult>((await manager.UpdateSettings("org-b", new OrganizationSettingsUpdate { TimeZone = "Europe/Berlin" }, default)).Result);
        Assert.IsType<NotFoundResult>((await manager.UpdateSettings("nope", new OrganizationSettingsUpdate { TimeZone = "Europe/Berlin" }, default)).Result);
        Assert.Empty(db.OrganizationSettings);

        var saved = Assert.IsType<OrganizationSettingsDto>(Assert.IsType<OkObjectResult>((await manager.UpdateSettings("org-a", new OrganizationSettingsUpdate { TimeZone = " europe/berlin " }, default)).Result).Value);
        Assert.Equal("Europe/Berlin", saved.TimeZone);
        Assert.False(saved.IsDefault);
        Assert.Contains(saved.UtcOffsetMinutes, new[] { 60, 120 });
        var audit = Assert.Single(db.AuditLogs.Where(a => a.Action == "OrganizationTimeZoneChanged"));
        Assert.Equal("org-a", audit.EntityId);
        Assert.Contains("Europe/Berlin", audit.NewValuesJson);

        // The plant director changes any organisation without being a member; settings of deleted organisations go.
        db.OrganizationSettings.Add(new OrganizationSettings { OrganizationId = "org-gone", TimeZone = "Asia/Tokyo" });
        await db.SaveChangesAsync();
        var director = Controller(db, HeimdallRoles.PlantDirector, "u-director");
        Assert.IsType<OkObjectResult>((await director.UpdateSettings("org-b", new OrganizationSettingsUpdate { TimeZone = "America/Chicago" }, default)).Result);
        Assert.Equal("America/Chicago", await db.GetOrganizationTimeZoneIdAsync("org-b"));
        Assert.Equal("Europe/Berlin", await db.GetOrganizationTimeZoneIdAsync("org-a"));
        Assert.Equal("UTC", await db.GetOrganizationTimeZoneIdAsync("org-gone"));
        Assert.Equal("UTC", await db.GetOrganizationTimeZoneIdAsync(null));
    }

    [Fact]
    public async Task ActiveTimeZone_IsTheCallersOrganisationZone_UtcWithoutOne()
    {
        await using var db = await SeedAsync();
        db.OrganizationSettings.Add(new OrganizationSettings { OrganizationId = "org-a", TimeZone = "Europe/Berlin" });
        await db.SaveChangesAsync();

        var inOrg = Assert.IsType<OrganizationSettingsDto>(Assert.IsType<OkObjectResult>((await Controller(db, HeimdallRoles.Technician, "u-tech", "org-a").GetActiveTimeZone(default)).Result).Value);
        Assert.Equal("Europe/Berlin", inOrg.TimeZone);
        var none = Assert.IsType<OrganizationSettingsDto>(Assert.IsType<OkObjectResult>((await Controller(db, HeimdallRoles.SystemAdmin, "u-root").GetActiveTimeZone(default)).Result).Value);
        Assert.Equal("UTC", none.TimeZone);
        Assert.Null(none.OrganizationId);
    }

    // ------------------------------------------------------------------ escalation overview

    [Fact]
    public async Task EscalationOverview_BucketsByTheOrganisationsDays_AcrossADstChange_AndNamesTheZone()
    {
        await using var db = await SeedAsync();
        db.OrganizationSettings.Add(new OrganizationSettings { OrganizationId = "org-a", TimeZone = "Europe/Berlin" });
        var ticket = new MaintenanceTicket { Id = Guid.NewGuid(), Title = "Jam", OrganizationId = "org-a", Status = "Open", CreatedAt = new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero) };
        db.MaintenanceTickets.Add(ticket);
        // 22:30 UTC on Saturday 24 October is 00:30 local on Sunday the 25th (still UTC+2); the 25th has 25 hours,
        // so 22:30 UTC on the 25th is 23:30 local on the same day, and 23:30 UTC is already Monday.
        foreach (var (at, level) in new[]
                 {
                     (new DateTimeOffset(2026, 10, 24, 22, 30, 0, TimeSpan.Zero), 1),
                     (new DateTimeOffset(2026, 10, 25, 22, 30, 0, TimeSpan.Zero), 2),
                     (new DateTimeOffset(2026, 10, 25, 23, 30, 0, TimeSpan.Zero), 3)
                 })
        {
            db.TicketEscalationEvents.Add(new TicketEscalationEvent
            {
                TicketId = ticket.Id,
                OrganizationId = "org-a",
                Action = TicketEscalationActions.Escalated,
                Source = TicketEscalationSources.Manual,
                Level = level,
                OccurredAt = at
            });
        }
        await db.SaveChangesAsync();

        var clock = new ManualClock(new DateTimeOffset(2026, 10, 26, 9, 0, 0, TimeSpan.Zero));
        var service = new TicketEscalationService(db, clock);

        var local = await service.GetOverviewAsync("org-a", 3);
        Assert.Equal("Europe/Berlin", local.TimeZone);
        Assert.Equal(new[] { "2026-10-24", "2026-10-25", "2026-10-26" }, local.Timeline.Select(d => d.Date));
        Assert.Equal(new[] { 0, 2, 1 }, local.Timeline.Select(d => d.Manual));
        Assert.Equal(TimeSpan.FromHours(25), local.Timeline[1].End - local.Timeline[1].Start);

        // The platform view has no organisation: UTC days.
        var utc = await service.GetOverviewAsync(TicketEscalationService.PlatformKey, 3);
        Assert.Equal("UTC", utc.TimeZone);
        Assert.Equal(new[] { 1, 2, 0 }, utc.Timeline.Select(d => d.Manual));
    }

    /// <summary>Review r9 C-9: the member list of an organisation does not carry co-members' permission grants or ban state.</summary>
    [Fact]
    public async Task OrganizationDetail_DoesNotExposeCoMembersPermissions()
    {
        await using var db = await SeedAsync();
        var mate = await db.AuthUsers.SingleAsync(u => u.Id == "u-tech");
        mate.Permissions = "organizations.manage";
        mate.Banned = true;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await Controller(db, HeimdallRoles.Technician, "u-tech", "org-a").GetOrganization("org-a");
        var json = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Contains("u-tech", json);
        Assert.DoesNotContain("organizations.manage", json);
        Assert.DoesNotContain("anned", json);
        Assert.DoesNotContain("ermissions", json);
    }
}
