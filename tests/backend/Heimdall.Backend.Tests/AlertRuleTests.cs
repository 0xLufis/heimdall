using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Alerts;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Stored alert rules: metric thresholds evaluated on ingestion, staleness and open tickets by the
/// sweep, persisted alerts with cooldown, SignalR AlertRaised to the station's organization.
/// </summary>
public class AlertRuleTests
{
    private sealed record Harness(TestDbContextFactory Factory, AlertRuleCache Rules, AlertDispatcher Dispatcher, TestHubContext Hub);

    private static Harness Build(TestDbContextFactory factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var hub = new TestHubContext();
        return new Harness(factory, new AlertRuleCache(scopes), new AlertDispatcher(scopes, NullLogger<AlertDispatcher>.Instance, hub), hub);
    }

    private static async Task<AlertRule> AddRuleAsync(TestDbContextFactory factory, AlertRule rule)
    {
        await using var db = factory.CreateDbContext();
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync();
        return rule;
    }

    [Theory]
    [InlineData(AlertComparison.GreaterThan, 5, 6, true)]
    [InlineData(AlertComparison.GreaterThan, 5, 5, false)]
    [InlineData(AlertComparison.GreaterOrEqual, 5, 5, true)]
    [InlineData(AlertComparison.LessThan, 60, 55, true)]
    [InlineData(AlertComparison.LessOrEqual, 60, 61, false)]
    [InlineData(AlertComparison.Equal, 3, 3, true)]
    [InlineData(AlertComparison.NotEqual, 3, 3, false)]
    public void Matches_ComparesWithTheThreshold(AlertComparison comparison, double threshold, double value, bool expected) =>
        Assert.Equal(expected, AlertRuleLogic.Matches(new AlertRule { Comparison = comparison, Threshold = threshold }, value));

    [Fact]
    public void Validate_RequiresTheFieldsOfTheConditionType()
    {
        Assert.NotNull(AlertRuleLogic.Validate(new AlertRule { Name = "x", ConditionType = AlertConditionType.MetricThreshold }));
        Assert.Null(AlertRuleLogic.Validate(new AlertRule { Name = "x", Metric = "oee_pct", Comparison = AlertComparison.LessThan, Threshold = 60 }));
        Assert.NotNull(AlertRuleLogic.Validate(new AlertRule { Name = "x", ConditionType = AlertConditionType.TelemetryStale, StaleAfterSeconds = 1 }));
        Assert.NotNull(AlertRuleLogic.Validate(new AlertRule { Name = "x", ConditionType = AlertConditionType.OpenTickets }));
        Assert.NotNull(AlertRuleLogic.Validate(new AlertRule { Name = "x", Metric = "m", Comparison = AlertComparison.LessThan, Threshold = 1, CooldownSeconds = 1 }));
    }

    [Fact]
    public async Task IngestedTelemetry_RaisesAPersistedAlert_ToTheStationsOrganization_OncePerCooldown()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var harness = Build(factory);
        var rule = await AddRuleAsync(factory, new AlertRule
        {
            Name = "Vibration high",
            OrganizationId = "org-a",
            Metric = "vibration_mms",
            Comparison = AlertComparison.GreaterThan,
            Threshold = 1.5,
            Severity = AlertSeverity.Critical,
            CooldownSeconds = 600
        });
        // Another organization's rule never applies to org-a's station.
        await AddRuleAsync(factory, new AlertRule { Name = "Other tenant", OrganizationId = "org-b", Metric = "vibration_mms", Comparison = AlertComparison.GreaterThan, Threshold = 0 });
        var evaluator = new AlertEvaluator(harness.Rules, harness.Dispatcher, NullLogger<AlertEvaluator>.Instance);
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new StationTelemetryAndTenantRealtimeTests.TestHostEnvironment(), new ConfigurationBuilder().Build(), harness.Hub,
            new FakeMemoryCacheService(), stationSinks: new IStationTelemetrySink[] { evaluator });

        var at = DateTimeOffset.UtcNow;
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", StationTelemetryAndTenantRealtimeTests.StationBlock(at)));

        await using (var db = factory.CreateDbContext())
        {
            var alert = await db.AlertEvents.SingleAsync();
            Assert.Equal(rule.Id, alert.RuleId);
            Assert.Equal(machine.Id, alert.MachineId);
            Assert.Equal("org-a", alert.OrganizationId);
            Assert.Equal(1.85, alert.ObservedValue);
            Assert.Equal(AlertSeverity.Critical, alert.Severity);
        }
        var broadcast = Assert.Single(harness.Hub.TestClients.TestClient.Alerts);
        Assert.Equal("Critical", broadcast.Severity);
        Assert.Equal(machine.Id.ToString(), broadcast.StationId);
        Assert.Contains($"Groups:org:org-a,{MaintenanceHubGroups.PlatformAdminGroup}", harness.Hub.TestClients.Audiences);

        // Inside the cooldown nothing new, also for a fresh dispatcher (restart / another instance).
        var sample = new StationTelemetrySample(machine.Id, "org-a", new[] { ("vibration_mms", 2.5) }, at.AddMinutes(5), new StationTelemetrySnapshot());
        await evaluator.OnSampleAsync(sample);
        var restarted = Build(factory);
        await new AlertEvaluator(restarted.Rules, restarted.Dispatcher, NullLogger<AlertEvaluator>.Instance).OnSampleAsync(sample);
        // After the cooldown it fires again.
        await evaluator.OnSampleAsync(sample with { SampledAt = at.AddMinutes(11) });
        await using var check = factory.CreateDbContext();
        Assert.Equal(2, await check.AlertEvents.CountAsync());
    }

    [Fact]
    public async Task FailedSave_GivesTheCooldownSlotBack_SoTheNextMatchRaisesTheAlert()
    {
        var failing = new FailingSaveInterceptor { Fail = true };
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(failing).Options);
        var harness = Build(factory);
        var rule = new AlertRule { Id = Guid.NewGuid(), Name = "Vibration high", Metric = "vibration_mms", Comparison = AlertComparison.GreaterThan, Threshold = 1, CooldownSeconds = 86400 };
        var at = DateTimeOffset.UtcNow;
        var candidate = new AlertCandidate(rule, Guid.NewGuid(), "org-a", "high", 2, 1, at);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Dispatcher.RaiseAsync(candidate));

        // The database is back a few seconds later: the next matching sample is stored, not suppressed for a day.
        failing.Fail = false;
        Assert.NotNull(await harness.Dispatcher.RaiseAsync(candidate with { At = at.AddSeconds(5) }));
        await using var check = factory.CreateDbContext();
        Assert.Equal(1, await check.AlertEvents.CountAsync());
    }

    private sealed class FailingSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Fail ? throw new InvalidOperationException("database unavailable") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [Fact]
    public async Task Sweep_RaisesStaleAndOpenTicketAlerts()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var harness = Build(factory);
        await AddRuleAsync(factory, new AlertRule { Name = "Silent", OrganizationId = "org-a", ConditionType = AlertConditionType.TelemetryStale, StaleAfterSeconds = 120 });
        await AddRuleAsync(factory, new AlertRule { Name = "Backlog", ConditionType = AlertConditionType.OpenTickets, OpenTicketThreshold = 2, TicketPriority = "High" });
        await using (var db = factory.CreateDbContext())
        {
            db.MaintenanceTickets.AddRange(
                new MaintenanceTicket { Title = "a", MachineId = machine.Id, Priority = "High", Status = "Open", OrganizationId = "org-a" },
                new MaintenanceTicket { Title = "b", MachineId = machine.Id, Priority = "High", Status = "InProgress", OrganizationId = "org-a" },
                new MaintenanceTicket { Title = "c", MachineId = machine.Id, Priority = "High", Status = "Closed", OrganizationId = "org-a" });
            await db.SaveChangesAsync();
        }
        var freshness = new StationFreshnessTracker();
        freshness.RecordArrival(machine.Id, DateTimeOffset.UtcNow.AddMinutes(-10));
        var sweep = new AlertSweepService(ScopeFactory(factory),
            harness.Rules, harness.Dispatcher, NullLogger<AlertSweepService>.Instance, new FakeMemoryCacheService(), freshness);

        Assert.Equal(2, await sweep.SweepAsync());
        Assert.Equal(0, await sweep.SweepAsync()); // cooldown
        await using var check = factory.CreateDbContext();
        Assert.Equal(new[] { AlertConditionType.TelemetryStale, AlertConditionType.OpenTickets },
            (await check.AlertEvents.Select(a => a.ConditionType).ToListAsync()).OrderBy(c => c).ToArray());
    }

    private static IServiceScopeFactory ScopeFactory(TestDbContextFactory factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task Controller_ScopesRulesToTheCallersOrganization()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"alert-ctl-{Guid.NewGuid():N}").Options;
        var factory = new TestDbContextFactory(options);
        var cache = Build(factory).Rules;
        AlertRuleController Controller(string? org, string role) =>
            new AlertRuleController(new AppDbContext(options) { CurrentOrganizationId = role == HeimdallRoles.SystemAdmin ? null : org },
                cache, MachineGroupWriteScopeTests.BuildAuthorization()).As(TestSupport.Caller(org, "u-" + role, role));

        var dto = new AlertRuleWriteDto { Name = "OEE low", Metric = "oee_pct", Comparison = AlertComparison.LessThan, Threshold = 60, OrganizationId = "org-b" };
        var created = Assert.IsType<AlertRule>(Assert.IsType<CreatedAtActionResult>((await Controller("org-a", HeimdallRoles.Engineer).Create(dto, default)).Result).Value);
        Assert.Equal("org-a", created.OrganizationId); // a member cannot create for another organization

        Assert.IsType<BadRequestObjectResult>((await Controller("org-a", HeimdallRoles.Engineer).Create(new AlertRuleWriteDto { Name = "broken" }, default)).Result);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await Controller(null, HeimdallRoles.Engineer).Create(dto, default)).Result).StatusCode);

        var global = Assert.IsType<AlertRule>(Assert.IsType<CreatedAtActionResult>((await Controller(null, HeimdallRoles.SystemAdmin).Create(new AlertRuleWriteDto { Name = "OEE low", Metric = "oee_pct", Comparison = AlertComparison.LessThan, Threshold = 60, OrganizationId = "org-b" }, default)).Result).Value);
        Assert.Equal("org-b", global.OrganizationId);
        var everyOrg = Assert.IsType<AlertRule>(Assert.IsType<CreatedAtActionResult>((await Controller(null, HeimdallRoles.SystemAdmin)
            .Create(new AlertRuleWriteDto { Name = "Fleet", ConditionType = AlertConditionType.OpenTickets, OpenTicketThreshold = 5, OrganizationId = "" }, default)).Result).Value);
        Assert.Null(everyOrg.OrganizationId);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller("org-a", HeimdallRoles.Engineer).Delete(everyOrg.Id, default)).StatusCode);

        var visibleToA = Assert.IsType<List<AlertRule>>(Assert.IsType<OkObjectResult>((await Controller("org-a", HeimdallRoles.Engineer).List(default)).Result).Value);
        Assert.Equal(new[] { "Fleet", "OEE low" }, visibleToA.Select(r => r.Name).OrderBy(n => n));
    }

    [Fact]
    public async Task ListAlerts_FiltersByRuleBeforeTheLimit()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"alert-list-{Guid.NewGuid():N}").Options;
        var factory = new TestDbContextFactory(options);
        var cache = Build(factory).Rules;
        var quiet = Guid.NewGuid();
        var noisy = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var seed = new AppDbContext(options))
        {
            // The quiet rule's two alerts are older than every alert of the noisy rule.
            for (var i = 0; i < 2; i++)
            {
                seed.AlertEvents.Add(new AlertEvent { RuleId = quiet, RuleName = "quiet", MachineId = Guid.NewGuid(), Message = "q", TriggeredAt = start.AddSeconds(i) });
            }
            for (var i = 0; i < 5; i++)
            {
                seed.AlertEvents.Add(new AlertEvent { RuleId = noisy, RuleName = "noisy", MachineId = Guid.NewGuid(), Message = "n", TriggeredAt = start.AddMinutes(10 + i) });
            }
            await seed.SaveChangesAsync();
        }
        var controller = new AlertRuleController(new AppDbContext(options), cache, MachineGroupWriteScopeTests.BuildAuthorization())
            .As(TestSupport.Caller(null, "u-admin", HeimdallRoles.SystemAdmin));
        async Task<List<AlertEvent>> ListAsync(Guid? ruleId, int limit) =>
            Assert.IsType<List<AlertEvent>>(Assert.IsType<OkObjectResult>((await controller.ListAlerts(null, null, limit: limit, ruleId: ruleId)).Result).Value);

        // Unfiltered, the newest three all belong to the noisy rule: the quiet rule's alerts fall off the page.
        Assert.All(await ListAsync(null, 3), a => Assert.Equal(noisy, a.RuleId));

        var ofQuiet = await ListAsync(quiet, 3);
        Assert.Equal(2, ofQuiet.Count);
        Assert.All(ofQuiet, a => Assert.Equal(quiet, a.RuleId));
        Assert.True(ofQuiet[0].TriggeredAt > ofQuiet[1].TriggeredAt);

        Assert.Equal(3, (await ListAsync(noisy, 3)).Count);
        Assert.Empty(await ListAsync(Guid.NewGuid(), 3));
    }
}
