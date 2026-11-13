using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon;
using App.Agent.Daemon.Infrastructure.Persistence;
using App.Agent.Daemon.Infrastructure.Supervisor;
using App.Backend.Api.Controllers.V1;
using App.Backend.Api.Dtos;
using App.Contracts.Security;
using App.Infrastructure.Repositories;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>Agent crash telemetry is authenticated, stored, attributed to its client PC and readable.</summary>
public class AgentCrashReportTests : IDisposable
{
    private const string AgentKey = "crash-test-agent-key";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_crash_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestDirectory.TryDelete(_root);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("crash-" + Guid.NewGuid().ToString("N")).Options);

    private static DiagnosticSnapshotController Controller(AppDbContext db, string environment = "Production") => new(
        new ControllerRepository(db),
        NullLogger<DiagnosticSnapshotController>.Instance,
        configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [AgentCredentials.KeyEnvironmentVariable] = AgentKey }).Build(),
        environment: new HostingEnvironment { EnvironmentName = environment });

    private static CrashTelemetryReportDto Report() => new()
    {
        Hostname = "ipc-7",
        MachineIdentifier = "MID-7",
        TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-3),
        ExitCode = 134,
        Reason = "Unhandled exception",
        ExceptionType = "System.InvalidOperationException",
        StackTrace = new string('x', AgentCrashReport.MaxTextLength + 100),
        WorkingSetBytes = 200 * 1024 * 1024,
        ThreadCount = 42
    };

    [Fact]
    public async Task Ingest_WithoutValidKey_IsRefused_AndStoresNothing()
    {
        await using var db = NewDb();
        var controller = Controller(db);

        Assert.IsType<UnauthorizedObjectResult>(await controller.IngestCrashTelemetry(Report(), null));
        Assert.IsType<UnauthorizedObjectResult>(await controller.IngestCrashTelemetry(Report(), "wrong"));
        Assert.IsType<UnauthorizedObjectResult>(await controller.IngestCrashTelemetry(Report(), AgentCredentials.DevelopmentKey));
        Assert.Empty(db.AgentCrashReports);
    }

    [Fact]
    public async Task Ingest_StoresTheReport_AttributedToTheClientPc_WithAnEvent()
    {
        await using var db = NewDb();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-7", MacAddress = "00:00:00:00:00:07", MachineIdentifier = "MID-7", OrganizationId = "org-a" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        Assert.IsType<OkObjectResult>(await Controller(db).IngestCrashTelemetry(Report(), AgentKey));

        var stored = await db.AgentCrashReports.SingleAsync();
        Assert.Equal(pc.Id, stored.ClientPcId);
        Assert.Equal("org-a", stored.OrganizationId);
        Assert.Equal(134, stored.ExitCode);
        Assert.Equal(AgentCrashReport.MaxTextLength, stored.StackTrace!.Length);
        var evt = await db.AgentEvents.SingleAsync();
        Assert.Equal("AgentCrash", evt.Source);
        Assert.Equal("Critical", evt.Level);
    }

    [Fact]
    public async Task Ingest_UnknownMachineIdentifier_IsNotAttributedByHostname_AndTheMatchIsNotEchoed()
    {
        await using var db = NewDb();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-7", MacAddress = "00:00:00:00:00:07", MachineIdentifier = "MID-7", OrganizationId = "org-b" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        var spoofed = Report();
        spoofed.MachineIdentifier = "MID-ATTACKER";
        var ok = Assert.IsType<OkObjectResult>(await Controller(db).IngestCrashTelemetry(spoofed, AgentKey));
        Assert.Null((await db.AgentCrashReports.SingleAsync()).ClientPcId);
        Assert.Empty(db.AgentEvents);

        var genuine = Assert.IsType<OkObjectResult>(await Controller(db).IngestCrashTelemetry(Report(), AgentKey));
        foreach (var body in new[] { ok.Value, genuine.Value })
        {
            Assert.DoesNotContain("clientPcId", System.Text.Json.JsonSerializer.Serialize(body), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(pc.Id.ToString(), System.Text.Json.JsonSerializer.Serialize(body));
        }
    }

    [Fact]
    public async Task Ingest_UnknownMachine_IsStoredUnattributed()
    {
        await using var db = NewDb();
        Assert.IsType<OkObjectResult>(await Controller(db).IngestCrashTelemetry(Report(), AgentKey));
        var stored = await db.AgentCrashReports.SingleAsync();
        Assert.Null(stored.ClientPcId);
        Assert.Empty(db.AgentEvents);
    }

    [Fact]
    public async Task ReadEndpoint_ListsNewestFirst_FilteredAndTenantScoped()
    {
        await using var db = NewDb();
        db.AgentCrashReports.AddRange(
            new AgentCrashReport { MachineIdentifier = "MID-1", CrashedAtUtc = DateTimeOffset.UtcNow.AddHours(-2), OrganizationId = "org-a" },
            new AgentCrashReport { MachineIdentifier = "MID-1", CrashedAtUtc = DateTimeOffset.UtcNow.AddHours(-1), OrganizationId = "org-a" },
            new AgentCrashReport { MachineIdentifier = "MID-2", CrashedAtUtc = DateTimeOffset.UtcNow, OrganizationId = "org-b" });
        await db.SaveChangesAsync();
        var controller = Controller(db);

        var all = Assert.IsType<List<AgentCrashReport>>(Assert.IsType<OkObjectResult>((await controller.GetCrashReports(null, null)).Result).Value);
        Assert.Equal(3, all.Count);
        Assert.Equal("MID-2", all[0].MachineIdentifier);

        var one = Assert.IsType<List<AgentCrashReport>>(Assert.IsType<OkObjectResult>((await controller.GetCrashReports(null, "MID-1", limit: 1)).Result).Value);
        Assert.Single(one);

        db.CurrentOrganizationId = "org-b";
        var scoped = Assert.IsType<List<AgentCrashReport>>(Assert.IsType<OkObjectResult>((await controller.GetCrashReports(null, null)).Result).Value);
        Assert.Equal("MID-2", Assert.Single(scoped).MachineIdentifier);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task Agent_SendsItsKeyWithCrashTelemetry()
    {
        var paths = AgentPaths.ForRoot(_root);
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig(), paths);
        var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance, paths: paths);
        supervisor.GenerateCrashDump("test crash", new InvalidOperationException("boom"));

        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        Assert.Equal(1, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));

        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/api/v1/DiagnosticSnapshot/crash-telemetry", request.RequestUri!.ToString());
        Assert.True(request.Headers.TryGetValues(AgentCredentials.HttpHeaderName, out var values));
        Assert.Equal(App.Agent.Daemon.Infrastructure.AgentKey.Current(), Assert.Single(values));
    }
}
