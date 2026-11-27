using System.Diagnostics;
using Heimdall.Backend.Api.Services;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Lua.Sandbox;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Ingested telemetry reaches TelemetryChange scripts through a bounded queue and background workers
/// (<see cref="LuaAutomationService.QueueTelemetryChangeForMachineAsync"/>): ingestion never waits for a script, the ring
/// buffer is fed at once, a full queue drops and counts, and a script still runs once per metric.
/// </summary>
public class LuaTelemetryTriggerQueueTests
{
    private static (ServiceProvider Provider, LuaAutomationService Service) NewHost(TimeSpan? maxExecutionTime = null)
    {
        var dbName = $"lua-trigger-queue-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IMachineGroupRepository>(sp => new MachineGroupRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ILuaPlantDataProvider, DbPlantDataProvider>();
        var provider = services.BuildServiceProvider();
        var options = new LuaSandboxOptions { MaxExecutionTime = maxExecutionTime ?? TimeSpan.FromSeconds(5) };
        return (provider, new LuaAutomationService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance, options));
    }

    private static Task CreateTriggerScriptAsync(LuaAutomationService service, string code) =>
        service.CreateScriptAsync(new LuaScriptRecord { Name = "rule", TriggerType = LuaScriptTriggerType.TelemetryChange, Code = code, IsActive = true });

    private static async Task<double?> LatestAsync(ServiceProvider provider, string machineId, string metric)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>().GetLatestTelemetryValueAsync(machineId, metric);
    }

    [Fact]
    public async Task QueuedSample_FeedsTheRingBufferAtOnce_AndRunsTheScriptOncePerMetric()
    {
        var (provider, service) = NewHost();
        await using var _ = provider;
        await using var __ = service;
        var machine = Guid.NewGuid().ToString();
        await CreateTriggerScriptAsync(service, "telemetry.emit(context_machine_id, 'seen_' .. context_metric, context_value)");

        await service.QueueTelemetryChangeForMachineAsync(machine, null, new[] { ("temperature_c", 61.5), ("vibration_mms", 1.25), ("parts_produced", 1000.0) });

        Assert.Equal(61.5, await LatestAsync(provider, machine, "temperature_c"));
        var deadline = Stopwatch.StartNew();
        while (await LatestAsync(provider, machine, "seen_parts_produced") == null && deadline.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(20);
        Assert.Equal(61.5, await LatestAsync(provider, machine, "seen_temperature_c"));
        Assert.Equal(1.25, await LatestAsync(provider, machine, "seen_vibration_mms"));
        Assert.Equal(1000.0, await LatestAsync(provider, machine, "seen_parts_produced"));
    }

    [Fact]
    public async Task DisposingTwice_IsHarmless()
    {
        // The backend registers the service under two service types; the container disposes it twice at shutdown.
        var (provider, service) = NewHost();
        await using var _ = provider;
        await service.DisposeAsync();
        await service.DisposeAsync();
    }

    [Fact]
    public async Task SlowScript_DoesNotHoldIngestion()
    {
        var (provider, service) = NewHost();
        await using var _ = provider;
        await using var __ = service;
        await CreateTriggerScriptAsync(service, "while true do end");

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
        {
            await service.QueueTelemetryChangeForMachineAsync(Guid.NewGuid().ToString(), null, new[] { ("temperature_c", 60.0 + i) });
        }

        // Each run holds a Lua worker for its whole budget (5 s); ingestion returned long before one would end.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"ingestion waited {watch.Elapsed}");
    }

    [Fact]
    public async Task FullQueue_DropsTheSample_AndCountsIt()
    {
        var (provider, service) = NewHost(TimeSpan.FromSeconds(2));
        await using var _ = provider;
        await using var __ = service;
        await CreateTriggerScriptAsync(service, "while true do end");
        var machine = Guid.NewGuid().ToString();
        const int samples = LuaAutomationService.TelemetryTriggerQueueCapacity + 100;

        for (var i = 0; i < samples; i++)
        {
            await service.QueueTelemetryChangeForMachineAsync(machine, null, new[] { ("temperature_c", (double)i) });
        }

        var stats = service.TelemetryTriggerStats;
        Assert.Equal(samples, stats.Queued + stats.Dropped);
        // About the queue's capacity was accepted (plus the few samples the busy workers took meanwhile, each run holding
        // a worker for 2 s or more); the rest was dropped, never blocked.
        Assert.True(stats.Dropped >= samples - LuaAutomationService.TelemetryTriggerQueueCapacity - 10,
            $"dropped {stats.Dropped}");
        // The ring buffer kept every point, dropped runs or not.
        Assert.Equal(samples - 1, await LatestAsync(provider, machine, "temperature_c"));
    }
}
