using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Supervisor;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Heimdall.Contracts.Diagnostics;

namespace Heimdall.Backend.Tests;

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

    /// <summary>
    /// Review crash-report-attribution: a report naming an unknown machine identifier was stored without a client PC
    /// and an organisation, a row every tenant sees, writable by anyone holding the fleet-wide agent key. It is refused
    /// (404) and nothing is stored; the host name is not used to find a PC instead.
    /// </summary>
    [Fact]
    public async Task Ingest_UnknownMachineIdentifier_IsRefused_NotMatchedByHostname_AndTheMatchIsNotEchoed()
    {
        await using var db = NewDb();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-7", MacAddress = "00:00:00:00:00:07", MachineIdentifier = "MID-7", OrganizationId = "org-b" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        var spoofed = Report();
        spoofed.MachineIdentifier = "MID-ATTACKER";
        var refused = Assert.IsType<NotFoundObjectResult>(await Controller(db).IngestCrashTelemetry(spoofed, AgentKey));
        Assert.Empty(db.AgentCrashReports);
        Assert.Empty(db.AgentEvents);

        var genuine = Assert.IsType<OkObjectResult>(await Controller(db).IngestCrashTelemetry(Report(), AgentKey));
        Assert.Equal(pc.Id, (await db.AgentCrashReports.SingleAsync()).ClientPcId);
        foreach (var body in new[] { refused.Value, genuine.Value })
        {
            Assert.DoesNotContain("clientPcId", System.Text.Json.JsonSerializer.Serialize(body), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(pc.Id.ToString(), System.Text.Json.JsonSerializer.Serialize(body));
        }
    }

    /// <summary>
    /// Review findings docs-03 and crash-report-attribution: a report without a machine identifier used to be matched
    /// by host name, across organisations (a Critical event on whatever PC carried that name), and then stored without
    /// a client PC. It is refused (400) and nothing is stored.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Ingest_WithoutMachineIdentifier_IsRefused_AndNeverMatchedByHostname(string machineIdentifier)
    {
        await using var db = NewDb();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-7", MacAddress = "00:00:00:00:00:07", MachineIdentifier = "MID-7", OrganizationId = "org-b" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        var report = Report();
        report.MachineIdentifier = machineIdentifier;
        Assert.Equal(pc.Hostname, report.Hostname);
        Assert.IsType<BadRequestObjectResult>(await Controller(db).IngestCrashTelemetry(report, AgentKey));

        Assert.Empty(db.AgentCrashReports);
        Assert.Empty(db.AgentEvents);
    }

    [Fact]
    public async Task Ingest_UnknownMachine_IsRefused_AndNothingIsStored()
    {
        await using var db = NewDb();
        Assert.IsType<NotFoundObjectResult>(await Controller(db).IngestCrashTelemetry(Report(), AgentKey));
        Assert.Empty(db.AgentCrashReports);
        Assert.Empty(db.AgentEvents);
    }

    /// <summary>
    /// Rows stored unattributed by earlier versions (neither a client PC nor an organisation) are platform data: tenants
    /// do not see them. A report of a shared (organisation-less) client PC stays visible like the PC itself.
    /// </summary>
    [Fact]
    public async Task ReadEndpoint_TenantsDoNotSeeReportsWithoutClientPcOrOrganisation()
    {
        await using var db = NewDb();
        var shared = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-shared", MacAddress = "00:00:00:00:00:09", MachineIdentifier = "MID-SHARED" };
        db.ClientPcs.Add(shared);
        db.AgentCrashReports.AddRange(
            new AgentCrashReport { MachineIdentifier = "MID-A", CrashedAtUtc = DateTimeOffset.UtcNow.AddHours(-3), OrganizationId = "org-a", ClientPcId = null },
            new AgentCrashReport { MachineIdentifier = "MID-SHARED", CrashedAtUtc = DateTimeOffset.UtcNow.AddHours(-2), ClientPcId = shared.Id },
            new AgentCrashReport { MachineIdentifier = "MID-FORGED", CrashedAtUtc = DateTimeOffset.UtcNow.AddHours(-1) });
        await db.SaveChangesAsync();
        var controller = Controller(db);

        var platform = Assert.IsType<List<AgentCrashReport>>(Assert.IsType<OkObjectResult>((await controller.GetCrashReports(null, null)).Result).Value);
        Assert.Equal(3, platform.Count);

        db.CurrentOrganizationId = "org-a";
        var tenant = Assert.IsType<List<AgentCrashReport>>(Assert.IsType<OkObjectResult>((await controller.GetCrashReports(null, null)).Result).Value);
        Assert.Equal(new[] { "MID-SHARED", "MID-A" }, tenant.Select(r => r.MachineIdentifier));
        Assert.Empty(Assert.IsType<List<AgentCrashReport>>(Assert.IsType<OkObjectResult>((await controller.GetCrashReports(null, "MID-FORGED")).Result).Value));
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

    private sealed class ScriptedHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private (DaemonSupervisorService Supervisor, AgentPaths Paths, ManualClock Clock) SupervisorWithDumps(int dumps)
    {
        var paths = AgentPaths.ForRoot(_root);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig(), paths);
        var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance,
            identity: new FixedIdentity("HMD-CRASH-TEST"), paths: paths, clock: clock);
        for (int i = 0; i < dumps; i++)
        {
            supervisor.GenerateCrashDump($"crash {i}", new InvalidOperationException("boom"));
            Thread.Sleep(2); // distinct file names (millisecond stamp)
        }
        return (supervisor, paths, clock);
    }

    private static int Pending(AgentPaths paths) => Directory.GetFiles(paths.CrashDumpDirectory, "*.json").Length;

    [Fact]
    public async Task RefusedAgentKey_PausesUploads_InsteadOfResendingEveryHeartbeat()
    {
        var (supervisor, paths, clock) = SupervisorWithDumps(2);
        var handler = new ScriptedHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var client = new HttpClient(handler);

        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(1, handler.Requests);
        // The next heartbeats send nothing while the same key would be refused again.
        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(1, handler.Requests);
        Assert.Equal(2, Pending(paths));

        // After the back-off (or with another key) they go out.
        clock.Advance(DaemonSupervisorService.RefusedKeyBackoff);
        Assert.Equal(2, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(0, Pending(paths));
    }

    [Fact]
    public async Task ReportTheBackendRefuses_IsMovedAside_AndRetryAfterIsHonoured()
    {
        var (supervisor, paths, clock) = SupervisorWithDumps(3);
        var tooLarge = new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
        var handler = new ScriptedHandler(tooLarge, limited);
        using var client = new HttpClient(handler);

        // The first report is too large (413): set aside for good; the second hits the rate limit (429).
        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(2, handler.Requests);
        Assert.Single(Directory.GetFiles(Path.Combine(paths.CrashDumpDirectory, DaemonSupervisorService.RejectedDirectoryName)));
        Assert.Equal(2, Pending(paths));

        // Nothing is sent before Retry-After passed, then the two remaining reports are delivered.
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(2, handler.Requests);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(2, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(0, Pending(paths));
        Assert.Single(Directory.GetFiles(Path.Combine(paths.CrashDumpDirectory, DaemonSupervisorService.RejectedDirectoryName)));
    }

    /// <summary>
    /// The backend answers 404 for a machine identifier no client PC has yet (the crash happened before the agent's
    /// first report registered the PC): the agent keeps the report and sends it again, it does not set it aside.
    /// </summary>
    [Fact]
    public async Task ReportForAMachineTheBackendDoesNotKnowYet_StaysPending_AndIsSentLater()
    {
        var (supervisor, paths, _) = SupervisorWithDumps(1);
        var handler = new ScriptedHandler(new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);

        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(1, Pending(paths));
        Assert.False(Directory.Exists(Path.Combine(paths.CrashDumpDirectory, DaemonSupervisorService.RejectedDirectoryName))
            && Directory.GetFiles(Path.Combine(paths.CrashDumpDirectory, DaemonSupervisorService.RejectedDirectoryName)).Length > 0);

        Assert.Equal(1, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(0, Pending(paths));
        Assert.Equal(2, handler.Requests);
    }

    // ---------------------------------------------------------------- the report's machine identifier (follow-up crash-report-identity)

    private sealed class FixedIdentity(string id) : Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity
    {
        public string MachineIdentifier => id;
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<Heimdall.Agent.Daemon.Infrastructure.Identity.NetworkAdapterInfo>? adapters = null) => string.Empty;
    }

    /// <summary>The backend's answers by machine identifier (400 without one, as POST crash-telemetry), recording each body.</summary>
    private sealed class BackendByIdentifier(Func<string, HttpStatusCode> answer) : HttpMessageHandler
    {
        public List<string> Identifiers { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            string id = body.RootElement.TryGetProperty("MachineIdentifier", out var value) || body.RootElement.TryGetProperty("machineIdentifier", out value)
                ? value.GetString() ?? string.Empty : string.Empty;
            Identifiers.Add(id);
            return new HttpResponseMessage(id.Length == 0 ? HttpStatusCode.BadRequest : answer(id));
        }
    }

    private static void WriteDump(AgentPaths paths, string name, string machineIdentifier, DateTimeOffset at)
    {
        Directory.CreateDirectory(paths.CrashDumpDirectory);
        var record = new CrashTelemetryReportDto { Hostname = "ipc-l1-07", MachineIdentifier = machineIdentifier, TimestampUtc = at, ExitCode = 139, Reason = "test" };
        File.WriteAllText(Path.Combine(paths.CrashDumpDirectory, name), System.Text.Json.JsonSerializer.Serialize(record));
    }

    private static string[] Rejected(AgentPaths paths)
    {
        string dir = Path.Combine(paths.CrashDumpDirectory, DaemonSupervisorService.RejectedDirectoryName);
        return Directory.Exists(dir) ? Directory.GetFiles(dir).Select(f => Path.GetFileName(f) ?? f).ToArray() : Array.Empty<string>();
    }

    [Fact]
    public async Task ADumpWithoutIdentity_GoesOutWithTheAgentsIdentity_NeverWithTheHostName()
    {
        var paths = AgentPaths.ForRoot(_root);
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig(), paths);

        // An agent without an identity writes none: the host name used to stand in for it.
        var anonymous = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance, paths: paths);
        anonymous.GenerateCrashDump("before the identity", new InvalidOperationException("boom"));
        Assert.Equal(string.Empty, Assert.Single(anonymous.GetPendingCrashDumps()).MachineIdentifier);
        // What an older agent wrote instead: the host name.
        WriteDump(paths, "dump_0000000000001_1.json", Environment.MachineName, DateTimeOffset.UtcNow);

        // Sent with the identity the agent has now.
        var identified = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance,
            identity: new FixedIdentity("HMD-3F2A"), paths: paths);
        var backend = new BackendByIdentifier(_ => HttpStatusCode.OK);
        using var client = new HttpClient(backend);
        Assert.Equal(2, await identified.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(new[] { "HMD-3F2A", "HMD-3F2A" }, backend.Identifiers);
    }

    [Fact]
    public async Task WithoutAnyIdentity_TheReportGoesOutWithoutOne_AndIsSetAsideOnThe400()
    {
        var paths = AgentPaths.ForRoot(_root);
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig(), paths);
        var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance, paths: paths);
        WriteDump(paths, "dump_0000000000001_1.json", Environment.MachineName, DateTimeOffset.UtcNow);
        supervisor.GenerateCrashDump("no identity", new InvalidOperationException("boom"));

        var backend = new BackendByIdentifier(_ => HttpStatusCode.OK);
        using var client = new HttpClient(backend);
        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(new[] { "", "" }, backend.Identifiers); // never the host name
        Assert.Equal(2, Rejected(paths).Length);
        Assert.Equal(0, Pending(paths));
    }

    [Fact]
    public async Task AReportNoClientPcAccepts_IsSentAgain_ButSetAsideAfterAWeek_AndBlocksNoOtherReport()
    {
        var paths = AgentPaths.ForRoot(_root);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig(), paths);
        var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance,
            identity: new FixedIdentity("HMD-NEW"), paths: paths, clock: clock);
        var now = clock.GetUtcNow();
        // Oldest first: two of an identifier the backend does not know, then one it knows.
        WriteDump(paths, "dump_0000000000001_1.json", "HMD-GONE", now - TimeSpan.FromDays(8));
        WriteDump(paths, "dump_0000000000002_1.json", "HMD-GONE", now - TimeSpan.FromDays(1));
        WriteDump(paths, "dump_0000000000003_1.json", "HMD-NEW", now - TimeSpan.FromHours(1));

        var backend = new BackendByIdentifier(id => id == "HMD-NEW" ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        using var client = new HttpClient(backend);
        Assert.Equal(1, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        // One request for the unknown identifier, none more for its second report; the known one went out after it.
        Assert.Equal(new[] { "HMD-GONE", "HMD-NEW" }, backend.Identifiers);
        // The week-old one is set aside, the day-old one kept.
        Assert.Equal(new[] { "dump_0000000000001_1.json" }, Rejected(paths));
        Assert.Equal(new[] { "dump_0000000000002_1.json" }, Directory.GetFiles(paths.CrashDumpDirectory, "*.json").Select(Path.GetFileName).ToArray());

        // Kept until it is a week old as well.
        clock.Advance(TimeSpan.FromDays(6) + TimeSpan.FromMinutes(1));
        Assert.Equal(0, await supervisor.FlushPendingCrashTelemetryAsync("http://backend:5001", client));
        Assert.Equal(0, Pending(paths));
        Assert.Equal(2, Rejected(paths).Length);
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
        Assert.Equal(Heimdall.Agent.Daemon.Infrastructure.AgentKey.Current(), Assert.Single(values));
    }
}
