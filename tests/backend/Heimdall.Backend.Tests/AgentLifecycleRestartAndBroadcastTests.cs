using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Supervisor;
using Heimdall.Agent.Daemon.Lifecycle;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The supervisor restarts the agent itself (recorded as a planned service_restart by the supervisor),
/// and ingested lifecycle reports are pushed to the owning organisation as AgentLifecycleChanged.
/// </summary>
public class AgentLifecycleRestartAndBroadcastTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_restart_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestDirectory.TryDelete(_root);
    }

    private sealed class RecordingLifecycle : IAgentLifecycle
    {
        public StopInfo? Intent;
        public string SessionId => "s-1";
        public TimeSpan StartupBackoff => TimeSpan.Zero;
        public PreviousRunAssessment? PreviousRun => null;
        public void MarkReportDelivered() { }
        public void RecordStopIntent(StopInfo intent) => Intent = intent;
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        public int StopCalls;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => StopCalls++;
    }

    [Fact]
    public void Supervisor_RestartsAfterRepeatedMemoryOverruns_AndRecordsThePlannedStop()
    {
        var paths = AgentPaths.ForRoot(_root);
        var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig { MaxMemoryMb = 1 }, paths);
        var lifecycle = new RecordingLifecycle();
        var lifetime = new RecordingLifetime();
        var supervisor = new DaemonSupervisorService(config, NullLogger<DaemonSupervisorService>.Instance, paths: paths, lifecycle: lifecycle, appLifetime: lifetime);

        for (int i = 1; i < DaemonSupervisorService.MemoryOverrunsBeforeRestart; i++)
        {
            Assert.False(supervisor.EvaluateMemoryPressure());
        }
        Assert.Null(lifecycle.Intent);

        Assert.True(supervisor.EvaluateMemoryPressure());
        Assert.True(supervisor.RestartRequested);
        Assert.Equal(1, lifetime.StopCalls);
        Assert.Equal(LifecycleContract.StopReason.ServiceRestart, lifecycle.Intent!.Reason);
        Assert.Equal(LifecycleContract.Initiator.Supervisor, lifecycle.Intent.Initiator);
        Assert.True(lifecycle.Intent.Planned);

        // Only once.
        supervisor.RequestSupervisedRestart("again");
        Assert.Equal(1, lifetime.StopCalls);
    }

    [Fact]
    public void Supervisor_WithinTheLimit_NeverRestarts()
    {
        var paths = AgentPaths.ForRoot(_root);
        var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig { MaxMemoryMb = 1024 * 1024 }, paths);
        var lifetime = new RecordingLifetime();
        var supervisor = new DaemonSupervisorService(config, NullLogger<DaemonSupervisorService>.Instance, paths: paths, appLifetime: lifetime);
        for (int i = 0; i < DaemonSupervisorService.MemoryOverrunsBeforeRestart + 1; i++) Assert.False(supervisor.EvaluateMemoryPressure());
        Assert.Equal(0, lifetime.StopCalls);
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Heimdall.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task IngestedLifecycleReport_IsBroadcastToTheOrganisation()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("lifecycle-broadcast-" + Guid.NewGuid().ToString("N")).Options;
        var factory = new TestDbContextFactory(options);
        var pcId = Guid.NewGuid();
        await using (var db = new AppDbContext(options))
        {
            db.ClientPcs.Add(new ClientPc { Id = pcId, Hostname = "ipc-9", MacAddress = "00:00:00:00:00:09", MachineIdentifier = "HW-BROADCAST-9", OrganizationId = "org-a" });
            await db.SaveChangesAsync();
        }

        var hub = new TestHubContext();
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new TestEnvironment(), new ConfigurationBuilder().Build(), hub, new FakeMemoryCacheService());

        var session = new AgentSession("sess-9", "1.0.0");
        var stopping = LifecycleReportBuilder.Stopping("HW-BROADCAST-9", "ipc-9", session, BootInfoProvider.Read(),
            new StopInfo { Reason = LifecycleContract.StopReason.ServiceRestart, Initiator = LifecycleContract.Initiator.Supervisor, Planned = true });
        Assert.True(await ingestion.ProcessAgentEventAsync(stopping));

        var change = Assert.Single(hub.TestClients.TestClient.LifecycleChanges);
        Assert.Equal(pcId, change.ClientPcId);
        Assert.Equal("stopping", change.Phase);
        Assert.Equal("stopped", change.State);
        Assert.Equal("service_restart", change.StopReason);
        Assert.Equal("supervisor", change.StopInitiator);
        Assert.Contains("Groups:org:org-a,platform-admins", hub.TestClients.Audiences);
    }

    [Fact]
    public async Task IngestedLifecycleReport_IsStoredWithItsIds_AndReadableThroughTheClientPcApi()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("lifecycle-events-" + Guid.NewGuid().ToString("N")).Options;
        var factory = new TestDbContextFactory(options);
        var pcId = Guid.NewGuid();
        await using (var db = new AppDbContext(options))
        {
            db.ClientPcs.Add(new ClientPc { Id = pcId, Hostname = "ipc-7", MacAddress = "00:00:00:00:00:07", MachineIdentifier = "HW-EVENTS-7", OrganizationId = "org-a" });
            db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), ClientPcId = pcId, Source = "AgentCrash", Level = "Critical", Message = "crash", OrganizationId = "org-a", Timestamp = DateTime.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new TestEnvironment(), new ConfigurationBuilder().Build(), new TestHubContext(), new FakeMemoryCacheService());
        var stopping = LifecycleReportBuilder.Stopping("HW-EVENTS-7", "ipc-7", new AgentSession("sess-7", "1.0.0"), BootInfoProvider.Read(),
            new StopInfo { Reason = LifecycleContract.StopReason.ServiceStop, Initiator = LifecycleContract.Initiator.Operator, Planned = true });
        Assert.True(await ingestion.ProcessAgentEventAsync(stopping));

        Heimdall.Backend.Api.Controllers.V1.ClientPcController Controller() =>
            new(new FakeControllerRepository(), NullLogger<Heimdall.Backend.Api.Controllers.V1.ClientPcController>.Instance);
        await using (var db = new AppDbContext(options) { CurrentOrganizationId = "org-a" })
        {
            var all = (await Controller().GetAgentEvents(pcId, db)).Value!;
            Assert.Equal(2, all.Count);
            var lifecycle = Assert.Single((await Controller().GetAgentEvents(pcId, db, source: "AgentLifecycle", take: 50)).Value!);
            Assert.Equal(stopping.EventId, lifecycle.EventId);
            Assert.Equal(("stopping", "sess-7"), (lifecycle.Phase, lifecycle.SessionId));
            Assert.Equal("service_stop", lifecycle.Payload!.Value.GetProperty("stop").GetProperty("reason").GetString());
        }
        await using (var other = new AppDbContext(options) { CurrentOrganizationId = "org-b" })
        {
            Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>((await Controller().GetAgentEvents(pcId, other)).Result);
        }
    }
}
