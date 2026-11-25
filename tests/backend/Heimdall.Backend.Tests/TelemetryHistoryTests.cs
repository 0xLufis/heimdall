using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.TelemetryHistory;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Station telemetry history: per-minute aggregates written in batches, merged across flushes and
/// instances, served to the trend endpoint and used for runtime-based MTBF.
/// </summary>
public class TelemetryHistoryTests
{
    private static IServiceScopeFactory Scopes(TestDbContextFactory factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static StationTelemetrySample Sample(Guid machine, DateTimeOffset at, params (string, double)[] metrics) =>
        new(machine, "org-a", metrics, at, new StationTelemetrySnapshot());

    [Fact]
    public async Task Recorder_AggregatesPerMinute_FlushesCompletedMinutes_AndMergesLateSamples()
    {
        var factory = TestSupport.NewFactory("history");
        var minute = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-5));
        var machine = Guid.NewGuid();
        var recorder = new TelemetryHistoryRecorder(Scopes(factory), NullLogger<TelemetryHistoryRecorder>.Instance);

        await recorder.OnSampleAsync(Sample(machine, minute.AddSeconds(5), ("temperature_c", 40), ("oee_pct", 80)));
        await recorder.OnSampleAsync(Sample(machine, minute.AddSeconds(25), ("temperature_c", 44)));
        await recorder.OnSampleAsync(Sample(machine, DateTimeOffset.UtcNow, ("temperature_c", 50))); // open minute: stays pending
        Assert.Equal(2, await recorder.RunOnceAsync());

        // A late sample of the flushed minute is merged into the stored row.
        await recorder.OnSampleAsync(Sample(machine, minute.AddSeconds(10), ("temperature_c", 36)));
        Assert.Equal(1, await recorder.RunOnceAsync());

        await using var db = factory.CreateDbContext();
        var row = await db.StationTelemetryMinutes.SingleAsync(m => m.Metric == "temperature_c");
        Assert.Equal(minute, row.BucketStart);
        Assert.Equal(3, row.SampleCount);
        Assert.Equal(40, row.Average);
        Assert.Equal(36, row.Min);
        Assert.Equal(44, row.Max);
        Assert.Equal(44, row.Last); // the latest sample by time, not the latest to arrive

        var pending = Assert.Single(recorder.Pending(machine));
        Assert.Equal(50, pending.Last);
        var minutes = await new TelemetryHistoryReader(db, recorder).GetMinutesAsync(machine, "temperature_c", minute.AddMinutes(-1));
        Assert.Equal(2, minutes.Count); // stored + still pending
    }

    [PostgresFact]
    public async Task Recorder_WritesMinutesOfAStationWithoutAnOrganization_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_station_history");
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var minute = TelemetryHistoryRecorder.MinuteOf(DateTimeOffset.UtcNow.AddMinutes(-5));
        var shared = Guid.NewGuid();
        var recorder = new TelemetryHistoryRecorder(Scopes(factory), NullLogger<TelemetryHistoryRecorder>.Instance);

        // A platform-managed (organisation-less) station: its null organisation failed every flush.
        await recorder.OnSampleAsync(new StationTelemetrySample(shared, null, new[] { ("temperature_c", 41.5) }, minute.AddSeconds(5), new StationTelemetrySnapshot()));
        await recorder.OnSampleAsync(Sample(Guid.NewGuid(), minute.AddSeconds(5), ("temperature_c", 39.0)));
        Assert.Equal(2, await recorder.RunOnceAsync());
        Assert.Empty(recorder.Pending(shared));

        await recorder.OnSampleAsync(new StationTelemetrySample(shared, null, new[] { ("temperature_c", 43.5) }, minute.AddSeconds(20), new StationTelemetrySnapshot()));
        Assert.Equal(1, await recorder.RunOnceAsync());
        await using var db = factory.CreateDbContext();
        var row = await db.StationTelemetryMinutes.AsNoTracking().SingleAsync(m => m.MachineId == shared);
        Assert.Equal((null, 2, 42.5, 43.5), (row.OrganizationId, row.SampleCount, row.Average, row.Last));
    }

    [Fact]
    public async Task Recorder_DeletesHistoryOlderThanTheRetention()
    {
        var factory = TestSupport.NewFactory("history-retention");
        await using (var seed = factory.CreateDbContext())
        {
            seed.StationTelemetryMinutes.AddRange(
                new StationTelemetryMinute { MachineId = Guid.NewGuid(), Metric = "m", BucketStart = DateTimeOffset.UtcNow.AddDays(-40), SampleCount = 1 },
                new StationTelemetryMinute { MachineId = Guid.NewGuid(), Metric = "m", BucketStart = DateTimeOffset.UtcNow.AddDays(-2), SampleCount = 1 });
            await seed.SaveChangesAsync();
        }
        await new TelemetryHistoryRecorder(Scopes(factory), NullLogger<TelemetryHistoryRecorder>.Instance).RunOnceAsync();
        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.StationTelemetryMinutes.CountAsync());
    }

    [Fact]
    public async Task Trends_ComeFromStoredMinutes_AndFleetStationsComputeRuntimeMtbf()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"trend-{Guid.NewGuid():N}").Options;
        var machine = new Machine { Id = Guid.NewGuid(), Name = "Press 7", OrganizationId = "org-a" };
        var now = DateTimeOffset.UtcNow;
        await using (var seed = new AppDbContext(options))
        {
            for (var i = 0; i < 30; i++)
            {
                var at = TelemetryHistoryRecorder.MinuteOf(now.AddMinutes(-30 + i));
                seed.StationTelemetryMinutes.Add(new StationTelemetryMinute { MachineId = machine.Id, Metric = "vibration_mms", BucketStart = at, SampleCount = 2, Sum = 2 * (1 + i * 0.01), Min = 1, Max = 2, Last = 1, LastAt = at, OrganizationId = "org-a" });
            }
            seed.StationTelemetryMinutes.AddRange(
                new StationTelemetryMinute { MachineId = machine.Id, Metric = "machine_hours", BucketStart = TelemetryHistoryRecorder.MinuteOf(now.AddDays(-5)), SampleCount = 1, Sum = 1000, Min = 1000, Max = 1000, Last = 1000, OrganizationId = "org-a" },
                new StationTelemetryMinute { MachineId = machine.Id, Metric = "machine_hours", BucketStart = TelemetryHistoryRecorder.MinuteOf(now.AddMinutes(-2)), SampleCount = 1, Sum = 1100, Min = 1100, Max = 1100, Last = 1100, OrganizationId = "org-a" });
            await seed.SaveChangesAsync();
        }
        await using var db = new AppDbContext(options) { CurrentOrganizationId = "org-a" };
        var tickets = new FakeMaintenanceTicketRepository
        {
            Tickets =
            {
                new MaintenanceTicket { Title = "a", MachineId = machine.Id, CreatedAt = now.AddDays(-3), Status = "Resolved", ResolvedAt = now.AddDays(-3).AddHours(1) },
                new MaintenanceTicket { Title = "b", MachineId = machine.Id, CreatedAt = now.AddDays(-1), Status = "Open" }
            }
        };
        var service = new PredictiveMaintenanceService(new FakeAssetRepository { Machines = { machine } }, new FakeControllerRepository(), tickets,
            new FakeMemoryCacheService(), NullLogger<PredictiveMaintenanceService>.Instance, history: new TelemetryHistoryReader(db));

        var trend = await service.GetMachineTrendsAsync(machine.Id.ToString(), "vibration", TimeSpan.FromHours(1));
        Assert.Equal("history", trend.Source);
        Assert.Equal(60, trend.ResolutionSeconds);
        Assert.Equal(30, trend.Points.Count);
        Assert.Equal(1.0, trend.Points[0].Value);
        // The operating hours counter has history but is a ramp, not a trend: it is not offered.
        Assert.DoesNotContain(trend.AvailableMetrics, m => m.Key == "machine_hours");
        Assert.Equal(new[] { "vibration_mms" }, trend.AvailableMetrics.Select(m => m.Key));
        Assert.NotNull(trend.StatisticalTrends);

        var station = Assert.Single((await service.GetFleetStationsAsync(TimeSpan.FromDays(7))).Stations);
        Assert.Equal(100, station.RuntimeHoursInWindow);
        Assert.Equal(50, station.RuntimeMtbfHours);
    }

    [Fact]
    public void Extractor_ReadsTheMachineHourCounter()
    {
        var data = new Heimdall.Shared.Protos.Telemetry.StructValue();
        data.Fields["fTotalMachineHours"] = new Heimdall.Shared.Protos.Telemetry.TelemetryValue { DoubleValue = 12345.5 };
        var block = new Heimdall.Shared.Protos.Telemetry.AdsPlcMemoryBlock
        {
            SymbolName = "MAIN.Station.Telemetry",
            StructuredValue = new Heimdall.Shared.Protos.Telemetry.TelemetryValue { StructValue = data }
        };
        var sample = StationTelemetryExtractor.Extract(block, out var metrics);
        Assert.Equal(12345.5, sample!.TotalMachineHours);
        Assert.Contains(("machine_hours", 12345.5), metrics);
    }
}
