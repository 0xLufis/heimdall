namespace Heimdall.Agent.Daemon.Lifecycle;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Mqtt;
using Heimdall.Shared.Protos;
using Heimdall.Contracts.Sanitization;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>What the rest of the agent needs from the lifecycle report.</summary>
public interface IAgentLifecycle
{
    string SessionId { get; }

    /// <summary>Delay before the collectors start, because recent runs kept ending abnormally right after start.</summary>
    TimeSpan StartupBackoff { get; }

    /// <summary>How the previous run ended (null until it has been classified).</summary>
    PreviousRunAssessment? PreviousRun { get; }

    /// <summary>Called after a report reached the broker: the device is known to the server, lifecycle events may follow.</summary>
    void MarkReportDelivered();

    /// <summary>Records a stop the agent decided on itself (supervised restart, update) before carrying it out.</summary>
    void RecordStopIntent(StopInfo intent);
}

/// <summary>
/// The agent's durable outbox for its own audit events (contract per event source, e.g. "heimdall.plc-write/1"):
/// queued on disk (<c>&lt;state&gt;/audit-outbox</c>) and published on the device's <c>events</c> topic by
/// <see cref="AgentLifecycleService"/> after the lifecycle events, so an audit record survives a crash or a broker
/// outage. Bounded by <see cref="AgentLifecycleService.AuditOutboxMaxBytes"/>: a full outbox refuses new records rather
/// than dropping queued ones (an audit record is never lost to make room), and low-priority events are refused beyond
/// half of it; kept apart
/// from the lifecycle outbox so audit records can never push lifecycle reports out.
/// </summary>
public interface IAgentAuditOutbox
{
    /// <summary>
    /// Queues an event durably; false when it could not be stored (disk, size) or, for a non-<paramref name="priority"/>
    /// event, when the outbox is already half full (so low-value records can never push important ones out). Never throws.
    /// </summary>
    bool EnqueueAudit(AgentEventMessage message, bool priority = true);

    /// <summary>
    /// Whether a priority record of usual size (<see cref="AgentLifecycleService.AuditRecordReserveBytes"/>) can still be
    /// queued. An action that must be audited (a PLC write) is refused when not, before anything is done (fail closed).
    /// </summary>
    bool HasRoomForAudit(out string? reason);
}

/// <summary>
/// Produces the lifecycle / power report (contract "heimdall.lifecycle/1", see system_info.proto):
/// <list type="bullet">
/// <item>start: classifies how the previous run ended from the durable session marker, the crash record,
/// the OS boot identity and OS shutdown evidence, and queues a "started" report in a durable outbox
/// (so it survives a crash before it could be sent);</item>
/// <item>connect: registers the MQTT Last Will ("connection_lost") for the case no goodbye is possible;</item>
/// <item>run: refreshes the session marker, delivers the outbox, reports reconnects ("online");</item>
/// <item>graceful stop: records why and by whom (service control STOP vs SHUTDOWN, SIGTERM while systemd
/// is "stopping"), sets the clean-shutdown flag durably first, then sends the "stopping" goodbye with a
/// short bound and disconnects normally so the broker discards the Last Will.</item>
/// </list>
/// Registered as the first hosted service, so it starts first and stops last.
/// </summary>
public sealed class AgentLifecycleService : BackgroundService, IAgentLifecycle, IAgentAuditOutbox
{
    /// <summary>Largest size of the audit outbox on disk; a full outbox refuses new records (none is dropped).</summary>
    public const long AuditOutboxMaxBytes = 4L * 1024 * 1024;

    /// <summary>Room kept for one audit record when an audited action asks whether it may go ahead (a record is ~2 KiB).</summary>
    public const long AuditRecordReserveBytes = 16 * 1024;

    /// <summary>The audit outbox's quota in bytes (<see cref="AuditOutboxMaxBytes"/>; tests make it smaller).</summary>
    public long AuditOutboxQuotaBytes { get; set; } = AuditOutboxMaxBytes;

    public static readonly TimeSpan GoodbyeTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan EvidenceTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DeliveryGateFallback = TimeSpan.FromSeconds(30);

    private readonly ILogger<AgentLifecycleService> _logger;
    private readonly AgentSession _session;
    private readonly IMqttAgentClient _mqtt;
    private readonly IMachineIdentity _identity;
    private readonly IHostApplicationLifetime? _hostLifetime;
    private readonly ShutdownSignalMonitor _signals;
    private readonly CrashRecorder _crashRecorder;
    private readonly IRecoveryJournal _journal;
    private readonly IOsShutdownEvidenceProvider _evidence;
    private readonly IConfigurationService _config;
    private readonly IServiceProvider? _services;
    private readonly SessionTracker _tracker;
    private readonly DurableRecordQueue _outbox;
    private readonly DurableRecordQueue _auditOutbox;
    private readonly string _hostname;

    private PreviousRunContext? _previousContext;
    private BootInfo _boot;
    private int _stopping;
    private Task _goodbye = Task.CompletedTask;
    private int _connectionCount;
    private int _deliveryGateOpen;
    private DateTimeOffset _firstConnectedAt = DateTimeOffset.MaxValue;
    private bool _wasConnected;
    private long _eventsDelivered;
    private int _startReportAttempted;

    public AgentLifecycleService(
        ILogger<AgentLifecycleService> logger,
        AgentPaths paths,
        AgentSession session,
        IMqttAgentClient mqtt,
        IMachineIdentity identity,
        ShutdownSignalMonitor signals,
        CrashRecorder crashRecorder,
        IRecoveryJournal journal,
        IOsShutdownEvidenceProvider evidence,
        IConfigurationService config,
        IHostApplicationLifetime? hostLifetime = null,
        IServiceProvider? services = null)
    {
        _logger = logger;
        _session = session;
        _mqtt = mqtt;
        _identity = identity;
        _signals = signals;
        _crashRecorder = crashRecorder;
        _journal = journal;
        _evidence = evidence;
        _config = config;
        _hostLifetime = hostLifetime;
        _services = services;
        _tracker = new SessionTracker(paths.SessionMarkerFile);
        _outbox = new DurableRecordQueue(paths.EventOutboxDirectory, "event_", "outbox", logger, journal);
        _auditOutbox = new DurableRecordQueue(paths.AuditOutboxDirectory, "audit_", "audit outbox", logger, journal);
        _hostname = StringSanitizer.ToSafeToken(Environment.MachineName, "endpoint");
        _boot = BootInfoProvider.Read();
    }

    public string SessionId => _session.SessionId;
    public TimeSpan StartupBackoff => _tracker.StartupBackoff;
    public PreviousRunAssessment? PreviousRun { get; private set; }
    public SessionMarker? CurrentMarker => _tracker.Current;
    public int PendingEvents => _outbox.Count;
    /// <summary>Audit events waiting for delivery.</summary>
    public int PendingAuditEvents => _auditOutbox.Count;
    public long EventsDelivered => Interlocked.Read(ref _eventsDelivered);

    private string MachineId => _identity.MachineIdentifier;

    public void MarkReportDelivered() => Interlocked.Exchange(ref _deliveryGateOpen, 1);

    public void RecordStopIntent(StopInfo intent) => _tracker.RecordIntent(intent);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var crash = _crashRecorder.ReadPrevious(out var crashLoad);
            if (crashLoad.PrimaryWasDamaged)
            {
                _logger.LogWarning("Crash record {File} of the previous run is {Defect}; ignoring it.", _crashRecorder.FilePath,
                    RecoveryNotice.DefectName(crashLoad.PrimaryDefect));
            }

            _previousContext = _tracker.Begin(_session, _boot, crash);
            if (_tracker.StartupBackoff > TimeSpan.Zero)
            {
                _logger.LogWarning("The last {Count} runs ended abnormally shortly after start; delaying the collectors by {Delay}.",
                    _tracker.Current?.ConsecutiveAbnormalStarts, _tracker.StartupBackoff);
            }
        }
        catch (Exception ex)
        {
            // The lifecycle report must never be the reason the agent does not start.
            _logger.LogError(ex, "Could not read or write the session marker; previous-run classification is unavailable.");
            _previousContext = new PreviousRunContext(null, true, null, ex.Message);
        }

        try
        {
            _mqtt.ConfigureLastWill(MqttTopics.Events(MachineId), () =>
                LifecycleReportBuilder.ConnectionLost(MachineId, _hostname, _session, _boot, Interlocked.Increment(ref _connectionCount)).ToByteArray());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not register the MQTT last will.");
        }

        _hostLifetime?.ApplicationStopping.Register(OnStopping);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        try
        {
            ClassifyAndQueueStartReport();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build the start report.");
        }
        Volatile.Write(ref _startReportAttempted, 1);

        var nextHeartbeat = DateTimeOffset.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow >= nextHeartbeat)
                {
                    _boot = _boot with { UptimeMs = Environment.TickCount64 };
                    _tracker.Heartbeat(_boot);
                    nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(_config.Config.SessionHeartbeatSeconds, 5, 3600));
                }

                bool connected = _mqtt.IsConnected;
                if (connected && _firstConnectedAt == DateTimeOffset.MaxValue) _firstConnectedAt = DateTimeOffset.UtcNow;
                if (connected && !_wasConnected && _eventsDelivered > 0)
                {
                    Enqueue(LifecycleReportBuilder.Online(MachineId, _hostname, _session, _boot, _connectionCount));
                }
                _wasConnected = connected;

                QueueRecoveryNotices();

                bool gateOpen = Volatile.Read(ref _deliveryGateOpen) == 1 || DateTimeOffset.UtcNow - _firstConnectedAt >= DeliveryGateFallback;
                if (connected && gateOpen && (_outbox.Count > 0 || _auditOutbox.Count > 0))
                {
                    await FlushOutboxAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lifecycle loop iteration failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Classifies the previous run and queues the "started" report durably.</summary>
    public PreviousRunAssessment ClassifyAndQueueStartReport()
    {
        var context = _previousContext ?? new PreviousRunContext(null, false, null, null);
        var since = context.Marker != null ? PreviousRunClassifier.EvidenceWindowStart(context.Marker) : DateTimeOffset.UtcNow - TimeSpan.FromDays(7);

        IReadOnlyList<OsEvidence> evidence = Array.Empty<OsEvidence>();
        if (context.Marker != null && !(context.Marker.CleanShutdown && PreviousRunClassifier.IsSameBoot(context.Marker, _boot)))
        {
            // Only consult the OS when the previous run did not end in a plain service stop.
            evidence = _evidence.Collect(since, EvidenceTimeout);
        }

        var assessment = PreviousRunClassifier.Classify(context.Marker, context.MarkerDamaged, _boot, context.Crash, evidence,
            _session.AgentVersion, DateTimeOffset.UtcNow);
        PreviousRun = assessment;

        var recoveries = _journal.Pending;
        if (Enqueue(LifecycleReportBuilder.Started(MachineId, _hostname, _session, _boot, assessment, recoveries)))
        {
            _journal.Acknowledge(recoveries.Select(r => r.Id)); // they now travel in the durable outbox
        }
        Volatile.Write(ref _startReportAttempted, 1);
        if (context.Crash != null) _crashRecorder.Clear();

        var level = assessment.Level == "Info" ? LogLevel.Information : LogLevel.Warning;
        _logger.Log(level, "Previous agent run: {Classification} {Cause} (initiator {Initiator}{By}) - {Reason}",
            assessment.Classification, assessment.Cause ?? string.Empty, assessment.Initiator,
            assessment.InitiatedBy != null ? ", by " + assessment.InitiatedBy : string.Empty, assessment.Reason);
        return assessment;
    }

    /// <summary>
    /// Queues the recovery notices recorded since the start report (a spool or outbox record set aside, a
    /// damaged state file restored) as a "recovered" lifecycle report, so they reach the backend within seconds
    /// instead of with the next start, which on a plant PC can be weeks away; they are acknowledged once they
    /// are in the durable outbox. Returns the number queued.
    /// </summary>
    public int QueueRecoveryNotices()
    {
        if (Volatile.Read(ref _startReportAttempted) == 0) return 0; // the start report takes the ones pending at start
        var pending = _journal.Pending;
        if (pending.Count == 0) return 0;

        if (!Enqueue(LifecycleReportBuilder.Recovered(MachineId, _hostname, _session, _boot, pending))) return 0;
        _journal.Acknowledge(pending.Select(r => r.Id)); // they now travel in the durable outbox
        return pending.Count;
    }

    /// <summary>
    /// Publishes queued lifecycle events oldest-first on this agent's own events topic, then the queued audit
    /// events (<see cref="IAgentAuditOutbox"/>); stops at the first failed delivery. Returns the number delivered.
    /// <para>
    /// A record that can never be delivered is set aside (moved to <c>corrupt/</c> and reported) instead
    /// of blocking the queue: one recorded under another machine identifier (board replaced, disk image
    /// cloned with its outbox), one the broker refuses, and one whose publish ended the connection
    /// <see cref="DurableRecordQueue.MaxConsumerFailures"/> times in a row. The broker closes the connection
    /// of an agent that publishes on another device's topic, so such a record used to knock every
    /// reconnect down again.
    /// </para>
    /// </summary>
    public async Task<int> FlushOutboxAsync(CancellationToken cancellationToken)
    {
        var (delivered, complete) = await FlushQueueAsync(_outbox, "lifecycle event", cancellationToken);
        // Audit events go after the lifecycle events, and only when those all went out (same order as they were made).
        if (complete) delivered += (await FlushQueueAsync(_auditOutbox, "audit event", cancellationToken)).Delivered;
        return delivered;
    }

    /// <summary>Publishes one durable queue of events (see <see cref="FlushOutboxAsync"/>); whether it was emptied.</summary>
    private async Task<(int Delivered, bool Complete)> FlushQueueAsync(DurableRecordQueue queue, string what, CancellationToken cancellationToken)
    {
        int delivered = 0;
        bool complete = true;
        var setAside = new List<string>();
        string machineId = MachineId;
        foreach (var file in queue.ListFiles())
        {
            var record = queue.Read(file);
            if (!record.IsValid)
            {
                if (record.Defect is FileDefect.Missing or FileDefect.Unreadable) continue;
                SetAside(file, record.Defect, record.Detail ?? "damaged record");
                continue;
            }

            byte[] bytes;
            AgentEventMessage message;
            try
            {
                bytes = Convert.FromBase64String(record.Payload!);
                message = AgentEventMessage.Parser.ParseFrom(bytes);
            }
            catch (Exception ex) when (ex is FormatException or InvalidProtocolBufferException)
            {
                SetAside(file, FileDefect.Malformed, ex.Message);
                continue;
            }

            if (!string.Equals(MqttTopics.SanitizeIdentifier(message.MachineIdentifier), MqttTopics.SanitizeIdentifier(machineId), StringComparison.Ordinal))
            {
                // Not this device's event: it must not be published on another device's topic, and
                // re-labelling it would attribute another machine's history to this one.
                SetAside(file, FileDefect.Invalid,
                    $"event {message.EventId} was recorded for machine identifier {message.MachineIdentifier}; this agent reports as {machineId}");
                continue;
            }

            var status = await _mqtt.PublishRawWithStatusAsync(MqttTopics.Events(machineId), bytes, 1, cancellationToken);
            if (status == MqttPublishStatus.Refused)
            {
                SetAside(file, FileDefect.Invalid, $"event {message.EventId} was refused by the broker");
                continue;
            }

            if (status != MqttPublishStatus.Delivered)
            {
                // A publish that ends the connection (the broker closes it instead of answering) is
                // retried on the next connection, but not forever.
                if (!_mqtt.IsConnected && queue.RegisterConsumerFailure(file))
                {
                    SetAside(file, FileDefect.Invalid,
                        $"event {message.EventId}: the connection was lost while publishing it {DurableRecordQueue.MaxConsumerFailures} times in a row");
                }
                complete = false;
                break;
            }

            queue.Remove(file);
            delivered++;
            Interlocked.Increment(ref _eventsDelivered);
        }

        if (setAside.Count > 0)
        {
            _journal.Record(new RecoveryNotice
            {
                Component = "outbox",
                File = queue.Directory,
                Defect = "invalid",
                RecoveredFrom = "skipped",
                Severity = "Warning",
                Detail = setAside.Count == 1
                    ? $"1 {what} could not be delivered and was moved to {DurableRecordQueue.CorruptDirectoryName}/: {setAside[0]}"
                    : $"{setAside.Count} {what}s could not be delivered and were moved to {DurableRecordQueue.CorruptDirectoryName}/ (first: {setAside[0]})"
            });
        }
        return (delivered, complete);

        void SetAside(string file, FileDefect defect, string detail)
        {
            queue.SetAside(file, defect, detail);
            setAside.Add(detail);
        }
    }

    public bool HasRoomForAudit(out string? reason)
    {
        reason = null;
        if (_auditOutbox.TotalBytes + AuditRecordReserveBytes <= AuditOutboxQuotaBytes) return true;
        reason = "the agent's audit outbox is full (the broker has not taken the queued records), so the write could not be audited";
        return false;
    }

    public bool EnqueueAudit(AgentEventMessage message, bool priority = true)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!priority && _auditOutbox.TotalBytes >= AuditOutboxQuotaBytes / 2)
        {
            _logger.LogWarning("Audit outbox is half full; audit event {EventId} ({Message}) is kept in the agent log only.", message.EventId, message.Message);
            return false;
        }
        string payload = Convert.ToBase64String(message.ToByteArray());
        // Never evict a queued audit record to make room (security review r8 F9): a full outbox refuses the new one.
        if (_auditOutbox.TotalBytes + payload.Length + 1024 > AuditOutboxQuotaBytes)
        {
            _logger.LogError("Audit outbox is full; audit event {EventId} ({Message}) is kept in the agent log only.", message.EventId, message.Message);
            return false;
        }
        if (_auditOutbox.TryEnqueue(payload, AuditOutboxQuotaBytes, out var error) == null)
        {
            _logger.LogWarning("Could not queue audit event {EventId}: {Error}", message.EventId, error);
            return false;
        }
        return true;
    }

    private bool Enqueue(AgentEventMessage message)
    {
        if (_outbox.TryEnqueue(Convert.ToBase64String(message.ToByteArray()), 8L * 1024 * 1024, out var error) == null)
        {
            _logger.LogWarning("Could not queue lifecycle event {EventId}: {Error}", message.EventId, error);
            return false;
        }
        return true;
    }

    /// <summary>
    /// First thing in a graceful stop (ApplicationStopping): decide why we stop, persist the clean flag
    /// with that reason, then start the goodbye so it races ahead of the other services stopping.
    /// </summary>
    private void OnStopping()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 1) return;

        // A POSIX signal handler of the host lifetime calls StopApplication (and so this callback) on
        // the signal thread, possibly before our own handler recorded which signal it was. A short
        // hop off that thread lets every handler of the signal run first.
        _goodbye = Task.Run(async () =>
        {
            await Task.Delay(SignalSettleDelay);
            StopInfo stop;
            try
            {
                stop = ResolveStop();
                _tracker.CompleteGracefully(stop);
                _logger.LogInformation("Agent stopping: {Reason} (initiator {Initiator}, via {Signal})", stop.Reason, stop.Initiator, stop.Signal);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record the stop reason.");
                return;
            }
            await SendGoodbyeAsync(stop);
        });
    }

    /// <summary>Time given to the remaining handlers of a stop signal before the stop reason is resolved.</summary>
    public static readonly TimeSpan SignalSettleDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>Upper bound for the whole stop path: reason, clean flag, goodbye.</summary>
    public static readonly TimeSpan StopPathTimeout = TimeSpan.FromSeconds(5);

    private StopInfo ResolveStop()
    {
        string? signal = _signals.LastSignal;

        string? faultDetail = null;
        try
        {
            var faulted = _services?.GetServices<IHostedService>().OfType<BackgroundService>()
                .FirstOrDefault(s => !ReferenceEquals(s, this) && s.ExecuteTask?.IsFaulted == true);
            if (faulted?.ExecuteTask?.Exception is { } failure)
            {
                var inner = failure.InnerExceptions.Count == 1 ? failure.InnerExceptions[0] : failure;
                _crashRecorder.Record(inner, "background_service", terminating: false);
                faultDetail = $"{faulted.GetType().Name} failed: {inner.GetType().Name}: {inner.Message}";
            }
        }
        catch (Exception ex)
        {
            // Diagnostics only: a failure inspecting other services must not change the stop classification.
            _logger.LogDebug(ex, "Inspecting faulted background services failed");
        }

        var intent = _tracker.Current?.PendingIntent;
        if (signal == null && faultDetail == null && intent != null)
        {
            intent.Signal = LifecycleContract.Signal.Intent;
            intent.AtUtc = DateTimeOffset.UtcNow;
            return intent;
        }

        string? systemState = null;
        string? systemJobs = null;
        if (signal == LifecycleContract.Signal.SigTerm && OperatingSystem.IsLinux())
        {
            systemState = OsShutdownEvidenceProvider.RunCommand("systemctl", "is-system-running", TimeSpan.FromSeconds(1));
            if (string.Equals(systemState?.Trim(), "stopping", StringComparison.OrdinalIgnoreCase))
            {
                systemJobs = OsShutdownEvidenceProvider.RunCommand("systemctl", "list-jobs --no-legend --no-pager", TimeSpan.FromSeconds(1));
            }
        }

        var stop = StopReasonResolver.Resolve(signal, OperatingSystem.IsWindows(), systemState, systemJobs, faultDetail != null);
        if (faultDetail != null) stop.Detail = faultDetail;
        return stop;
    }

    private async Task SendGoodbyeAsync(StopInfo stop)
    {
        try
        {
            using var timeout = new CancellationTokenSource(GoodbyeTimeout);
            var message = LifecycleReportBuilder.Stopping(MachineId, _hostname, _session, _boot, stop);
            bool sent = await _mqtt.PublishRawAsync(MqttTopics.Events(MachineId), message.ToByteArray(), 1, timeout.Token);
            if (sent) Interlocked.Increment(ref _eventsDelivered);
            else _logger.LogInformation("Stop report not delivered (broker unreachable); the next start reports this stop from the session marker.");
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Stop report not delivered ({Error}); the next start reports this stop from the session marker.", ex.Message);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        OnStopping(); // no-op when ApplicationStopping already ran

        try
        {
            await base.StopAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host's stop deadline passed; the goodbye and disconnect below are still attempted.
        }

        try
        {
            await _goodbye.WaitAsync(StopPathTimeout, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Bounded: shutdown is never delayed by the goodbye.
        }

        try
        {
            // A normal DISCONNECT makes the broker discard the last will ("connection_lost").
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _mqtt.DisconnectGracefullyAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            // Disposal of the client disconnects as well.
            _logger.LogDebug(ex, "Graceful MQTT disconnect on stop failed");
        }
    }
}
