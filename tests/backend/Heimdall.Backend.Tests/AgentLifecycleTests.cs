namespace Heimdall.Backend.Tests;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Agent.Daemon.Lifecycle;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Mqtt;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Xunit;
using C = Heimdall.Agent.Daemon.Lifecycle.LifecycleContract.Classification;

/// <summary>Lifecycle / power report: previous-run classification, stop reasons, crash records, last will, ingestion.</summary>
public class AgentLifecycleTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_lifecycle_" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 1, 0, 0, TimeSpan.Zero);

    public AgentLifecycleTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TestDirectory.TryDelete(_root);
    }

    // ------------------------------------------------------------------ classification matrix

    private static BootInfo Boot(string id = "boot-A", long uptimeMs = 3_600_000) =>
        new(id, BootInfoProvider.KernelBootId, Now - TimeSpan.FromMilliseconds(uptimeMs), uptimeMs);

    private static SessionMarker Marker(bool clean = false, StopInfo? stop = null, string bootId = "boot-A", long uptimeMs = 3_000_000, string version = "1.0.0") => new()
    {
        SessionId = "prev-session",
        BootId = bootId,
        BootIdSource = BootInfoProvider.KernelBootId,
        OsBootedAtUtc = Now - TimeSpan.FromHours(1),
        ProcessStartedAtUtc = Now - TimeSpan.FromMinutes(50),
        AgentVersion = version,
        LastAliveAtUtc = Now - TimeSpan.FromMinutes(5),
        LastAliveUptimeMs = uptimeMs,
        CleanShutdown = clean,
        Stop = stop
    };

    private static PreviousRunAssessment Classify(SessionMarker? marker, BootInfo? boot = null, CrashRecord? crash = null,
        IReadOnlyList<OsEvidence>? evidence = null, bool damaged = false, string version = "1.0.0") =>
        PreviousRunClassifier.Classify(marker, damaged, boot ?? Boot(), crash, evidence, version, Now);

    [Fact]
    public void Classify_NoMarker_IsFirstStart_OrUnknownWhenTheMarkerWasDamaged()
    {
        Assert.Equal(C.FirstStart, Classify(null).Classification);
        Assert.Equal(C.Unknown, Classify(null, damaged: true).Classification);
    }

    [Fact]
    public void Classify_CleanServiceStop_SameBoot()
    {
        var result = Classify(Marker(clean: true, stop: new StopInfo { Reason = "service_stop", Initiator = "operator", Signal = "SERVICE_CONTROL_STOP" }));
        Assert.Equal(C.ServiceStop, result.Classification);
        Assert.Equal("operator", result.Initiator);
        Assert.True(result.SameBoot);
        Assert.Equal("Info", result.Level);
    }

    [Fact]
    public void Classify_CleanServiceStop_WithNewAgentVersion_IsAttributedToAnUpdate()
    {
        var result = Classify(Marker(clean: true, stop: new StopInfo { Reason = "service_stop", Initiator = "operator" }, version: "0.9.0"), version: "1.0.0");
        Assert.Equal(C.ServiceStop, result.Classification);
        Assert.Equal("update", result.Initiator);
        Assert.Contains("0.9.0", result.Reason);
    }

    [Fact]
    public void Classify_CleanOsShutdown_TakesInitiatingUserAndPlannedFlagFromEvent1074()
    {
        var evidence = new[]
        {
            new OsEvidence { Source = "windows_eventlog", Kind = OsEvidence.Kinds.ShutdownInitiated, EventId = 1074, AtUtc = Now - TimeSpan.FromMinutes(4),
                User = @"PLANT\jdoe", Process = @"C:\Windows\system32\shutdown.exe (IPC-07)", Reason = "Application: Installation (Planned)",
                ReasonCode = "0x80040002", ShutdownType = "restart", Planned = true, Comment = "KB5031356" }
        };
        var result = Classify(Marker(clean: true, stop: new StopInfo { Reason = "os_shutdown", Initiator = "unknown", Signal = "SERVICE_CONTROL_SHUTDOWN" }, uptimeMs: 3_000_000),
            boot: Boot("boot-B", 60_000), evidence: evidence);

        Assert.Equal(C.OsShutdown, result.Classification);
        Assert.Equal("user", result.Initiator);
        Assert.Equal(@"PLANT\jdoe", result.InitiatedBy);
        Assert.True(result.Planned);
        Assert.Equal("restart", result.OsAction);
        Assert.False(result.SameBoot);
        Assert.Contains("KB5031356", result.Reason);
    }

    [Fact]
    public void Classify_NoCleanFlag_SameBoot_WithCrashRecord_IsAgentCrash()
    {
        var crash = new CrashRecord { SessionId = "prev-session", ExceptionType = "System.InvalidOperationException", Message = "ADS buffer overrun", AtUtc = Now - TimeSpan.FromMinutes(5) };
        var result = Classify(Marker(), crash: crash);
        Assert.Equal(C.AgentCrash, result.Classification);
        Assert.Equal("none", result.Initiator);
        Assert.Same(crash, result.Crash);
        Assert.Equal("Error", result.Level);
    }

    [Fact]
    public void Classify_NoCleanFlag_SameBoot_WithoutCrashRecord_IsAgentKilled_OrTheRecordedIntent()
    {
        Assert.Equal(C.AgentKilled, Classify(Marker()).Classification);

        var marker = Marker();
        marker.PendingIntent = new StopInfo { Reason = "service_restart", Initiator = "supervisor", Detail = "memory limit exceeded" };
        var withIntent = Classify(marker);
        Assert.Equal(C.ServiceStop, withIntent.Classification);
        Assert.Equal("supervisor", withIntent.Initiator);
    }

    [Fact]
    public void Classify_NoCleanFlag_BootChanged_IsUnexpectedShutdown_RefinedByOsEvidence()
    {
        var nextBoot = Boot("boot-B", 90_000);

        var plain = Classify(Marker(), boot: nextBoot);
        Assert.Equal(C.UnexpectedShutdown, plain.Classification);
        Assert.Null(plain.Cause);
        Assert.Equal("Critical", plain.Level);

        var powerLoss = Classify(Marker(), boot: nextBoot, evidence: new[]
        {
            new OsEvidence { Kind = OsEvidence.Kinds.UnexpectedShutdown, EventId = 6008, AtUtc = Now - TimeSpan.FromMinutes(1) },
            new OsEvidence { Kind = OsEvidence.Kinds.KernelPower, EventId = 41, AtUtc = Now - TimeSpan.FromMinutes(1) }
        });
        Assert.Equal(C.UnexpectedShutdown, powerLoss.Classification);
        Assert.Equal("power_loss_or_reset", powerLoss.Cause);

        var bsod = Classify(Marker(), boot: nextBoot, evidence: new[]
        {
            new OsEvidence { Kind = OsEvidence.Kinds.KernelPower, EventId = 41, AtUtc = Now - TimeSpan.FromMinutes(1), BugcheckCode = "0x0000009f" }
        });
        Assert.Equal("os_crash", bsod.Cause);

        // The OS logged an orderly, user-initiated restart, but the agent was killed before it could say goodbye.
        var unreported = Classify(Marker(), boot: nextBoot, evidence: new[]
        {
            new OsEvidence { Kind = OsEvidence.Kinds.ShutdownInitiated, EventId = 1074, AtUtc = Now - TimeSpan.FromMinutes(2), User = @"PLANT\jdoe", ShutdownType = "restart", Planned = false }
        });
        Assert.Equal(C.OsShutdownUnreported, unreported.Classification);
        Assert.Equal("user", unreported.Initiator);
        Assert.Equal(@"PLANT\jdoe", unreported.InitiatedBy);
        Assert.Equal("restart", unreported.OsAction);
        Assert.False(unreported.Planned);

        // Evidence from before the previous run is not about it.
        var stale = Classify(Marker(), boot: nextBoot, evidence: new[]
        {
            new OsEvidence { Kind = OsEvidence.Kinds.ShutdownInitiated, AtUtc = Now - TimeSpan.FromDays(3), User = "old" }
        });
        Assert.Equal(C.UnexpectedShutdown, stale.Classification);
    }

    /// <summary>
    /// Recorded on the Windows 10 LTSC test VM (backend AgentLifecycle reports of 2026-11-12, session
    /// abc6f900...): the watcher's console-mode agent stopped without a signal when wlms.exe shut Windows down.
    /// </summary>
    private static (SessionMarker Marker, BootInfo Boot, OsEvidence[] Evidence) RecordedConsoleAgentOsShutdown()
    {
        var stoppedAt = DateTimeOffset.Parse("2026-11-12T13:43:47.964929Z");
        var marker = new SessionMarker
        {
            SessionId = "abc6f900527545b2ab029d2677171b64",
            BootId = "c9e6fe84ff2545c084aad14128b7e28c",
            BootIdSource = BootInfoProvider.VolatileRegistry,
            OsBootedAtUtc = DateTimeOffset.Parse("2026-11-12T12:43:29.9591794Z"),
            ProcessStartedAtUtc = DateTimeOffset.Parse("2026-11-12T12:44:42.6581288Z"),
            AgentVersion = "0.1.0",
            LastAliveAtUtc = DateTimeOffset.Parse("2026-11-12T13:43:47.9660959Z"),
            LastAliveUptimeMs = 3_618_000,
            CleanShutdown = true,
            Stop = StopReasonResolver.Resolve(null, isWindows: true)
        };
        marker.Stop.AtUtc = stoppedAt;
        var boot = new BootInfo("ebb192c7fec7457aaa2292a2969c8ab6", BootInfoProvider.VolatileRegistry,
            DateTimeOffset.Parse("2026-11-12T13:44:08.1254286Z"), 63_000);
        var evidence = new[]
        {
            OsShutdownEvidenceProvider.MapWindowsEvent(1074, "User32", new[]
            {
                @"C:\Windows\system32\wlms\wlms.exe (DOCKERW-50FNM0T)", "DOCKERW-50FNM0T", "Other (Planned)", "0x80000000", "shutdown",
                "The license period for this installation of Windows has expired. The operating system is shutting down.", @"NT AUTHORITY\SYSTEM"
            }, DateTimeOffset.Parse("2026-11-12T13:43:46.4415205Z"))!,
            OsShutdownEvidenceProvider.MapWindowsEvent(6006, "EventLog", Array.Empty<string>(), DateTimeOffset.Parse("2026-11-12T13:43:52.9727712Z"))!
        };
        return (marker, boot, evidence);
    }

    [Fact]
    public void Classify_CleanStopWithoutSignal_AtAnOsShutdown_IsOsShutdown_RecordedConsoleAgent()
    {
        var (marker, boot, evidence) = RecordedConsoleAgentOsShutdown();
        Assert.Equal("unknown", marker.Stop!.Reason);

        var result = PreviousRunClassifier.Classify(marker, false, boot, null, evidence, "0.1.0", DateTimeOffset.Parse("2026-11-12T13:45:11.6432295Z"));

        Assert.Equal(C.OsShutdown, result.Classification); // was service_stop ("the OS was restarted while the agent was stopped")
        Assert.Equal("system", result.Initiator);
        Assert.Equal(@"NT AUTHORITY\SYSTEM", result.InitiatedBy);
        Assert.Equal("shutdown", result.OsAction);
        Assert.True(result.Planned);
        Assert.False(result.SameBoot);
        Assert.Contains("license period", result.Reason);
        Assert.Contains("wlms.exe", result.Reason);
    }

    [Fact]
    public void Classify_CleanStopWithoutSignal_StaysServiceStop_WhenNoShutdownWasLoggedAtTheStop()
    {
        var (marker, boot, evidence) = RecordedConsoleAgentOsShutdown();
        var now = DateTimeOffset.Parse("2026-11-12T13:45:11Z");

        // The agent was stopped long before the OS went down: the shutdown did not stop it.
        marker.Stop!.AtUtc -= TimeSpan.FromMinutes(10);
        Assert.Equal(C.ServiceStop, PreviousRunClassifier.Classify(marker, false, boot, null, evidence, "0.1.0", now).Classification);

        // Same boot: no OS shutdown in between, whatever the log says.
        var (sameBootMarker, _, _) = RecordedConsoleAgentOsShutdown();
        var sameBoot = new BootInfo(sameBootMarker.BootId, BootInfoProvider.VolatileRegistry, sameBootMarker.OsBootedAtUtc, 3_700_000);
        Assert.Equal(C.ServiceStop, PreviousRunClassifier.Classify(sameBootMarker, false, sameBoot, null, evidence, "0.1.0", now).Classification);

        // A recorded signal keeps its own meaning (an operator's Ctrl+C before the shutdown).
        var (interrupted, _, _) = RecordedConsoleAgentOsShutdown();
        interrupted.Stop = StopReasonResolver.Resolve("SIGINT", isWindows: true);
        interrupted.Stop.AtUtc = DateTimeOffset.Parse("2026-11-12T13:43:47.964929Z");
        Assert.Equal(C.ServiceStop, PreviousRunClassifier.Classify(interrupted, false, boot, null, evidence, "0.1.0", now).Classification);
    }

    [Fact]
    public void EvidenceWindow_StartsAtThePreviousRun_NotAtAFixedHalfHourBeforeItsEnd()
    {
        var (marker, boot, evidence) = RecordedConsoleAgentOsShutdown();
        Assert.Equal(marker.ProcessStartedAtUtc, PreviousRunClassifier.EvidenceWindowStart(marker));

        // A run that lasted only minutes: the shutdown of the boot before it is not about it.
        marker.ProcessStartedAtUtc = marker.LastAliveAtUtc - TimeSpan.FromMinutes(2);
        marker.OsBootedAtUtc = marker.ProcessStartedAtUtc - TimeSpan.FromSeconds(40);
        marker.Stop = null;
        marker.CleanShutdown = false; // ended abruptly
        var earlierBoot = new[]
        {
            new OsEvidence { Kind = OsEvidence.Kinds.ShutdownInitiated, EventId = 1074, AtUtc = marker.OsBootedAtUtc - TimeSpan.FromMinutes(1), User = @"PLANT\jdoe" },
            new OsEvidence { Kind = OsEvidence.Kinds.CleanShutdown, EventId = 6006, AtUtc = marker.OsBootedAtUtc - TimeSpan.FromSeconds(50) },
            new OsEvidence { Kind = OsEvidence.Kinds.KernelPower, EventId = 41, AtUtc = boot.BootTimeUtc + TimeSpan.FromSeconds(20) }
        };
        var result = PreviousRunClassifier.Classify(marker, false, boot, null, earlierBoot, "0.1.0", boot.BootTimeUtc + TimeSpan.FromMinutes(1));
        Assert.Equal(C.UnexpectedShutdown, result.Classification); // with the old 30-minute window: os_shutdown_unreported
        Assert.Equal("power_loss_or_reset", result.Cause);
        Assert.Single(result.Evidence);

        // A marker without start times falls back to 30 minutes before the last sign of life.
        var bare = new SessionMarker { LastAliveAtUtc = Now };
        Assert.Equal(Now - TimeSpan.FromMinutes(30), PreviousRunClassifier.EvidenceWindowStart(bare));
    }

    [Fact]
    public void IsSameBoot_UsesUptimeRegression_StrongIds_AndBootTimeToleranceForClockDerivedIds()
    {
        Assert.False(PreviousRunClassifier.IsSameBoot(Marker(uptimeMs: 5_000_000), Boot("boot-A", 1_000))); // uptime went down: rebooted
        Assert.False(PreviousRunClassifier.IsSameBoot(Marker(), Boot("boot-B")));
        Assert.True(PreviousRunClassifier.IsSameBoot(Marker(), Boot("boot-A")));

        var weak = Marker();
        weak.BootIdSource = BootInfoProvider.BootTime;
        weak.OsBootedAtUtc = Now - TimeSpan.FromHours(1) + TimeSpan.FromSeconds(40); // clock adjusted a little
        Assert.True(PreviousRunClassifier.IsSameBoot(weak, new BootInfo("bt-x", BootInfoProvider.BootTime, Now - TimeSpan.FromHours(1), 3_600_000)));
    }

    // ------------------------------------------------------------------ stop reasons

    [Theory]
    [InlineData("SERVICE_CONTROL_SHUTDOWN", true, null, null, false, "os_shutdown")]
    [InlineData("SERVICE_CONTROL_STOP", true, null, null, false, "service_stop")]
    [InlineData("SIGTERM", true, null, null, false, "os_shutdown")]
    [InlineData("SIGTERM", false, "stopping", "1 reboot.target start running", false, "os_restart")]
    [InlineData("SIGTERM", false, "stopping", "2 poweroff.target start running", false, "os_shutdown")]
    [InlineData("SIGTERM", false, "running", null, false, "service_stop")]
    [InlineData("SIGTERM", false, null, null, false, "service_stop")]
    [InlineData("SIGINT", false, null, null, false, "service_stop")]
    [InlineData(null, false, null, null, true, "agent_fault")]
    [InlineData(null, false, null, null, false, "unknown")]
    public void StopReasonResolver_SeparatesOsShutdownFromServiceStop(string? signal, bool windows, string? state, string? jobs, bool faulted, string expected)
    {
        Assert.Equal(expected, StopReasonResolver.Resolve(signal, windows, state, jobs, faulted).Reason);
    }

    // ------------------------------------------------------------------ OS evidence parsing

    [Fact]
    public void WindowsEventMapping_Reads1074_41_6008_AndBugcheck()
    {
        var e1074 = OsShutdownEvidenceProvider.MapWindowsEvent(1074, "User32",
            new[] { @"C:\Windows\system32\shutdown.exe (IPC-07)", "IPC-07", "Other (Planned)", "0x80000000", "restart", "patch window", @"PLANT\jdoe" }, Now);
        Assert.Equal(OsEvidence.Kinds.ShutdownInitiated, e1074!.Kind);
        Assert.Equal(@"PLANT\jdoe", e1074.User);
        Assert.Equal("restart", e1074.ShutdownType);
        Assert.True(e1074.Planned);

        var unplanned = OsShutdownEvidenceProvider.MapWindowsEvent(1074, "User32", new[] { "p", "c", "Other (Unplanned)", "0x00000000", "power off", "", "NT AUTHORITY\\SYSTEM" }, Now);
        Assert.False(unplanned!.Planned);
        Assert.Equal("system", PreviousRunClassifier.InitiatorOf(unplanned.User));

        Assert.Equal("0x0000009f", OsShutdownEvidenceProvider.MapWindowsEvent(41, "Microsoft-Windows-Kernel-Power", new[] { "159", "0", "0", "0", "0", "false", "0" }, Now)!.BugcheckCode);
        Assert.Null(OsShutdownEvidenceProvider.MapWindowsEvent(41, "Microsoft-Windows-Kernel-Power", new[] { "0" }, Now)!.BugcheckCode);
        Assert.Equal(OsEvidence.Kinds.UnexpectedShutdown, OsShutdownEvidenceProvider.MapWindowsEvent(6008, "EventLog", Array.Empty<string>(), Now)!.Kind);
        Assert.Equal(OsEvidence.Kinds.Bugcheck, OsShutdownEvidenceProvider.MapWindowsEvent(1001, "Microsoft-Windows-WER-SystemErrorReporting", new[] { "0x0000009f (0x3, 0x0, 0x0, 0x0)" }, Now)!.Kind);
        Assert.Null(OsShutdownEvidenceProvider.MapWindowsEvent(7034, "Service Control Manager", new[] { "Print Spooler" }, Now));
        Assert.Equal(OsEvidence.Kinds.ServiceCrashed, OsShutdownEvidenceProvider.MapWindowsEvent(7034, "Service Control Manager", new[] { "Heimdall Industrial Edge Telemetry Agent", "1" }, Now)!.Kind);

        // With recovery actions (install-service.ps1) the SCM logs 7031 instead of 7034; layout as logged on the test VM.
        var e7031 = OsShutdownEvidenceProvider.MapWindowsEvent(7031, "Service Control Manager",
            new[] { "Heimdall Industrial Edge Telemetry Agent", "1", "5000", "1", "Restart the service" }, Now);
        Assert.Equal(OsEvidence.Kinds.ServiceCrashed, e7031!.Kind);
        Assert.Equal("Heimdall Industrial Edge Telemetry Agent", e7031.Process);
        Assert.Contains("Restart the service", e7031.Reason);
        Assert.Null(OsShutdownEvidenceProvider.MapWindowsEvent(7031, "Service Control Manager", new[] { "Windows Update", "1", "60000", "1", "Restart the service" }, Now));
    }

    [Fact]
    public void LinuxJournalParsing_FindsWhoRebooted_AndCleanShutdownMarkers()
    {
        const string journal =
            "2026-11-12T00:55:01+0100 ipc07 sudo[4411]:     jdoe : TTY=pts/0 ; PWD=/home/jdoe ; USER=root ; COMMAND=/usr/bin/systemctl reboot\n" +
            "2026-11-12T00:55:02+0100 ipc07 systemd-logind[612]: System is rebooting.\n" +
            "2026-11-12T00:55:09+0100 ipc07 kernel: reboot: Restarting system\n" +
            "garbage line\n";

        var evidence = OsShutdownEvidenceProvider.ParseLinuxJournal(journal, Now - TimeSpan.FromHours(3));
        Assert.Empty(OsShutdownEvidenceProvider.ParseLinuxJournal(journal, Now)); // older than the window

        Assert.Equal(3, evidence.Count);
        Assert.Equal("jdoe", evidence[0].User);
        Assert.Equal("restart", evidence[1].ShutdownType);
        Assert.Equal(OsEvidence.Kinds.CleanShutdown, evidence[2].Kind);
        Assert.Empty(new OsShutdownEvidenceProvider().Collect(Now.AddYears(5), TimeSpan.FromMilliseconds(500))); // never throws
    }

    // ------------------------------------------------------------------ crash record

    [Fact]
    public void CrashRecord_RoundTrips_HasAStableStackHash_AndADamagedRecordIsIgnored()
    {
        var session = new AgentSession("crash-session", "1.2.3");
        var recorder = new CrashRecorder(Path.Combine(_root, "crash.json"), session);
        AgentActivity.Set("reporting PLC memory");

        Exception Thrown()
        {
            try { throw new InvalidOperationException("ADS buffer overrun"); }
            catch (Exception ex) { return ex; }
        }

        Assert.True(recorder.Record(Thrown(), "unhandled_exception"));
        var record = recorder.ReadPrevious(out _)!;
        Assert.Equal("crash-session", record.SessionId);
        Assert.Equal("System.InvalidOperationException", record.ExceptionType);
        Assert.Equal("ADS buffer overrun", record.Message);
        Assert.Equal("1.2.3", record.AgentVersion);
        Assert.Equal("reporting PLC memory", record.Activity);
        Assert.NotEmpty(record.TopFrames);
        Assert.Equal(16, record.StackHash.Length);
        Assert.Equal(record.StackHash, CrashRecorder.Build(Thrown(), "x", true, session, "y").StackHash);

        File.WriteAllBytes(recorder.FilePath, new byte[400]);
        File.Delete(recorder.FilePath + ".bak");
        Assert.Null(recorder.ReadPrevious(out var load));
        Assert.True(load.PrimaryWasDamaged);

        recorder.Clear();
        Assert.False(File.Exists(recorder.FilePath));
    }

    // ------------------------------------------------------------------ the agent side end to end

    private sealed class FakeMqtt : IMqttAgentClient
    {
        public bool Connected = true;
        public bool FailPublishes;
        public bool RefusePublishes;
        public bool DropConnectionOnPublish;
        public bool Disconnected;
        public readonly List<(string Topic, byte[] Payload)> Published = new();
        public string? WillTopic;
        public Func<byte[]>? WillFactory;

        public bool IsConnected => Connected;
        public string BrokerHost => "test";
        public int BrokerPort => 1883;
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(Connected);
        public Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : IMessage
            => PublishRawAsync(topic, message.ToByteArray(), qos, cancellationToken);
        public async Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
            => await PublishRawWithStatusAsync(topic, payload, qos, cancellationToken) == MqttPublishStatus.Delivered;
        public Task<MqttPublishStatus> PublishRawWithStatusAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
        {
            if (RefusePublishes) return Task.FromResult(MqttPublishStatus.Refused);
            if (DropConnectionOnPublish) Connected = false;
            if (FailPublishes || !Connected) return Task.FromResult(MqttPublishStatus.Failed);
            lock (Published) Published.Add((topic, payload));
            return Task.FromResult(MqttPublishStatus.Delivered);
        }
        public Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void ConfigureLastWill(string topic, Func<byte[]> payloadFactory) { WillTopic = topic; WillFactory = payloadFactory; }
        public Task DisconnectGracefullyAsync(CancellationToken cancellationToken = default) { Disconnected = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public List<(AgentEventMessage Event, JsonObject Payload)> Events()
        {
            lock (Published)
            {
                return Published.Select(p => AgentEventMessage.Parser.ParseFrom(p.Payload))
                    .Select(e => (e, JsonNode.Parse(e.PayloadJson)!.AsObject())).ToList();
            }
        }
    }

    private sealed class FixedIdentity : IMachineIdentity
    {
        public string MachineIdentifier => "HW-LIFECYCLE-TEST-0001";
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<NetworkAdapterInfo>? adapters = null) => "02:00:00:00:00:01";
    }

    private sealed class FixedEvidence : IOsShutdownEvidenceProvider
    {
        public IReadOnlyList<OsEvidence> Evidence = Array.Empty<OsEvidence>();
        public IReadOnlyList<OsEvidence> Collect(DateTimeOffset sinceUtc, TimeSpan timeout) => Evidence;
    }

    private AgentLifecycleService NewService(AgentPaths paths, AgentSession session, FakeMqtt mqtt, ShutdownSignalMonitor signals,
        IRecoveryJournal? journal = null, FixedEvidence? evidence = null) =>
        new(NullLogger<AgentLifecycleService>.Instance, paths, session, mqtt, new FixedIdentity(), signals,
            new CrashRecorder(paths.CrashRecordFile, session), journal ?? new RecoveryJournal(), evidence ?? new FixedEvidence(),
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()));

    private static async Task<PreviousRunAssessment> WaitForClassification(AgentLifecycleService service)
    {
        for (int i = 0; i < 100 && service.PreviousRun == null; i++) await Task.Delay(50);
        return service.PreviousRun ?? throw new TimeoutException("previous run was not classified");
    }

    [Fact]
    public async Task Lifecycle_StartStopRestart_ClassifiesEachEnd_AndSendsStartedStoppingAndLastWill()
    {
        var paths = AgentPaths.ForRoot(_root);
        var mqtt = new FakeMqtt();

        // Run 1: first start on this machine. Its "started" report waits in the durable outbox.
        var signals1 = new ShutdownSignalMonitor(registerPosixSignals: false);
        var run1 = NewService(paths, new AgentSession("session-1", "1.0.0"), mqtt, signals1);
        await run1.StartAsync(CancellationToken.None);
        Assert.Equal(C.FirstStart, (await WaitForClassification(run1)).Classification);
        Assert.False(run1.CurrentMarker!.CleanShutdown);
        Assert.Equal(MqttTopics.Events("HW-LIFECYCLE-TEST-0001"), mqtt.WillTopic);

        var will = AgentEventMessage.Parser.ParseFrom(mqtt.WillFactory!());
        Assert.Equal(LifecycleContract.Source, will.Source);
        Assert.Equal("connection_lost", JsonNode.Parse(will.PayloadJson)!["phase"]!.GetValue<string>());
        Assert.NotEqual(will.EventId, AgentEventMessage.Parser.ParseFrom(mqtt.WillFactory!()).EventId); // one will per connection

        mqtt.FailPublishes = true;
        Assert.Equal(0, await run1.FlushOutboxAsync(CancellationToken.None));
        Assert.Equal(1, run1.PendingEvents);
        mqtt.FailPublishes = false;
        Assert.Equal(1, await run1.FlushOutboxAsync(CancellationToken.None));

        // Operator stops the agent from the console.
        signals1.Record(LifecycleContract.Signal.SigInt);
        await run1.StopAsync(CancellationToken.None);
        Assert.True(mqtt.Disconnected);

        var events = mqtt.Events();
        Assert.Equal(new[] { "started", "stopping" }, events.Select(e => e.Payload["phase"]!.GetValue<string>()).ToArray());
        Assert.Equal("service_stop", events[1].Payload["stop"]!["reason"]!.GetValue<string>());
        Assert.Equal("SIGINT", events[1].Payload["stop"]!["signal"]!.GetValue<string>());
        Assert.Equal("Info", events[1].Event.Level);

        // Run 2 on the same boot: the previous run is a clean service stop.
        var run2 = NewService(paths, new AgentSession("session-2", "1.0.0"), mqtt, new ShutdownSignalMonitor(false));
        await run2.StartAsync(CancellationToken.None);
        var previous = await WaitForClassification(run2);
        Assert.Equal(C.ServiceStop, previous.Classification);
        Assert.Equal("session-1", previous.SessionId);
        await run2.StopAsync(CancellationToken.None);

        // Run 3 crashes: the session marker stays unclean and a crash record is written.
        var session3 = new AgentSession("session-3", "1.0.0");
        new SessionTracker(paths.SessionMarkerFile).Begin(session3, BootInfoProvider.Read(), null);
        new CrashRecorder(paths.CrashRecordFile, session3).Record(new InvalidOperationException("collector exploded"), "unhandled_exception");

        var run4 = NewService(paths, new AgentSession("session-4", "1.0.0"), mqtt, new ShutdownSignalMonitor(false));
        await run4.StartAsync(CancellationToken.None);
        var crashed = await WaitForClassification(run4);
        Assert.Equal(C.AgentCrash, crashed.Classification);
        Assert.Equal("collector exploded", crashed.Crash!.Message);
        Assert.False(File.Exists(paths.CrashRecordFile)); // consumed into the report
        await run4.StopAsync(CancellationToken.None);

        // Run 5 died with the machine (power loss / BSOD): the marker says another boot and no clean flag.
        var session5 = new AgentSession("session-5", "1.0.0");
        new SessionTracker(paths.SessionMarkerFile).Begin(session5, new BootInfo("previous-boot", BootInfoProvider.KernelBootId, DateTimeOffset.UtcNow.AddDays(-2), long.MaxValue / 4), null);

        var recovered = new RecoveryJournal();
        recovered.Record(new RecoveryNotice { Component = "config", Defect = "zero_filled", RecoveredFrom = "backup", Severity = "Warning", File = "agent.json" });
        var run6 = NewService(paths, new AgentSession("session-6", "1.0.0"), mqtt, new ShutdownSignalMonitor(false), recovered,
            new FixedEvidence { Evidence = new[] { new OsEvidence { Kind = OsEvidence.Kinds.KernelPower, EventId = 41, AtUtc = DateTimeOffset.UtcNow, BugcheckCode = "0x0000009f" } } });
        await run6.StartAsync(CancellationToken.None);
        var bsod = await WaitForClassification(run6);
        Assert.Equal(C.UnexpectedShutdown, bsod.Classification);
        Assert.Equal("os_crash", bsod.Cause);
        // The start report is assembled just after the classification becomes visible: wait for the
        // journal to be drained instead of asserting immediately (raced under the full parallel suite).
        for (int i = 0; i < 100 && recovered.Pending.Count > 0; i++) await Task.Delay(50);
        Assert.Empty(recovered.Pending); // the recovery travels with the start report

        mqtt.Published.Clear();
        await run6.FlushOutboxAsync(CancellationToken.None);
        // The outbox is durable: the start reports of runs 2 and 4 (never flushed in those runs) go out first, in order.
        var startedReports = mqtt.Events().Where(e => e.Payload["phase"]!.GetValue<string>() == "started").ToList();
        Assert.Equal(new[] { "session-2", "session-4", "session-6" }, startedReports.Select(e => e.Payload["sessionId"]!.GetValue<string>()).ToArray());
        var started = startedReports.Last();
        Assert.Equal("Critical", started.Event.Level);
        Assert.Equal("zero_filled", started.Payload["recoveries"]![0]!["defect"]!.GetValue<string>());
        Assert.Equal("session-5", started.Payload["previous"]!["sessionId"]!.GetValue<string>());
        await run6.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RecoveryNotices_RaisedWhileRunning_AreSentAtOnce_NotWithTheNextStart()
    {
        var paths = AgentPaths.ForRoot(_root);
        var mqtt = new FakeMqtt();
        var journal = new RecoveryJournal();
        var session = new AgentSession("session-running", "1.0.0");
        var service = NewService(paths, session, mqtt, new ShutdownSignalMonitor(false), journal);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForClassification(service);
            for (int i = 0; i < 100 && service.PendingEvents == 0; i++) await Task.Delay(20); // the start report is queued
            service.MarkReportDelivered();

            // A spool drain sets aside damaged records weeks after the start.
            var notice = new RecoveryNotice
            {
                Component = "spool",
                File = "spool_1.json",
                Defect = "truncated",
                RecoveredFrom = "skipped",
                Severity = "Warning",
                Detail = "30 damaged records skipped and moved to corrupt/"
            };
            journal.Record(notice);

            // The lifecycle loop (every 2 s) queues and delivers it on its own.
            for (int i = 0; i < 300 && !mqtt.Events().Any(e => e.Payload["phase"]!.GetValue<string>() == "recovered"); i++) await Task.Delay(25);
            var recovered = Assert.Single(mqtt.Events(), e => e.Payload["phase"]!.GetValue<string>() == "recovered");
            Assert.Empty(journal.Pending); // acknowledged once it was in the outbox
            Assert.Equal($"lifecycle:session-running:recovered:{notice.Id}", recovered.Event.EventId);
            Assert.Equal("Warning", recovered.Event.Level);
            Assert.Equal("spool", recovered.Payload["recoveries"]![0]!["component"]!.GetValue<string>());
            Assert.Contains("30 damaged records", recovered.Event.Message);

            // The backend accepts the phase and keeps the device online.
            Assert.True(AgentLifecycleIngestor.TryParse(recovered.Event, DateTimeOffset.UtcNow, out var report, out var error), error);
            var state = AgentLifecycleIngestor.Apply(null, report!, DateTimeOffset.UtcNow);
            Assert.Equal("online", state["State"]!.GetValue<string>());
            Assert.NotNull(state["LastRecovery"]);

            // Nothing new: nothing sent.
            Assert.Equal(0, service.QueueRecoveryNotices());
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void LifecycleMessage_CutInsideASurrogatePair_KeepsNoHalfOfIt()
    {
        // Follow-up command-outcome-truncation: a cut at MaxMessageLength inside a pair left a lone surrogate, which Npgsql
        // refuses to send, so the report could not be saved.
        var message = LifecycleReportBuilder.Online("HW-LIFECYCLE-TEST-0001", "ipc", new AgentSession("s", "1.0.0"), BootInfoProvider.Read(), 1);
        message.Message = new string('x', AgentLifecycleIngestor.MaxMessageLength - 1) + "\U0001F600 and more";
        Assert.True(AgentLifecycleIngestor.TryParse(message, DateTimeOffset.UtcNow, out var report, out var error), error);
        Assert.Equal(new string('x', AgentLifecycleIngestor.MaxMessageLength - 1), report!.Message);
        new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(report.Message);
    }

    [Fact]
    public void RecoveredReport_WithoutRecoveries_IsQuarantined()
    {
        var message = LifecycleReportBuilder.Online("HW-LIFECYCLE-TEST-0001", "ipc", new AgentSession("s", "1.0.0"), BootInfoProvider.Read(), 1);
        var payload = JsonNode.Parse(message.PayloadJson)!.AsObject();
        payload["phase"] = "recovered";
        message.PayloadJson = payload.ToJsonString();
        Assert.False(AgentLifecycleIngestor.TryParse(message, DateTimeOffset.UtcNow, out _, out var error));
        Assert.Contains("recoveries", error);
    }

    [Fact]
    public async Task Outbox_SetsAsideRecordsThatCanNeverBeDelivered_InsteadOfRetryingThemForever()
    {
        var paths = AgentPaths.ForRoot(_root);
        var session = new AgentSession("session-clone", "1.0.0");
        var boot = BootInfoProvider.Read();
        var outbox = new DurableRecordQueue(paths.EventOutboxDirectory, "event_", "outbox");
        void Queue(string machineId, int connection) => Assert.NotNull(outbox.TryEnqueue(
            Convert.ToBase64String(LifecycleReportBuilder.Online(machineId, "ipc", session, boot, connection).ToByteArray()), null, out _));
        int SetAside() => Directory.Exists(outbox.CorruptDirectory) ? Directory.GetFiles(outbox.CorruptDirectory).Length : 0;

        // A disk image prepared in the lab still holds the lab machine's undelivered event. The broker
        // closes the connection of an agent that publishes on another device's topic, so it is never sent.
        Queue("LAB-MACHINE-0001", 1);
        Queue("HW-LIFECYCLE-TEST-0001", 2);
        var mqtt = new FakeMqtt();
        var journal = new RecoveryJournal();
        var service = NewService(paths, session, mqtt, new ShutdownSignalMonitor(false), journal);
        Assert.Equal(1, await service.FlushOutboxAsync(CancellationToken.None));
        Assert.Equal(new[] { MqttTopics.Events("HW-LIFECYCLE-TEST-0001") }, mqtt.Published.Select(p => p.Topic).ToArray());
        Assert.Equal(0, service.PendingEvents);
        Assert.Equal(1, SetAside());
        var notice = Assert.Single(journal.Pending);
        Assert.Equal("outbox", notice.Component);
        Assert.Contains("LAB-MACHINE-0001", notice.Detail);

        // The broker refuses a record (a NotAuthorized PUBACK): it is set aside, not retried.
        Queue("HW-LIFECYCLE-TEST-0001", 3);
        mqtt.RefusePublishes = true;
        Assert.Equal(0, await service.FlushOutboxAsync(CancellationToken.None));
        Assert.Equal(0, service.PendingEvents);
        Assert.Equal(2, SetAside());
        mqtt.RefusePublishes = false;

        // A failed publish while the connection stays up is retried as before.
        Queue("HW-LIFECYCLE-TEST-0001", 4);
        mqtt.FailPublishes = true;
        for (int i = 0; i < 5; i++) Assert.Equal(0, await service.FlushOutboxAsync(CancellationToken.None));
        Assert.Equal(1, service.PendingEvents);
        mqtt.FailPublishes = false;
        Assert.Equal(1, await service.FlushOutboxAsync(CancellationToken.None));

        // A record whose publish ends the connection each time is set aside after the third attempt,
        // so it no longer knocks every reconnect down.
        Queue("HW-LIFECYCLE-TEST-0001", 5);
        mqtt.DropConnectionOnPublish = true;
        for (int attempt = 1; attempt <= DurableRecordQueue.MaxConsumerFailures; attempt++)
        {
            mqtt.Connected = true; // reconnected
            Assert.Equal(0, await service.FlushOutboxAsync(CancellationToken.None));
            Assert.Equal(attempt < DurableRecordQueue.MaxConsumerFailures ? 1 : 0, service.PendingEvents);
        }
        Assert.Equal(3, SetAside());
    }

    [Fact]
    public async Task AuditOutbox_KeepsPlcWriteAuditsAcrossARestart_AndDeliversThemAfterTheLifecycleEvents()
    {
        var paths = AgentPaths.ForRoot(_root);
        var session = new AgentSession("session-audit", "1.0.0");
        var mqtt = new FakeMqtt { FailPublishes = true };
        var first = NewService(paths, session, mqtt, new ShutdownSignalMonitor(false));
        var auditor = new Heimdall.Agent.Daemon.Infrastructure.Plc.PlcWriteAuditor(first, () => "HW-LIFECYCLE-TEST-0001", NullLogger.Instance);
        var at = DateTimeOffset.Parse("2026-11-25T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(auditor.Record(new("line-control", "plc.write", "cx-1", "nCommand", "7", "accepted", null, at, "MAIN.fbBridge.stCommand.nCommand")));
        Assert.True(auditor.Record(new("line-control", "plc.write", "opc-1", "x", "1", "refused", "PLC writes are not supported by the agent's opcua driver", at)));
        Assert.Equal(0, await first.FlushOutboxAsync(CancellationToken.None));
        Assert.Equal(2, first.PendingAuditEvents);

        // The agent restarts before the broker took them: they are still on disk, and go out after the lifecycle events.
        var lifecycle = new DurableRecordQueue(paths.EventOutboxDirectory, "event_", "outbox");
        Assert.NotNull(lifecycle.TryEnqueue(Convert.ToBase64String(
            LifecycleReportBuilder.Online("HW-LIFECYCLE-TEST-0001", "ipc", session, BootInfoProvider.Read(), 1).ToByteArray()), null, out _));
        mqtt.FailPublishes = false;
        var second = NewService(paths, session, mqtt, new ShutdownSignalMonitor(false));
        Assert.Equal(2, second.PendingAuditEvents);
        Assert.Equal(3, await second.FlushOutboxAsync(CancellationToken.None));
        Assert.Equal(0, second.PendingAuditEvents);

        var events = mqtt.Events();
        Assert.Equal(new[] { LifecycleContract.Source, "AgentPlcWrite", "AgentPlcWrite" }, events.Select(e => e.Event.Source).ToArray());
        Assert.All(mqtt.Published, p => Assert.Equal(MqttTopics.Events("HW-LIFECYCLE-TEST-0001"), p.Topic));
        var (accepted, payload) = events[1];
        Assert.Equal("Info", accepted.Level);
        // The backend keeps the message text, so it carries every field.
        Assert.Equal("plc.write accepted: plugin 'line-control' cx-1/nCommand = 7 (MAIN.fbBridge.stCommand.nCommand)", accepted.Message);
        Assert.Equal(at, accepted.Timestamp.ToDateTimeOffset());
        Assert.Equal("heimdall.plc-write/1", payload["schema"]!.GetValue<string>());
        Assert.Equal("accepted", payload["outcome"]!.GetValue<string>());
        var refused = events[2].Event;
        Assert.Equal("Warning", refused.Level);
        Assert.Contains("plc.write refused: plugin 'line-control' opc-1/x = 1: PLC writes are not supported", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AuditOutbox_WhenFull_RefusesNewRecords_AndThePlcWriteAuditFailsClosed()
    {
        // Security review r8 F9: with the broker blocked the outbox fills up; a PLC write must then be refused (the
        // auditor's CanRecord gates every write), and a record must never be stored by dropping an older one.
        var paths = AgentPaths.ForRoot(_root);
        var service = NewService(paths, new AgentSession("session-audit-full", "1.0.0"), new FakeMqtt { FailPublishes = true }, new ShutdownSignalMonitor(false));
        service.AuditOutboxQuotaBytes = 40 * 1024;
        var auditor = new Heimdall.Agent.Daemon.Infrastructure.Plc.PlcWriteAuditor(service, () => "HW-LIFECYCLE-TEST-0001", NullLogger.Instance);
        var at = DateTimeOffset.Parse("2026-11-26T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Heimdall.Agent.Daemon.Infrastructure.Plc.PlcWriteAuditRecord Accepted(int i) =>
            new("line-control", "plc.command", "cx-1", "stCommand", $"command {i}, params [0, 0, 0, 0]", "accepted", null, at, "MAIN.fbBridge.stCommand", (uint)i);

        Assert.True(auditor.CanRecord(out _));
        int recorded = 0;
        while (auditor.CanRecord(out _) && recorded < 1000) Assert.True(auditor.Record(Accepted(++recorded)));
        Assert.InRange(recorded, 1, 999);
        Assert.False(auditor.CanRecord(out var reason));
        Assert.Contains("audit outbox is full", reason, StringComparison.Ordinal);

        // Records still arriving (a write made before the outbox filled) take the reserve, then are refused, never evicting.
        int stored = recorded;
        for (int i = 0; i < 100; i++)
        {
            if (!auditor.Record(Accepted(++recorded))) break;
            stored++;
        }
        Assert.Equal(stored, service.PendingAuditEvents);
        Assert.False(auditor.Record(Accepted(++recorded)));
        Assert.Equal(stored, service.PendingAuditEvents);
    }

    [Fact]
    public void SessionTracker_BacksOffAfterRepeatedShortAbnormalRuns()
    {
        var file = Path.Combine(_root, "session.json");
        var boot = BootInfoProvider.Read();

        for (int run = 1; run <= 4; run++)
        {
            var tracker = new SessionTracker(file);
            tracker.Begin(new AgentSession($"crashloop-{run}"), boot, null); // never completes gracefully
            Assert.Equal(SessionTracker.BackoffFor(run - 1), tracker.StartupBackoff);
        }
        Assert.Equal(TimeSpan.FromSeconds(10), SessionTracker.BackoffFor(3));

        var graceful = new SessionTracker(file);
        graceful.Begin(new AgentSession("calm"), boot, null);
        graceful.CompleteGracefully(new StopInfo { Reason = "service_stop" });
        var next = new SessionTracker(file);
        next.Begin(new AgentSession("after-calm"), boot, null);
        Assert.Equal(TimeSpan.Zero, next.StartupBackoff);
    }

    // ------------------------------------------------------------------ MQTT last will through a real broker

    [Fact]
    public async Task LastWill_IsPublishedByTheBroker_OnAbruptLoss_AndDiscardedOnGracefulDisconnect()
    {
        int port = 19_000 + Random.Shared.Next(0, 900);
        var serverFactory = new MqttServerFactory();
        using var server = serverFactory.CreateMqttServer(serverFactory.CreateServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port).Build());
        await server.StartAsync();

        try
        {
            var factory = new MqttClientFactory();
            using var subscriber = factory.CreateMqttClient();
            var received = new List<MqttApplicationMessage>();
            subscriber.ApplicationMessageReceivedAsync += e => { lock (received) received.Add(e.ApplicationMessage); return Task.CompletedTask; };
            await subscriber.ConnectAsync(factory.CreateClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId("sub").Build());
            await subscriber.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic(MqttTopics.EventsWildcard).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());

            var agentClient = new MqttAgentClient(NullLogger<MqttAgentClient>.Instance, new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()));
            var session = new AgentSession("will-session");
            int connection = 0;
            agentClient.ConfigureLastWill(MqttTopics.Events("HW-WILL-0001"), () =>
                LifecycleReportBuilder.ConnectionLost("HW-WILL-0001", "ipc-will", session, BootInfoProvider.Read(), ++connection).ToByteArray());

            async Task<IMqttClient> ConnectAgentLike(string clientId)
            {
                var builder = factory.CreateClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId(clientId).WithCleanSession();
                agentClient.ApplyLastWill(builder, "test-agent-key");
                var client = factory.CreateMqttClient();
                await client.ConnectAsync(builder.Build());
                return client;
            }

            // Graceful: normal DISCONNECT, the broker must drop the will.
            var graceful = await ConnectAgentLike("agent-graceful");
            await graceful.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection).Build());
            graceful.Dispose();
            await Task.Delay(500);
            lock (received) Assert.Empty(received);

            // Abrupt: the socket goes away without DISCONNECT (process killed, power cut).
            var abrupt = await ConnectAgentLike("agent-abrupt");
            abrupt.Dispose();
            for (int i = 0; i < 50; i++) { lock (received) if (received.Count > 0) break; await Task.Delay(100); }

            MqttApplicationMessage will;
            lock (received) will = Assert.Single(received);
            Assert.Equal(MqttTopics.Events("HW-WILL-0001"), will.Topic);
            Assert.Contains(will.UserProperties, p => p.Name == "x-agent-key" && p.ReadValueAsString() == "test-agent-key");
            var message = AgentEventMessage.Parser.ParseFrom(will.Payload.ToArray());
            Assert.Equal("connection_lost", JsonNode.Parse(message.PayloadJson)!["phase"]!.GetValue<string>());
            Assert.Equal("will-session", JsonNode.Parse(message.PayloadJson)!["sessionId"]!.GetValue<string>());
        }
        finally
        {
            await server.StopAsync();
        }
    }

    // ------------------------------------------------------------------ backend ingestion

    private async Task<ClientPc> SeedPcAsync(string machineId, string mac)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pc = new ClientPc { Id = Guid.NewGuid(), Name = machineId, Hostname = machineId, MachineIdentifier = machineId, MacAddress = mac, LastOnline = DateTimeOffset.UtcNow };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();
        return pc;
    }

    private (List<AgentEvent> Events, JsonObject? Lifecycle, List<MalformedTelemetryRecord> Quarantine) Read(string machineId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pc = db.ClientPcs.AsNoTracking().FirstOrDefault(p => p.MachineIdentifier == machineId);
        var events = pc == null ? new List<AgentEvent>() : db.AgentEvents.AsNoTracking().Where(e => e.ClientPcId == pc.Id).OrderBy(e => e.Timestamp).ToList();
        var lifecycle = pc?.SystemMetadata != null ? JsonNode.Parse(pc.SystemMetadata.RootElement.GetRawText())?[AgentLifecycleIngestor.MetadataKey] as JsonObject : null;
        var quarantine = db.MalformedTelemetryRecords.AsNoTracking().Where(q => q.SourceIdentifier == machineId).ToList();
        return (events, lifecycle, quarantine);
    }

    private static PreviousRunAssessment PowerLoss() => new()
    {
        Classification = C.UnexpectedShutdown,
        Cause = "power_loss_or_reset",
        Initiator = "none",
        Reason = "the OS logged an unexpected shutdown",
        SessionId = "old-session",
        DowntimeSeconds = 412
    };

    [Fact]
    public async Task Backend_KeepsAPlcWriteAudit_AsAnAgentEvent_WithEveryFieldInItsMessage()
    {
        const string machineId = "HW-PLCWRITE-AUDIT-01";
        await SeedPcAsync(machineId, "AA:BB:CC:11:22:09");
        using var scope = _factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<ITelemetryIngestionService>();
        var at = DateTimeOffset.Parse("2026-11-25T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var audit = Heimdall.Agent.Daemon.Infrastructure.Plc.PlcWriteAuditReport.Build(machineId, "ipc-01",
            new("line-control", "plc.command", "cx-1", "stCommand", "command 7, params [1.5]", "refused",
                "the bridge has not taken request 4 yet", at, "MAIN.fbBridge.stCommand", null, 3));

        Assert.True(await ingestion.ProcessAgentEventAsync(AgentEventMessage.Parser.ParseFrom(audit.ToByteArray())));

        var evt = Assert.Single(Read(machineId).Events);
        Assert.Equal("AgentPlcWrite", evt.Source);
        Assert.Equal("Warning", evt.Level);
        Assert.Equal(at.UtcDateTime, evt.Timestamp); // DateTime equality compares ticks
        Assert.Equal("plc.command refused: plugin 'line-control' cx-1/stCommand = command 7, params [1.5] (MAIN.fbBridge.stCommand): " +
                     "the bridge has not taken request 4 yet [3 rate-limited refusals before this one were not recorded one by one]", evt.Message);
    }

    [Fact]
    public async Task Backend_IngestsLifecycleReports_PersistsEventAndState_DeduplicatesAndKeepsStateAcrossSystemInfo()
    {
        const string machineId = "HW-LIFECYCLE-INGEST-01";
        const string mac = "AA:BB:CC:11:22:01";
        await SeedPcAsync(machineId, mac);
        using var scope = _factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<ITelemetryIngestionService>();

        var session = new AgentSession("new-session", "1.0.0");
        var boot = BootInfoProvider.Read();
        var started = LifecycleReportBuilder.Started(machineId, "ipc-01", session, boot, PowerLoss(), Array.Empty<RecoveryNotice>());

        // Over the wire and back, exactly as the broker delivers it.
        Assert.True(await ingestion.ProcessAgentEventAsync(AgentEventMessage.Parser.ParseFrom(started.ToByteArray())));
        Assert.True(await ingestion.ProcessAgentEventAsync(started)); // QoS 1 redelivery

        var (events, lifecycle, _) = Read(machineId);
        var evt = Assert.Single(events);
        Assert.Equal(AgentLifecycleIngestor.Source, evt.Source);
        Assert.Equal("Critical", evt.Level);
        Assert.Contains("unexpected_shutdown", evt.Message);
        Assert.Equal("online", lifecycle!["State"]!.GetValue<string>());
        Assert.Equal("unexpected_shutdown", lifecycle["PreviousRunClassification"]!.GetValue<string>());
        Assert.Equal("new-session", lifecycle["SessionId"]!.GetValue<string>());

        // A late last will of the OLD session must not mark the running agent offline.
        var oldWill = LifecycleReportBuilder.ConnectionLost(machineId, "ipc-01", new AgentSession("old-session"), boot, 1);
        oldWill.Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(-10)); // a will is built when its connection was opened
        Assert.True(await ingestion.ProcessAgentEventAsync(oldWill));
        Assert.Equal("online", Read(machineId).Lifecycle!["State"]!.GetValue<string>());

        // The next system_info report replaces system_metadata but keeps the server-written lifecycle state.
        var report = new SystemInfoRequest { Hostname = "ipc-01", MachineIdentifier = machineId, MacAddress = mac, LastOnline = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow) };
        report.Components.Add(new InventoryComponent { Name = "Software", Technology = "Agent", Type = "software", DataJson = "{\"OsVersion\":\"Windows 10 IoT\",\"IPAddress\":\"10.0.0.7\"}" });
        Assert.True((await ingestion.ProcessSystemInfoAsync(report)).Success);
        Assert.Equal("new-session", Read(machineId).Lifecycle!["SessionId"]!.GetValue<string>());

        var stopping = LifecycleReportBuilder.Stopping(machineId, "ipc-01", session, boot,
            new StopInfo { Reason = "os_restart", Initiator = "user", InitiatedBy = @"PLANT\jdoe", Signal = "SERVICE_CONTROL_SHUTDOWN" });
        Assert.True(await ingestion.ProcessAgentEventAsync(stopping));
        var after = Read(machineId);
        Assert.Equal(3, after.Events.Count);
        Assert.Equal("stopped", after.Lifecycle!["State"]!.GetValue<string>());
        Assert.Equal("os_restart", after.Lifecycle["LastStopReason"]!.GetValue<string>());
        Assert.Equal("user", after.Lifecycle["LastStopInitiator"]!.GetValue<string>());

        var will = LifecycleReportBuilder.ConnectionLost(machineId, "ipc-01", new AgentSession("next-session"), boot, 1);
        Assert.True(await ingestion.ProcessAgentEventAsync(will));
        Assert.Equal("offline", Read(machineId).Lifecycle!["State"]!.GetValue<string>());
    }

    [Fact]
    public async Task Backend_QuarantinesInvalidLifecycleReports_AndReportsForUnknownDevices()
    {
        const string machineId = "HW-LIFECYCLE-INGEST-02";
        await SeedPcAsync(machineId, "AA:BB:CC:11:22:02");
        using var scope = _factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<ITelemetryIngestionService>();

        AgentEventMessage Bad(string payload, string eventId) => new()
        {
            MachineIdentifier = machineId,
            EventId = eventId,
            Source = "AgentLifecycle",
            Level = "Info",
            Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
            PayloadJson = payload
        };

        Assert.False(await ingestion.ProcessAgentEventAsync(Bad("{not json", "bad-1")));
        Assert.False(await ingestion.ProcessAgentEventAsync(Bad("{\"schema\":\"heimdall.lifecycle/1\",\"phase\":\"exploded\",\"sessionId\":\"s\"}", "bad-2")));
        Assert.False(await ingestion.ProcessAgentEventAsync(Bad("{\"schema\":\"heimdall.lifecycle/1\",\"phase\":\"started\",\"sessionId\":\"s\",\"previous\":{\"classification\":\"gremlins\"}}", "bad-3")));
        Assert.False(await ingestion.ProcessAgentEventAsync(Bad("{\"schema\":\"other/9\",\"phase\":\"online\",\"sessionId\":\"s\"}", "bad-4")));

        var (events, _, quarantine) = Read(machineId);
        Assert.Empty(events);
        Assert.Equal(4, quarantine.Count);
        Assert.All(quarantine, q => Assert.Equal(AgentLifecycleIngestor.QuarantineChannel, q.IngestionChannel));

        var unknown = LifecycleReportBuilder.Started("HW-NEVER-SEEN-0001", "ghost", new AgentSession(), BootInfoProvider.Read(), PowerLoss(), Array.Empty<RecoveryNotice>());
        Assert.False(await ingestion.ProcessAgentEventAsync(unknown));
        Assert.Single(Read("HW-NEVER-SEEN-0001").Quarantine);

        // Timestamps from a broken agent clock are not trusted.
        var future = LifecycleReportBuilder.Started(machineId, "ipc-02", new AgentSession("clock"), BootInfoProvider.Read(), PowerLoss(), Array.Empty<RecoveryNotice>());
        future.Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddYears(3));
        Assert.True(await ingestion.ProcessAgentEventAsync(future));
        Assert.True(Read(machineId).Events.Single().Timestamp < DateTime.UtcNow.AddMinutes(1));
    }
}
