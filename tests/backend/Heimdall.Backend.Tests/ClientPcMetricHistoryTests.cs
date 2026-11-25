using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.ClientPcMetrics;
using Heimdall.Backend.Api.Services.TelemetryHistory;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Client PC resource history: system-info reports aggregated per client PC and minute (CPU %, memory %,
/// free disk bytes, each with its own count so an unreported value is null), written in batches, pruned by
/// retention and served by <c>GET api/v1/ClientPc/{id}/metrics</c> per minute or bucketed.
/// </summary>
public class ClientPcMetricHistoryTests
{
    private const double Gb = 1024d * 1024d * 1024d;

    private static IServiceScopeFactory Scopes(TestDbContextFactory factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static ClientPcMetricsRecorder Recorder(TestDbContextFactory factory, IConfiguration? configuration = null, TimeProvider? clock = null) =>
        new(Scopes(factory), NullLogger<ClientPcMetricsRecorder>.Instance, configuration, clock);

    private static ClientPcController Controller(AppDbContext db) =>
        new(new ControllerRepository(db), NullLogger<ClientPcController>.Instance);

    private static async Task<Guid> SeedPcAsync(TestDbContextFactory factory, string? organizationId = null)
    {
        var id = Guid.NewGuid();
        await using var db = factory.CreateDbContext();
        db.ClientPcs.Add(new ClientPc { Id = id, Name = "ipc", Hostname = "ipc-" + id.ToString("N")[..6], MacAddress = "00:00:00:00:00:09", OrganizationId = organizationId });
        await db.SaveChangesAsync();
        return id;
    }

    private static ClientPcMetricMinute Minute(Guid pc, DateTimeOffset at, double cpu, double memory, double diskBytes, int samples = 1, string? organizationId = null) => new()
    {
        ClientPcId = pc,
        BucketStart = at,
        OrganizationId = organizationId,
        SampleCount = samples,
        CpuSum = cpu * samples,
        CpuCount = samples,
        MemorySum = memory * samples,
        MemoryCount = samples,
        DiskFreeBytesSum = diskBytes * samples,
        DiskFreeCount = samples
    };

    private static ClientPcMetricsDto Body(ActionResult<ClientPcMetricsDto> result) => Assert.IsType<ClientPcMetricsDto>(result.Value);

    [Fact]
    public async Task Recorder_AggregatesPerMinute_FlushesCompletedMinutes_AndMergesLateReports()
    {
        var factory = TestSupport.NewFactory("pc-metrics");
        var pc = Guid.NewGuid();
        var minute = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-5));
        var recorder = Recorder(factory);

        recorder.Record(pc, "org-a", minute.AddSeconds(5), new ClientPcResourceSample(20, 30, 100 * Gb));
        recorder.Record(pc, "org-a", minute.AddSeconds(35), new ClientPcResourceSample(40, null, 102 * Gb));
        recorder.Record(pc, "org-a", minute.AddSeconds(40), new ClientPcResourceSample(null, null, null)); // nothing reported: not a sample
        recorder.Record(pc, "org-a", DateTimeOffset.UtcNow, new ClientPcResourceSample(90, 90, null));    // open minute: stays pending
        Assert.Equal(1, await recorder.RunOnceAsync());

        // A late report of the flushed minute adds to the stored row.
        recorder.Record(pc, "org-a", minute.AddSeconds(50), new ClientPcResourceSample(60, 50, null));
        Assert.Equal(1, await recorder.RunOnceAsync());

        await using var db = factory.CreateDbContext();
        var row = await db.ClientPcMetricMinutes.SingleAsync();
        Assert.Equal((minute, "org-a", 3), (row.BucketStart, row.OrganizationId, row.SampleCount));
        Assert.Equal((120d, 3), (row.CpuSum, row.CpuCount));
        Assert.Equal((80d, 2), (row.MemorySum, row.MemoryCount));
        Assert.Equal((202 * Gb, 2), (row.DiskFreeBytesSum, row.DiskFreeCount));
        Assert.Equal(90, Assert.Single(recorder.Pending(pc)).CpuSum);
        Assert.Empty(recorder.Pending(Guid.NewGuid()));
    }

    [PostgresFact]
    public async Task Recorder_WritesMinutesWithoutAnOrganizationOrAValue_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_pc_metrics");
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var minute = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-5));
        var recorder = Recorder(factory);
        var orgless = Guid.NewGuid();
        var owned = Guid.NewGuid();

        // An automatically registered PC has no organisation, and an agent may report no CPU value: both were raw-SQL
        // nulls EF could not type, so every flush failed and the minutes piled up in memory.
        recorder.Record(orgless, null, minute.AddSeconds(5), new ClientPcResourceSample(null, 40, 100 * Gb));
        recorder.Record(owned, "org-a", minute.AddSeconds(5), new ClientPcResourceSample(20, 30, null));
        Assert.Equal(2, await recorder.RunOnceAsync());
        Assert.Empty(recorder.Pending(orgless));

        // A second flush of the same minute adds up.
        recorder.Record(orgless, null, minute.AddSeconds(30), new ClientPcResourceSample(10, null, null));
        Assert.Equal(1, await recorder.RunOnceAsync());

        await using var db = factory.CreateDbContext();
        var rows = await db.ClientPcMetricMinutes.AsNoTracking().ToDictionaryAsync(r => r.ClientPcId);
        Assert.Equal((null, 2, 10d, 1, 40d, 1, 1), (rows[orgless].OrganizationId, rows[orgless].SampleCount, rows[orgless].CpuSum, rows[orgless].CpuCount,
            rows[orgless].MemorySum, rows[orgless].MemoryCount, rows[orgless].DiskFreeCount));
        Assert.Equal(("org-a", 0), (rows[owned].OrganizationId, rows[owned].DiskFreeCount));
    }

    [PostgresFact]
    public async Task Recorder_DropsAMinuteTheDatabaseRefuses_AndWritesTheOthers_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_pc_metrics_refused");
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var minute = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-5));
        var recorder = Recorder(factory);
        var (first, refused, last) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        recorder.Record(first, "org-a", minute, new ClientPcResourceSample(10, 10, null));
        recorder.Record(refused, new string('x', 200), minute, new ClientPcResourceSample(20, 20, null)); // longer than the column
        recorder.Record(last, null, minute, new ClientPcResourceSample(30, 30, null));

        Assert.Equal(2, await recorder.RunOnceAsync());
        Assert.Empty(recorder.Pending(refused)); // dropped, not retried for ever
        Assert.Equal(0, await recorder.RunOnceAsync());
        await using var db = factory.CreateDbContext();
        Assert.Equal(new[] { first, last }.OrderBy(g => g), (await db.ClientPcMetricMinutes.AsNoTracking().Select(r => r.ClientPcId).ToListAsync()).OrderBy(g => g));
    }

    [Fact]
    public async Task Recorder_DeletesMinutesOlderThanTheRetention_DefaultThirtyDays_Configurable()
    {
        var factory = TestSupport.NewFactory("pc-metrics-retention");
        var now = DateTimeOffset.UtcNow;
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcMetricMinutes.AddRange(
                Minute(Guid.NewGuid(), now.AddDays(-40), 1, 1, 1),
                Minute(Guid.NewGuid(), now.AddDays(-20), 1, 1, 1),
                Minute(Guid.NewGuid(), now.AddDays(-2), 1, 1, 1));
            await seed.SaveChangesAsync();
        }
        Assert.Equal(30, ClientPcMetricsRecorder.DefaultRetentionDays);
        await Recorder(factory).RunOnceAsync();
        await using (var db = factory.CreateDbContext()) Assert.Equal(2, await db.ClientPcMetricMinutes.CountAsync());

        var sevenDays = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [ClientPcMetricsRecorder.RetentionConfigKey] = "7" }).Build();
        await Recorder(factory, sevenDays).RunOnceAsync();
        await using (var db = factory.CreateDbContext()) Assert.Equal(1, await db.ClientPcMetricMinutes.CountAsync());
    }

    [Fact]
    public void ResourceSample_ReadsWhatTheAgentReported_AndLeavesTheRestNull()
    {
        static SystemInfoRequest Report(string? liveJson, double? freeGb)
        {
            var request = new SystemInfoRequest { Hostname = "ipc-1", MachineIdentifier = "HW-1", MacAddress = "00:00:00:00:00:01" };
            if (liveJson != null) request.Components.Add(new InventoryComponent { Name = "Live Telemetry", DataJson = liveJson });
            if (freeGb is { } gb) request.DiskInfo = new DiskInfo { TotalFreeGb = gb };
            return request;
        }
        ClientPcResourceSample Sample(string? liveJson, double? freeGb) =>
            ClientPcResourceSample.FromReport(Report(liveJson, freeGb), NullLogger.Instance);

        Assert.Equal(new ClientPcResourceSample(21.8, 35.6, 120 * Gb), Sample("{\"CpuLoad\":\"21.8%\",\"RamUsage\":\"35.6%\"}", 120));
        Assert.Equal(new ClientPcResourceSample(12.5, 44, null), Sample("{\"CpuUsagePercent\":12.5,\"RamUsagePercent\":44}", null));
        // Memory missing, CPU out of range, disk negative: null, never 0.
        Assert.Equal(new ClientPcResourceSample(null, null, null), Sample("{\"CpuUsagePercent\":250}", -1));
        Assert.True(Sample("not json", null).IsEmpty);
        Assert.True(Sample(null, null).IsEmpty);
    }

    [Fact]
    public async Task LiveUsage_PrefersTheNumbers_OverTextFormattedInTheAgentsCulture()
    {
        static SystemInfoRequest Report(string liveJson)
        {
            var request = new SystemInfoRequest { Hostname = "ipc-de", MachineIdentifier = "HW-DE", MacAddress = "02:00:00:00:15:01" };
            request.Components.Add(new InventoryComponent { Name = "Live Telemetry", DataJson = liveJson });
            return request;
        }

        // An older agent on a German or Hungarian system: the text in the machine's culture, the numbers as numbers.
        const string german = "{\"CpuLoad\":\"7,3%\",\"CpuUsagePercent\":7.3,\"RamUsage\":\"45,2%\",\"RamUsagePercent\":45.2}";
        Assert.Equal(new ClientPcResourceSample(7.3, 45.2, null), ClientPcResourceSample.FromReport(Report(german), NullLogger.Instance));
        // Text only: an invariant decimal is read; a comma decimal is no value, never 73 or 452.
        Assert.Equal(new ClientPcResourceSample(21.8, null, null),
            ClientPcResourceSample.FromReport(Report("{\"CpuLoad\":\"21.8%\",\"RamUsage\":\"45,2%\"}"), NullLogger.Instance));
        // A number sent as text in the numeric field does not fail the other value.
        Assert.Equal(new ClientPcResourceSample(12.5, 40, null),
            ClientPcResourceSample.FromReport(Report("{\"CpuUsagePercent\":\"x\",\"CpuLoad\":\"12.5%\",\"RamUsagePercent\":40}"), NullLogger.Instance));

        // The live view stored on the client PC.
        var factory = TestSupport.NewFactory("pc-live-usage-culture");
        await using (var db = factory.CreateDbContext())
        {
            var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
                new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build());
            Assert.True((await ingestion.ProcessSystemInfoAsync(Report(german))).Success);
        }
        await using (var db = factory.CreateDbContext())
        {
            var averages = (await db.ClientPcs.AsNoTracking().SingleAsync()).ResourceAverages!;
            Assert.Equal((7.3, 45.2), (averages.CpuUsageAverage, averages.RamUsageAverage));
        }
    }

    [Fact]
    public async Task Metrics_PerMinute_NullsForUnreportedValues_GapsForMissingMinutes_AndTheWindowIsHalfOpen()
    {
        var factory = TestSupport.NewFactory("pc-metrics-read");
        var pc = await SeedPcAsync(factory);
        var start = new DateTimeOffset(2026, 11, 16, 7, 50, 0, TimeSpan.Zero);
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcMetricMinutes.AddRange(
                Minute(pc, start.AddMinutes(-1), 99, 99, 1),                // before the window
                Minute(pc, start, 20, 30, 128849018880, samples: 12),
                new ClientPcMetricMinute { ClientPcId = pc, BucketStart = start.AddMinutes(1), SampleCount = 4, CpuSum = 87.2, CpuCount = 4 }, // CPU only
                                                                                                                                               // start + 2 min: no report
                Minute(pc, start.AddMinutes(3), 40, 50, 100),
                Minute(pc, start.AddMinutes(4), 99, 99, 1),                 // 'to' is exclusive
                Minute(Guid.NewGuid(), start, 77, 77, 77));                 // another client PC
            await seed.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var dto = Body(await Controller(db).GetMetrics(pc, db, start, start.AddMinutes(4), "minute"));

        Assert.Equal((pc, start.UtcDateTime, start.AddMinutes(4).UtcDateTime, 60), (dto.ControllerId, dto.From, dto.To, dto.ResolutionSeconds));
        Assert.Equal(new[] { start.UtcDateTime, start.AddMinutes(1).UtcDateTime, start.AddMinutes(3).UtcDateTime }, dto.Points.Select(p => p.T));
        Assert.All(dto.Points, p => Assert.Equal(DateTimeKind.Utc, p.T.Kind));
        Assert.Equal((20d, 30d, 128849018880L, 12), (dto.Points[0].CpuPercent, dto.Points[0].MemoryPercent, dto.Points[0].DiskFreeBytes, dto.Points[0].Samples));
        Assert.Equal(21.8, dto.Points[1].CpuPercent);
        Assert.Null(dto.Points[1].MemoryPercent);
        Assert.Null(dto.Points[1].DiskFreeBytes);
        Assert.Equal(4, dto.Points[1].Samples);
    }

    [Fact]
    public async Task Metrics_Auto_BucketsLongWindowsToAtMost500Points_WeightedByReports()
    {
        var factory = TestSupport.NewFactory("pc-metrics-buckets");
        var pc = await SeedPcAsync(factory);
        var to = new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero);
        var from = to.AddHours(-24);
        await using (var seed = factory.CreateDbContext())
        {
            // One row per minute for 24 h; the first five-minute bucket is uneven on purpose.
            for (var i = 0; i < 24 * 60; i++) seed.ClientPcMetricMinutes.Add(Minute(pc, from.AddMinutes(i), i < 5 ? 0 : 10, 50, 1000));
            await seed.SaveChangesAsync();
        }
        await using (var edit = factory.CreateDbContext())
        {
            var first = await edit.ClientPcMetricMinutes.SingleAsync(m => m.ClientPcId == pc && m.BucketStart == from);
            (first.SampleCount, first.CpuSum, first.CpuCount) = (6, 6 * 70, 6); // 6 reports at 70 %, 4 minutes with 1 report at 0 %
            var memoryless = await edit.ClientPcMetricMinutes.SingleAsync(m => m.ClientPcId == pc && m.BucketStart == from.AddMinutes(1));
            (memoryless.MemorySum, memoryless.MemoryCount) = (0, 0);
            edit.ClientPcMetricMinutes.RemoveRange(edit.ClientPcMetricMinutes.Where(m => m.ClientPcId == pc && m.BucketStart >= from.AddMinutes(10) && m.BucketStart < from.AddMinutes(15)));
            await edit.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var controller = Controller(db);
        var auto = Body(await controller.GetMetrics(pc, db, from, to)); // resolution defaults to auto
        Assert.Equal(300, auto.ResolutionSeconds);
        Assert.Equal(287, auto.Points.Count); // 288 buckets, one without any report
        Assert.True(auto.Points.Count <= ClientPcController.MetricsMaxAutoPoints);
        Assert.Equal(from.UtcDateTime, auto.Points[0].T);
        Assert.Equal(42, auto.Points[0].CpuPercent);     // (6 * 70 + 4 * 0) / 10 reports, not the mean of minute means
        Assert.Equal(50, auto.Points[0].MemoryPercent);  // over the four minutes that reported memory
        Assert.Equal(10, auto.Points[0].Samples);
        Assert.Equal(from.AddMinutes(5).UtcDateTime, auto.Points[1].T);
        Assert.Equal(from.AddMinutes(15).UtcDateTime, auto.Points[2].T); // the empty bucket is a gap
        Assert.Equal(1000, auto.Points[2].DiskFreeBytes);

        var minute = Body(await controller.GetMetrics(pc, db, from, to, "MINUTE"));
        Assert.Equal((60, 1435), (minute.ResolutionSeconds, minute.Points.Count));

        // A minute request over more than seven days is bucketed like auto; 30 days: hourly would be 720 points, so 6 h.
        // (A retention longer than these fixed past windows, so only the window rules apply.)
        var month = Body(await controller.GetMetrics(pc, db, to.AddDays(-30), to, "minute", configuration: Retention(1000)));
        Assert.Equal(21600, month.ResolutionSeconds);
        Assert.Equal(5, month.Points.Count); // 08:00 to 08:00 touches five six-hour buckets (aligned to the epoch)
        // More than 90 days is cut to the last 90.
        Assert.Equal(to.AddDays(-90).UtcDateTime, Body(await controller.GetMetrics(pc, db, to.AddDays(-400), to, configuration: Retention(1000))).From);
    }

    private static Microsoft.Extensions.Configuration.IConfiguration Retention(int days) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ClientPcMetricsRecorder.RetentionConfigKey] = days.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            .Build();

    [Fact]
    public async Task Metrics_AWindowLongerThanTheRetention_StartsWhereTheHistoryStarts_AndSaysHowLongItIsKept()
    {
        var factory = TestSupport.NewFactory("pc-metrics-retention");
        var pc = await SeedPcAsync(factory);
        await using var db = factory.CreateDbContext();
        var now = DateTimeOffset.UtcNow;

        // Three days kept, seven asked: the purged four days must not look like minutes without a report.
        var week = Body(await Controller(db).GetMetrics(pc, db, now.AddDays(-7), now, configuration: Retention(3)));
        Assert.Equal(3, week.RetentionDays);
        Assert.InRange(week.From, now.AddDays(-3).AddMinutes(-1).UtcDateTime, now.AddDays(-3).AddMinutes(1).UtcDateTime); // was now - 7 d

        // The default retention (30 days) leaves a week's window as asked.
        var unchanged = Body(await Controller(db).GetMetrics(pc, db, now.AddDays(-7), now));
        Assert.Equal(ClientPcMetricsRecorder.DefaultRetentionDays, unchanged.RetentionDays);
        Assert.Equal(now.AddDays(-7).UtcDateTime, unchanged.From);
    }

    [Fact]
    public async Task Metrics_DefaultWindowIsTheLast24Hours_AndIncludesMinutesNotYetWritten()
    {
        var factory = TestSupport.NewFactory("pc-metrics-pending");
        var pc = await SeedPcAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var stored = TelemetryHistoryRecorder.MinuteOf(now.AddMinutes(-10));
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcMetricMinutes.AddRange(Minute(pc, stored, 10, 10, 10), Minute(pc, now.AddHours(-30), 5, 5, 5));
            await seed.SaveChangesAsync();
        }
        var recorder = Recorder(factory);
        recorder.Record(pc, null, stored.AddSeconds(30), new ClientPcResourceSample(30, null, null)); // late report of a stored minute
        recorder.Record(pc, null, now.AddSeconds(-1), new ClientPcResourceSample(55, 66, 77));          // the open minute

        await using var db = factory.CreateDbContext();
        var dto = Body(await Controller(db).GetMetrics(pc, db, resolution: "minute", pending: recorder));
        Assert.InRange((dto.To - dto.From).TotalHours, 23.99, 24.01);
        Assert.Equal(2, dto.Points.Count);
        Assert.Equal((20d, 2), (dto.Points[0].CpuPercent, dto.Points[0].Samples)); // stored 10 % merged with the pending 30 %
        Assert.Equal((55d, 66d, 77L), (dto.Points[1].CpuPercent, dto.Points[1].MemoryPercent, dto.Points[1].DiskFreeBytes));
    }

    [Fact]
    public async Task Metrics_RejectBadInput_AndFollowTheClientPcsOrganizationScope()
    {
        var factory = TestSupport.NewFactory("pc-metrics-scope");
        var pcA = await SeedPcAsync(factory, "org-a");
        var pcB = await SeedPcAsync(factory, "org-b");
        var at = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-3));
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcMetricMinutes.AddRange(Minute(pcA, at, 1, 1, 1, organizationId: "org-a"), Minute(pcB, at, 2, 2, 2, organizationId: "org-b"));
            await seed.SaveChangesAsync();
        }

        // The request scope TenantScopeMiddleware sets for a member of org-a.
        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = "org-a";
        var controller = Controller(db);
        Assert.Single(Body(await controller.GetMetrics(pcA, db)).Points);
        Assert.IsType<NotFoundResult>((await controller.GetMetrics(pcB, db)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetMetrics(Guid.NewGuid(), db)).Result);
        // The same answer GET ClientPc/{id} gives.
        Assert.IsType<NotFoundResult>((await controller.GetClientPc(pcB)).Result);

        Assert.IsType<BadRequestObjectResult>((await controller.GetMetrics(pcA, db, resolution: "hour")).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.GetMetrics(pcA, db, at, at)).Result);

        // Platform administrators (no scope) read any organization's client PC.
        await using var platform = factory.CreateDbContext();
        Assert.Single(Body(await Controller(platform).GetMetrics(pcB, platform)).Points);
    }

    [PostgresFact]
    public async Task Recorder_UpsertMergesOnPostgres_AndTheEndpointReadsIt()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_pc_metrics");
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var pc = await SeedPcAsync(factory, "org-a");
        var minute = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-5));

        var first = Recorder(factory);
        first.Record(pc, "org-a", minute.AddSeconds(5), new ClientPcResourceSample(20, 30, 100 * Gb));
        first.Record(pc, "org-a", minute.AddSeconds(65), new ClientPcResourceSample(50, null, null));
        Assert.Equal(2, await first.RunOnceAsync());
        // A second backend instance (or a late report) adds to the same row instead of replacing it.
        var second = Recorder(factory);
        second.Record(pc, "org-a", minute.AddSeconds(30), new ClientPcResourceSample(40, 50, 104 * Gb));
        Assert.Equal(1, await second.RunOnceAsync());

        await using var db = factory.CreateDbContext();
        Assert.Equal(2, await db.ClientPcMetricMinutes.CountAsync());
        var dto = Body(await Controller(db).GetMetrics(pc, db, minute, minute.AddMinutes(2), "minute"));
        Assert.Equal((30d, 40d, (long)(102 * Gb), 2), (dto.Points[0].CpuPercent, dto.Points[0].MemoryPercent, dto.Points[0].DiskFreeBytes, dto.Points[0].Samples));
        Assert.Equal(50, dto.Points[1].CpuPercent);
        Assert.Null(dto.Points[1].MemoryPercent);
        Assert.Null(dto.Points[1].DiskFreeBytes);

        // Retention on PostgreSQL (ExecuteDelete).
        db.ClientPcMetricMinutes.Add(Minute(pc, DateTimeOffset.UtcNow.AddDays(-45), 1, 1, 1));
        await db.SaveChangesAsync();
        await Recorder(factory).RunOnceAsync();
        Assert.Equal(2, await db.ClientPcMetricMinutes.CountAsync());
    }
}

/// <summary>The metrics endpoint through the real pipeline: fed by ingestion, JSON shape of the contract, any signed-in role.</summary>
public sealed class ClientPcMetricEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public ClientPcMetricEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (db.AuthSessions.Any(s => s.Token == "pc-metrics-tok-technician")) return;
        db.AuthUsers.Add(new AuthUser { Id = "usr-pc-metrics-tech", Name = "Metrics Technician", Email = "pc-metrics-tech@fake-factory.internal", Role = HeimdallRoles.Technician });
        db.AuthSessions.Add(new AuthSession { Id = "s-pc-metrics-tech", Token = "pc-metrics-tok-technician", UserId = "usr-pc-metrics-tech", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        db.SaveChanges();
    }

    [Fact]
    public async Task SystemInfoReports_BecomeMetricPoints_InTheContractsJsonShape()
    {
        var request = new SystemInfoRequest
        {
            Hostname = "IPC-METRICS-01",
            MachineIdentifier = "HW-METRICS-01",
            MacAddress = "00:1B:44:11:3A:C1",
            DiskInfo = new DiskInfo { TotalFreeGb = 120, OsDriveFreeGb = 60 }
        };
        request.Components.Add(new InventoryComponent { Name = "Live Telemetry", Type = "Telemetry", DataJson = "{\"CpuLoad\":\"21.8%\",\"CpuUsagePercent\":21.8}" });
        using (var scope = _factory.Services.CreateScope())
        {
            var ingestion = scope.ServiceProvider.GetRequiredService<ITelemetryIngestionService>();
            Assert.True((await ingestion.ProcessSystemInfoAsync(request)).Success);
            Assert.True((await ingestion.ProcessSystemInfoAsync(request)).Success);
        }
        Guid id;
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var stored = await db.ClientPcs.SingleAsync(p => p.MachineIdentifier == "HW-METRICS-01");
            id = stored.Id;
            // The live view keeps its shape: an unreported value is 0 there.
            Assert.Equal((21.8, 0d), (stored.ResourceAverages!.CpuUsageAverage, stored.ResourceAverages.RamUsageAverage));
        }

        var technician = _factory.CreateClient();
        technician.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "pc-metrics-tok-technician");
        var body = await technician.GetFromJsonAsync<JsonElement>($"/api/v1/ClientPc/{id}/metrics?resolution=minute");

        Assert.Equal(id, body.GetProperty("controllerId").GetGuid());
        Assert.Equal(60, body.GetProperty("resolutionSeconds").GetInt32());
        Assert.EndsWith("Z", body.GetProperty("from").GetString());
        Assert.EndsWith("Z", body.GetProperty("to").GetString());
        // Two reports a moment apart: one minute, or two when the minute turned between them.
        var points = body.GetProperty("points").EnumerateArray().ToList();
        Assert.InRange(points.Count, 1, 2);
        Assert.Equal(2, points.Sum(p => p.GetProperty("samples").GetInt32()));
        var point = points[0];
        Assert.EndsWith(":00Z", point.GetProperty("t").GetString());
        Assert.Equal(21.8, point.GetProperty("cpuPercent").GetDouble());
        Assert.Equal(JsonValueKind.Null, point.GetProperty("memoryPercent").ValueKind); // not reported: null, not 0
        Assert.Equal(128849018880L, point.GetProperty("diskFreeBytes").GetInt64());

        Assert.Equal(HttpStatusCode.BadRequest, (await technician.GetAsync($"/api/v1/ClientPc/{id}/metrics?resolution=weekly")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await technician.GetAsync($"/api/v1/ClientPc/{Guid.NewGuid()}/metrics")).StatusCode);
        // A day's window: five-minute buckets, the requested start, and how long history is kept.
        var dayEnd = DateTimeOffset.UtcNow.Date.AddDays(1);
        string Iso(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var window = await technician.GetFromJsonAsync<JsonElement>($"/api/v1/ClientPc/{id}/metrics?from={Iso(dayEnd.AddDays(-1))}&to={Iso(dayEnd)}");
        Assert.Equal(Iso(dayEnd.AddDays(-1)), window.GetProperty("from").GetString());
        Assert.Equal(300, window.GetProperty("resolutionSeconds").GetInt32());
        Assert.Equal(30, window.GetProperty("retentionDays").GetInt32());
        // A window older than the kept history: nothing of it is kept, so it starts where it ends.
        var purged = await technician.GetFromJsonAsync<JsonElement>($"/api/v1/ClientPc/{id}/metrics?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z");
        Assert.Equal("2026-01-02T00:00:00Z", purged.GetProperty("from").GetString());
        Assert.Equal(0, purged.GetProperty("points").GetArrayLength());
    }
}
