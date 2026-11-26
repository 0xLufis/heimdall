namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Concurrent;
using System.Globalization;
using Heimdall.Contracts.Plugins;
using Heimdall.Lua.Sandbox;
using Microsoft.Extensions.Logging;
using MoonSharp.Interpreter;

/// <summary>
/// What every API table of one Lua plugin instance shares: the plugin's context (manifest, granted capabilities,
/// configuration, data directory, logger), the agent services, its counters and the capability gate. The gate is the
/// single place a Lua function asks whether the plugin may do something: a missing capability answers
/// <c>nil, "&lt;reason&gt;"</c> and is logged once per function (never raised).
/// </summary>
public sealed class LuaApiContext
{
    private readonly ConcurrentDictionary<string, byte> _deniedLogged = new(StringComparer.Ordinal);

    public LuaApiContext(PluginContext plugin, LuaPluginServices services, LuaPluginStats stats, bool isService)
    {
        Plugin = plugin;
        Services = services;
        Stats = stats;
        IsService = isService;
        StartedTimestamp = services.Time.GetTimestamp();
        LogLimiter = new LuaRateLimiter(LuaLimits.LogLinesPerSecond, LuaLimits.LogLineBurst, services.Time);
        TelemetryLimiter = new LuaRateLimiter(LuaLimits.TelemetryPointsPerSecond, LuaLimits.TelemetryPointBurst, services.Time);
        EventLimiter = new LuaRateLimiter(LuaLimits.EventsPerSecond, LuaLimits.EventBurst, services.Time);
        PlcWriteLimiter = new LuaRateLimiter(LuaLimits.PlcWritesPerSecond, LuaLimits.PlcWriteBurst, services.Time);
    }

    public PluginContext Plugin { get; }
    public LuaPluginServices Services { get; }
    public LuaPluginStats Stats { get; }
    /// <summary>A service plugin (print goes to the log) rather than a command run (print is the command's output).</summary>
    public bool IsService { get; }
    public string PluginId => Plugin.PluginId;
    public ILogger Logger => Plugin.Logger;
    /// <summary>Monotonic timestamp of the instance's creation (<c>time.monotonic()</c>).</summary>
    public long StartedTimestamp { get; }
    public LuaRateLimiter LogLimiter { get; }
    public LuaRateLimiter TelemetryLimiter { get; }
    public LuaRateLimiter EventLimiter { get; }
    /// <summary>plc.write and plc.command calls (each counts once, whatever its outcome).</summary>
    public LuaRateLimiter PlcWriteLimiter { get; }

    private readonly object _plcWriteAuditGate = new();
    private long _suppressedPlcWriteRefusals;
    private long? _lastRefusalAudit;
    private string? _lastRefusalReason;

    /// <summary>
    /// Whether a refused plc.write / plc.command gets its own audit record: at most one refusal per
    /// <see cref="LuaLimits.PlcWriteRefusalAuditInterval"/>, and the same reason again at most once per
    /// <see cref="LuaLimits.PlcWriteRepeatedRefusalAuditInterval"/> (a plugin polling a stopped PLC must not flood the
    /// audit). When not, the refusal is counted for the next record (<see cref="TakeSuppressedPlcWriteRefusals"/>).
    /// Accepted and failed writes are always recorded.
    /// </summary>
    public bool AuditPlcWriteRefusal(string? reason)
    {
        lock (_plcWriteAuditGate)
        {
            long now = Services.Time.GetTimestamp();
            if (_lastRefusalAudit is { } last)
            {
                var elapsed = Services.Time.GetElapsedTime(last, now);
                if (elapsed < LuaLimits.PlcWriteRefusalAuditInterval
                    || (string.Equals(reason, _lastRefusalReason, StringComparison.Ordinal) && elapsed < LuaLimits.PlcWriteRepeatedRefusalAuditInterval))
                {
                    _suppressedPlcWriteRefusals++;
                    return false;
                }
            }
            _lastRefusalAudit = now;
            _lastRefusalReason = reason;
            return true;
        }
    }

    /// <summary>Refusals not audited one by one since the last audit record (and resets the count).</summary>
    public long TakeSuppressedPlcWriteRefusals()
    {
        lock (_plcWriteAuditGate)
        {
            long count = _suppressedPlcWriteRefusals;
            _suppressedPlcWriteRefusals = 0;
            return count;
        }
    }

    /// <summary>The script's guard (time left of the current call, its cancellation); set when the instance is built.</summary>
    public LuaSandboxGuard? Guard { get; set; }

    /// <summary>Whether the plugin's granted capabilities cover <paramref name="capability"/> (no logging).</summary>
    public bool Has(string capability) => Plugin.Has(capability);

    /// <summary>
    /// Whether <paramref name="function"/> may use <paramref name="capability"/>. A refusal is counted, and logged once per
    /// function and capability <b>name</b> (the scope, e.g. a path or a secret name the script chose, is neither part of
    /// the key nor of the line): at most <see cref="LuaLimits.MaxDeniedLogKeys"/> distinct lines per instance, through the
    /// plugin's log rate limit (security review r8 F5: keyed by the full path, a script could write one warning line per
    /// call, unthrottled, grow the set without bound, and forge log lines with a newline in a path).
    /// </summary>
    public bool Allows(string function, string capability)
    {
        if (Plugin.Has(capability)) return true;
        Stats.RecordDenied();
        string name = Printable(PluginCapabilityNames.Parse(capability).Name, 64);
        string key = Printable(function, 64) + "|" + name;
        if (_deniedLogged.Count < LuaLimits.MaxDeniedLogKeys && _deniedLogged.TryAdd(key, 0))
        {
            if (LogLimiter.TryTake())
                Logger.LogWarning("Lua plugin '{PluginId}': {Function} needs capability '{Capability}' (with the scope it asked for), which the plugin did not declare or the agent does not allow; it answers nil.",
                    PluginId, Printable(function, 64), name);
            else
                Stats.RecordDroppedLogLine();
        }
        return false;
    }

    /// <summary>
    /// Whether one more log line of this plugin may be written now (the plugin's log rate limit, shared with <c>log.*</c>);
    /// a refused line is counted as dropped. For lines whose text or frequency the script controls (security review r9 N4).
    /// </summary>
    public bool TryLog()
    {
        if (LogLimiter.TryTake()) return true;
        Stats.RecordDroppedLogLine();
        return false;
    }

    /// <summary><paramref name="text"/> cut to <paramref name="max"/> characters, control characters as spaces (for a log line).</summary>
    public static string Printable(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var cut = text.Length > max ? text[..max] : text;
        return string.Create(cut.Length, cut, (span, source) =>
        {
            for (int i = 0; i < source.Length; i++) span[i] = char.IsControl(source[i]) ? ' ' : source[i];
        });
    }

    /// <summary>The refusal text of a missing capability (second return value of the function).</summary>
    public static string MissingCapability(string capability) =>
        string.Create(CultureInfo.InvariantCulture, $"capability '{capability}' is not granted");

    /// <summary>The answer of a refused call: <c>nil, reason</c>.</summary>
    public static DynValue Refuse(string reason) => DynValue.NewTuple(DynValue.Nil, DynValue.NewString(reason));

    /// <summary><see cref="Refuse"/> for a missing capability.</summary>
    public static DynValue Denied(string capability) => Refuse(MissingCapability(capability));

    /// <summary>Time left of the current call's budget, capped by <paramref name="max"/>.</summary>
    public TimeSpan RemainingBudget(TimeSpan max)
    {
        var left = Guard?.RemainingTime ?? max;
        return left < max ? left : max;
    }

    /// <summary>The string argument at <paramref name="index"/> (0-based), or null when it is missing or not a string.</summary>
    public static string? String(CallbackArguments args, int index) =>
        index < args.Count && args[index].Type == DataType.String ? args[index].String : null;

    /// <summary>The number argument at <paramref name="index"/>, or null.</summary>
    public static double? Number(CallbackArguments args, int index) =>
        index < args.Count && args[index].Type == DataType.Number ? args[index].Number : null;

    /// <summary>The table argument at <paramref name="index"/>, or null.</summary>
    public static Table? TableArg(CallbackArguments args, int index) =>
        index < args.Count && args[index].Type == DataType.Table ? args[index].Table : null;

    /// <summary>The ISO 8601 UTC text of <paramref name="at"/>.</summary>
    public static string Iso(DateTimeOffset at) => at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
}

/// <summary>Bounds of the Lua plugin API (documented in <c>docs/api/LUA_AGENT_API.md</c>).</summary>
public static class LuaLimits
{
    /// <summary>Log lines (log.* and a service's print) per second and burst, per plugin; the rest is dropped and counted.</summary>
    public const double LogLinesPerSecond = 20;
    public const double LogLineBurst = 200;
    /// <summary>Distinct "missing capability" warnings one plugin instance logs at most (function and capability name).</summary>
    public const int MaxDeniedLogKeys = 64;
    /// <summary>Longest log line kept (characters).</summary>
    public const int MaxLogLineLength = 4_000;
    /// <summary>Telemetry points per second and burst, per plugin.</summary>
    public const double TelemetryPointsPerSecond = 50;
    public const double TelemetryPointBurst = 500;
    /// <summary>Events per second and burst, per plugin.</summary>
    public const double EventsPerSecond = 5;
    public const double EventBurst = 50;
    /// <summary>plc.write / plc.command calls per second and burst, per plugin (each call counts, whatever its outcome).</summary>
    public const double PlcWritesPerSecond = 5;
    public const double PlcWriteBurst = 20;
    /// <summary>Refused writes are audited at most once per interval, the same reason again at most once per the longer one.</summary>
    public static readonly TimeSpan PlcWriteRefusalAuditInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan PlcWriteRepeatedRefusalAuditInterval = TimeSpan.FromSeconds(60);
    /// <summary>Longest a plc.write / plc.command waits for the PLC (capped by the call's time budget).</summary>
    public static readonly TimeSpan MaxPlcWriteTime = TimeSpan.FromSeconds(10);
    /// <summary>Largest JSON text json.encode produces / json.decode accepts, and largest fs read / write (1 MiB).</summary>
    public const int MaxJsonChars = 1024 * 1024;
    public const int MaxFileBytes = 1024 * 1024;
    /// <summary>Largest file fs.append may grow (16 MiB).</summary>
    public const long MaxAppendedFileBytes = 16L * 1024 * 1024;
    /// <summary>Entries fs.list returns at most.</summary>
    public const int MaxListEntries = 1_000;
    /// <summary>Key-value store: key length, value size (JSON characters), total size and key count.</summary>
    public const int MaxKvKeyLength = 128;
    public const int MaxKvValueChars = 64 * 1024;
    public const int MaxKvTotalChars = 1024 * 1024;
    public const int MaxKvKeys = 1_024;
    /// <summary>HTTP: request and response body (bytes), default and longest timeout.</summary>
    public const int MaxHttpBodyBytes = 1024 * 1024;
    public static readonly TimeSpan DefaultHttpTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxHttpTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Changed PLC samples delivered to on_telemetry per poll; more are dropped and counted.</summary>
    public const int MaxSamplesPerPoll = 200;
    /// <summary>How often a service plugin with on_telemetry looks for changed PLC samples.</summary>
    public static readonly TimeSpan TelemetryPollInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>Budget of on_stop (capped by the plugin's call budget).</summary>
    public static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(2);
    /// <summary>Extra wait beyond a call's budget before a call stuck inside one host call is abandoned.</summary>
    public static readonly TimeSpan AbandonGrace = TimeSpan.FromSeconds(2);
    /// <summary>Print output a command run keeps (lines, characters).</summary>
    public const int MaxOutputLines = 500;
    public const int MaxOutputChars = 64 * 1024;
    /// <summary>Largest Lua source file (characters).</summary>
    public const int MaxScriptLength = 256 * 1024;
    /// <summary>Values converted when a result leaves Lua (command return value, action result).</summary>
    public const int MaxReturnValueNodes = 10_000;
}
