namespace Heimdall.Agent.Daemon.Infrastructure.Supervisor;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Heimdall.Contracts.Diagnostics;

public interface IDaemonSupervisor
{
    /// <summary>True once the supervisor asked the host to stop so the service manager restarts the agent.</summary>
    bool RestartRequested { get; }

    /// <summary>
    /// Stops the agent for a supervised restart: records the stop intent (reason <c>service_restart</c>,
    /// initiator <c>supervisor</c>) so the goodbye report and the next start's classification name it,
    /// then stops the host. <c>Program</c> exits with <see cref="DaemonSupervisorService.SupervisedRestartExitCode"/>
    /// so systemd (<c>Restart=always</c>) and the Windows service recovery actions start it again.
    /// </summary>
    void RequestSupervisedRestart(string detail);

    /// <summary>Checks the memory limit; requests a supervised restart after repeated overruns that a full GC did not fix.</summary>
    bool EvaluateMemoryPressure();

    void GenerateCrashDump(string reason, Exception? ex = null, int exitCode = 1);
    IReadOnlyList<CrashTelemetryReportDto> GetPendingCrashDumps();
    Task<int> FlushPendingCrashTelemetryAsync(string backendUrl, HttpClient? client = null);
    bool CheckMemoryLimit();
}

public sealed class DaemonSupervisorService : IHostedService, IDaemonSupervisor, IDisposable
{
    private readonly ConfigurationService _configService;
    private readonly ILogger<DaemonSupervisorService> _logger;
    private readonly Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? _identity;
    private readonly string _machineIdentifier;
    private readonly string _hostname;
    private readonly RepeatedFailureLog _unobservedLog = new();
    private long _unobservedTaskExceptions;
    private readonly TimeProvider _clock;
    private readonly RepeatedFailureLog _uploadFailures;
    private DateTimeOffset _uploadNotBefore = DateTimeOffset.MinValue;
    private string? _refusedKeyFingerprint;
    private DateTimeOffset _refusedKeyAt;

    /// <summary>Crash reports the backend refused as invalid or too large are moved to this subfolder, not sent again.</summary>
    public const string RejectedDirectoryName = "rejected";

    /// <summary>Refused crash reports kept in <see cref="RejectedDirectoryName"/> (the oldest are deleted).</summary>
    public const int MaxRejectedDumpsKept = 20;

    /// <summary>After the backend refused the agent key, uploads wait for another key or this long.</summary>
    public static readonly TimeSpan RefusedKeyBackoff = TimeSpan.FromHours(1);

    /// <summary>Wait after a 429 without a usable <c>Retry-After</c>.</summary>
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a crash report whose machine identifier no client PC has (404) is kept and sent again: the PC of a
    /// controller that crashed before its first report registered it appears within minutes, a wrong identifier never.
    /// </summary>
    public static readonly TimeSpan UnknownIdentifierRetention = TimeSpan.FromDays(7);
    private readonly string _dumpDirectory;
    private readonly Heimdall.Agent.Daemon.Lifecycle.IAgentLifecycle? _lifecycle;
    private readonly IHostApplicationLifetime? _appLifetime;
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private int _consecutiveMemoryOverruns;
    private int _restartRequested;

    /// <summary>Process exit code of a supervised restart (EX_TEMPFAIL): non-zero, so service managers restart the agent.</summary>
    public const int SupervisedRestartExitCode = 75;

    /// <summary>Consecutive supervisor checks over <c>MaxMemoryMb</c>, each after a full GC, before the agent restarts itself.</summary>
    public const int MemoryOverrunsBeforeRestart = 3;

    /// <param name="identity">
    /// This agent's machine identity, named in crash dumps. Never replaced by the host name (host names are not identities,
    /// SECURITY_AND_COMPLIANCE 3.4): a dump written without one is sent with the identity the agent has then, or without
    /// any (the backend refuses it with 400 and the report is set aside).
    /// </param>
    private readonly AgentRequestCredentials _credentials;

    public DaemonSupervisorService(
        ConfigurationService configService,
        ILogger<DaemonSupervisorService> logger,
        Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? identity = null,
        Heimdall.Agent.Daemon.Infrastructure.Persistence.AgentPaths? paths = null,
        Heimdall.Agent.Daemon.Lifecycle.IAgentLifecycle? lifecycle = null,
        IHostApplicationLifetime? appLifetime = null,
        TimeProvider? clock = null,
        AgentRequestCredentials? credentials = null)
    {
        _credentials = credentials ?? new AgentRequestCredentials(null, configService);
        _configService = configService;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _uploadFailures = new RepeatedFailureLog(clock: _clock);
        // Captured up front: a crash dump is written from an exception handler, possibly in a dying process,
        // which must not enumerate WMI, disks and processes as SystemInfoService.GetSystemInfo does.
        _identity = identity;
        _machineIdentifier = CurrentIdentifier() ?? string.Empty;
        _hostname = Heimdall.Contracts.Sanitization.StringSanitizer.ToSafeToken(Environment.MachineName, "endpoint");
        _lifecycle = lifecycle;
        _appLifetime = appLifetime;
        // Next to the resolved spool: the install directory is read-only under the packaged Linux service.
        _dumpDirectory = paths?.CrashDumpDirectory ?? Path.Combine(AppContext.BaseDirectory, "telemetry_spool", "crash_dumps");

        try
        {
            Directory.CreateDirectory(_dumpDirectory);
        }
        catch (Exception ex)
        {
            // Crash dumps are diagnostics: an unwritable directory must not stop the agent from starting.
            _logger.LogWarning(ex, "Crash dump directory {Directory} is not writable; crash dumps are disabled.", _dumpDirectory);
        }

        // Hook unhandled domain exceptions for post-mortem diagnostics
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_configService.Config.WatchdogEnabled)
        {
            _logger.LogInformation("Daemon supervisor watchdog is disabled via configuration.");
            return Task.CompletedTask;
        }

        _logger.LogInformation("Starting Daemon Supervisor Watchdog. Monitoring memory limit: {Limit}MB", _configService.Config.MaxMemoryMb);
        _cts = new CancellationTokenSource();
        _monitorTask = MonitorLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts != null)
        {
            await _cts.CancelAsync();
            if (_monitorTask != null)
            {
                await Task.WhenAny(_monitorTask, Task.Delay(1000, cancellationToken));
            }
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        // On startup, attempt to flush any pending crash telemetry from previous unexpected termination
        await TryFlushOnStartupAsync();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, _configService.Config.HeartbeatIntervalSeconds)));
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                if (EvaluateMemoryPressure()) break;

                // Periodically check and flush pending crash dumps if backend is reachable
                if (Directory.Exists(_dumpDirectory) && Directory.GetFiles(_dumpDirectory, "*.json").Length > 0)
                {
                    await FlushPendingCrashTelemetryAsync(_configService.Config.BackendUrl);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Supervisor background check cycle encountered a non-fatal error");
            }
        }
    }

    public bool CheckMemoryLimit()
    {
        using var process = Process.GetCurrentProcess();
        long workingSetBytes = process.WorkingSet64;
        long limitBytes = (long)_configService.Config.MaxMemoryMb * 1024 * 1024;

        if (workingSetBytes > limitBytes)
        {
            _logger.LogWarning(
                "Memory consumption ({WorkingSetMB}MB) exceeded policy limit ({LimitMB}MB). Triggering gen-2 garbage collection.",
                workingSetBytes / (1024 * 1024),
                _configService.Config.MaxMemoryMb);

            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            return false;
        }

        return true;
    }

    public bool RestartRequested => Volatile.Read(ref _restartRequested) == 1;

    public bool EvaluateMemoryPressure()
    {
        if (CheckMemoryLimit())
        {
            _consecutiveMemoryOverruns = 0;
            return false;
        }

        long limitBytes = (long)_configService.Config.MaxMemoryMb * 1024 * 1024;
        long afterCollection;
        using (var process = Process.GetCurrentProcess())
        {
            afterCollection = process.WorkingSet64;
        }
        if (afterCollection <= limitBytes)
        {
            _consecutiveMemoryOverruns = 0;
            return false;
        }

        _consecutiveMemoryOverruns++;
        if (_consecutiveMemoryOverruns < MemoryOverrunsBeforeRestart || RestartRequested)
        {
            return false;
        }

        RequestSupervisedRestart(
            $"working set {afterCollection / (1024 * 1024)} MB stayed above MaxMemoryMb {_configService.Config.MaxMemoryMb} MB for {_consecutiveMemoryOverruns} checks after full GCs");
        return true;
    }

    public void RequestSupervisedRestart(string detail)
    {
        if (Interlocked.Exchange(ref _restartRequested, 1) == 1) return;

        _logger.LogWarning("Supervisor requests an agent restart: {Detail}", detail);
        _lifecycle?.RecordStopIntent(new Heimdall.Agent.Daemon.Lifecycle.StopInfo
        {
            Reason = Heimdall.Agent.Daemon.Lifecycle.LifecycleContract.StopReason.ServiceRestart,
            Initiator = Heimdall.Agent.Daemon.Lifecycle.LifecycleContract.Initiator.Supervisor,
            InitiatedBy = nameof(DaemonSupervisorService),
            Planned = true,
            Detail = detail,
            AtUtc = DateTimeOffset.UtcNow
        });
        _appLifetime?.StopApplication();
    }

    public void GenerateCrashDump(string reason, Exception? ex = null, int exitCode = 1)
    {
        try
        {
            Directory.CreateDirectory(_dumpDirectory);
            using var process = Process.GetCurrentProcess();

            var record = new CrashTelemetryReportDto
            {
                Hostname = _hostname,
                MachineIdentifier = _machineIdentifier,
                TimestampUtc = DateTimeOffset.UtcNow,
                ExitCode = exitCode,
                Reason = reason,
                ExceptionType = ex?.GetType().FullName,
                StackTrace = ex?.ToString(),
                WorkingSetBytes = process.WorkingSet64,
                ThreadCount = process.Threads.Count,
                EnvironmentInfo = $"{Environment.OSVersion}; .NET {Environment.Version}; CPU={Environment.ProcessorCount}"
            };

            string filename = $"dump_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{process.Id}.json";
            string path = Path.Combine(_dumpDirectory, filename);

            string json = JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true });
            // Durable: flushed to disk and renamed into place, so a dump written just before the
            // process (or the machine) dies is complete or absent, never torn.
            Heimdall.Agent.Daemon.Infrastructure.Persistence.AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(json), keepPreviousAsBackup: false);

            _logger.LogError("Generated post-mortem diagnostic dump: {Path} (Reason: {Reason})", path, reason);
        }
        catch (Exception dumpEx)
        {
            _logger.LogCritical(dumpEx, "Failed to write diagnostic post-mortem dump");
        }
    }

    public IReadOnlyList<CrashTelemetryReportDto> GetPendingCrashDumps()
    {
        var list = new List<CrashTelemetryReportDto>();
        if (!Directory.Exists(_dumpDirectory)) return list;

        foreach (var file in Directory.GetFiles(_dumpDirectory, "*.json"))
        {
            try
            {
                string json = File.ReadAllText(file);
                var dump = JsonSerializer.Deserialize<CrashTelemetryReportDto>(json);
                if (dump != null) list.Add(dump);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse crash dump file {File}", file);
            }
        }
        return list;
    }

    /// <summary>
    /// Uploads the pending crash reports, oldest first. A report written without a machine identifier (or, by an older
    /// agent, with the host name in its place) goes out with the agent's current identity, or without any. A refusal is
    /// not retried every heartbeat for ever: 401 / 403 (agent key refused) pauses uploads until the key changes or
    /// <see cref="RefusedKeyBackoff"/> passed; 400 / 413 / 415 / 422 (the report itself refused: no identifier, too
    /// large) moves that report to <see cref="RejectedDirectoryName"/>; 404 (no client PC has its identifier yet) keeps
    /// it for the next flush, skips the other reports of that identifier this time, and moves it aside once it is older
    /// than <see cref="UnknownIdentifierRetention"/>; 429 waits for <c>Retry-After</c>; other failures are retried with
    /// the next heartbeat. Every refusal is logged (repeats rate-limited).
    /// </summary>
    public async Task<int> FlushPendingCrashTelemetryAsync(string backendUrl, HttpClient? client = null)
    {
        if (!Directory.Exists(_dumpDirectory)) return 0;
        var files = Directory.GetFiles(_dumpDirectory, "*.json");
        if (files.Length == 0) return 0;
        Array.Sort(files, StringComparer.Ordinal);

        var now = _clock.GetUtcNow();
        if (now < _uploadNotBefore) return 0;
        // The credential the uploads use: the device certificate (signed requests) or the shared agent key.
        string keyFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_credentials.CurrentCredential())));
        if (_refusedKeyFingerprint != null)
        {
            if (_refusedKeyFingerprint == keyFingerprint && now - _refusedKeyAt < RefusedKeyBackoff) return 0;
            _refusedKeyFingerprint = null;
        }

        // A client created here is owned (and disposed) here; a caller's client is not.
        using var ownedClient = client == null ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) } : null;
        var http = client ?? ownedClient!;

        int flushed = 0;
        string endpoint = $"{backendUrl.TrimEnd('/')}/api/v1/DiagnosticSnapshot/crash-telemetry";
        var unknownIdentifiers = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            try
            {
                string json = await File.ReadAllTextAsync(file);
                CrashTelemetryReportDto? dump;
                try
                {
                    dump = JsonSerializer.Deserialize<CrashTelemetryReportDto>(json);
                }
                catch (JsonException ex)
                {
                    SetAsideRejected(file, $"unreadable ({ex.Message})");
                    continue;
                }
                if (dump == null)
                {
                    SetAsideRejected(file, "empty");
                    continue;
                }

                // An identity the dump lacks is the agent's current one; a host name is none (older agents wrote it).
                dump.MachineIdentifier = UsableIdentifier(dump) ?? CurrentIdentifier() ?? string.Empty;
                if (dump.MachineIdentifier.Length > 0 && unknownIdentifiers.Contains(dump.MachineIdentifier))
                {
                    KeepOrSetAsideUnknown(file, dump, now);
                    continue;
                }

                // The exact bytes sent are what a device signature covers.
                var body = JsonSerializer.SerializeToUtf8Bytes(dump, JsonSerializerOptions.Web);
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                foreach (var (name, value) in _credentials.HeadersFor(HttpMethod.Post, new Uri(endpoint), body)) request.Headers.Add(name, value);
                using var response = await http.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    File.Delete(file);
                    flushed++;
                    _uploadFailures.Succeed(out _);
                    _logger.LogInformation("Successfully delivered crash telemetry report {File} to backend", Path.GetFileName(file));
                    continue;
                }

                int status = (int)response.StatusCode;
                switch (status)
                {
                    case 401 or 403:
                        _refusedKeyFingerprint = keyFingerprint;
                        _refusedKeyAt = now;
                        _logger.LogWarning("The backend refused the agent's credential for crash reports ({Status}); {Count} report(s) wait until the device certificate or HEIMDALL_AGENT_KEY changes (retried every {Hours:0} h).",
                            status, files.Length - flushed, RefusedKeyBackoff.TotalHours);
                        return flushed;
                    case 400 or 413 or 415 or 422:
                        SetAsideRejected(file, $"refused by the backend ({status})");
                        continue;
                    case 404:
                        // No client PC has this identifier (yet): the next reports of it would get the same answer.
                        unknownIdentifiers.Add(dump.MachineIdentifier);
                        KeepOrSetAsideUnknown(file, dump, now);
                        continue;
                    case 429:
                        var wait = RetryAfter(response, now);
                        _uploadNotBefore = now + wait;
                        if (_uploadFailures.Fail(out _, out _))
                        {
                            _logger.LogWarning("The backend rate-limits crash reports (429); uploading again in {Seconds:0} s.", wait.TotalSeconds);
                        }
                        return flushed;
                    default:
                        if (_uploadFailures.Fail(out int attempts, out _))
                        {
                            _logger.LogWarning("Crash report upload failed ({Status}, {Attempts} attempt(s)); retried with the next heartbeat.", status, attempts);
                        }
                        return flushed;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (_uploadFailures.Fail(out int attempts, out _))
                {
                    _logger.LogWarning("Crash report upload failed ({Error}, {Attempts} attempt(s)); retried with the next heartbeat.", ex.Message, attempts);
                }
                break; // Stop iteration if backend is unreachable
            }
        }

        return flushed;
    }

    /// <summary>The agent's identity now, or null without one (no identity service, or it failed).</summary>
    private string? CurrentIdentifier()
    {
        try
        {
            return _identity?.MachineIdentifier is { Length: > 0 } id ? id.Trim() : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "The machine identity is not available for crash reports.");
            return null;
        }
    }

    /// <summary>The dump's own identifier, or null when it has none: empty, or the host name an older agent wrote instead.</summary>
    private static string? UsableIdentifier(CrashTelemetryReportDto dump)
    {
        string id = dump.MachineIdentifier?.Trim() ?? string.Empty;
        if (id.Length == 0) return null;
        if (string.Equals(id, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(id, dump.Hostname, StringComparison.OrdinalIgnoreCase)) return null;
        return id;
    }

    /// <summary>A report the backend answered 404 for: kept for the next flush, set aside once it is too old.</summary>
    private void KeepOrSetAsideUnknown(string file, CrashTelemetryReportDto dump, DateTimeOffset now)
    {
        if (now - dump.TimestampUtc > UnknownIdentifierRetention)
        {
            SetAsideRejected(file, $"not accepted for {UnknownIdentifierRetention.TotalDays:0} days: no client PC has machine identifier '{dump.MachineIdentifier}' (404)");
            return;
        }
        _logger.LogDebug("Crash report {File}: no client PC has machine identifier {MachineIdentifier} yet (404); sent again later.",
            Path.GetFileName(file), dump.MachineIdentifier);
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan? wait = header?.Delta ?? (header?.Date is { } date ? date - now : null);
        return wait is { } w && w > TimeSpan.Zero ? (w > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : w) : DefaultRetryAfter;
    }

    /// <summary>Moves a crash report the backend can never accept out of the upload queue (kept for inspection, bounded).</summary>
    private void SetAsideRejected(string file, string reason)
    {
        try
        {
            string rejected = Path.Combine(_dumpDirectory, RejectedDirectoryName);
            Directory.CreateDirectory(rejected);
            File.Move(file, Path.Combine(rejected, Path.GetFileName(file)), overwrite: true);
            var kept = Directory.GetFiles(rejected, "*.json");
            Array.Sort(kept, StringComparer.Ordinal);
            for (int i = 0; i < kept.Length - MaxRejectedDumpsKept; i++)
            {
                Heimdall.Agent.Daemon.Infrastructure.Persistence.AtomicFile.TryDelete(kept[i]);
            }
            _logger.LogWarning("Crash report {File} is {Reason}; moved to {Directory}/ and not sent again.", Path.GetFileName(file), reason, RejectedDirectoryName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Crash report {File} is {Reason} and could not be moved aside; deleting it.", Path.GetFileName(file), reason);
            Heimdall.Agent.Daemon.Infrastructure.Persistence.AtomicFile.TryDelete(file);
        }
    }

    private async Task TryFlushOnStartupAsync()
    {
        try
        {
            await Task.Delay(2000); // Allow network sockets to initialize
            await FlushPendingCrashTelemetryAsync(_configService.Config.BackendUrl);
        }
        catch (Exception ex)
        {
            // Startup flush is opportunistic; pending crash telemetry stays on disk for the next flush.
            _logger.LogDebug(ex, "Startup flush of pending crash telemetry failed");
        }
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        GenerateCrashDump($"Unhandled Domain Exception (IsTerminating={e.IsTerminating})", ex, exitCode: 139);
    }

    /// <summary>Unobserved task exceptions seen since start (logged and counted, never crash dumps).</summary>
    public long UnobservedTaskExceptions => Interlocked.Read(ref _unobservedTaskExceptions);

    /// <summary>
    /// A faulted task nobody awaited (a fire-and-forget publish, a timed-out request) is not fatal in .NET and
    /// the agent keeps running, so it is logged (rate-limited) and counted, like <c>CrashRecorder</c> does,
    /// instead of written as a crash dump that the backend would report as "Agent crashed". This runs on the
    /// finalizer thread, so it does nothing more expensive than that.
    /// </summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Interlocked.Increment(ref _unobservedTaskExceptions);
        if (_unobservedLog.Fail(out int count, out _))
        {
            var exception = e.Exception is { InnerExceptions.Count: 1 } single ? single.InnerExceptions[0] : e.Exception;
            _logger.LogWarning(exception, "Unobserved task exception ({Count} since start; the agent keeps running).", count);
        }
        e.SetObserved();
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        _cts?.Dispose();
    }
}
