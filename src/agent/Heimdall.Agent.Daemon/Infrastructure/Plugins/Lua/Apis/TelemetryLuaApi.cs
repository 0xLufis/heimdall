namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Contracts.Extensions;
using Heimdall.Contracts.Plugins;
using Heimdall.Lua.Sandbox;
using MoonSharp.Interpreter;

/// <summary>
/// <c>telemetry</c> and <c>events</c>: metric points and events a Lua plugin sends to the backend. They go through the
/// same path as the local extension API (capability <c>localapi</c>): the bounded extension queues, forwarded on the
/// device's MQTT topics by <c>ExtensionForwarder</c> (metric <c>Extension:&lt;plugin id&gt;:&lt;key&gt;</c>, event source
/// <c>Extension.&lt;plugin id&gt;</c>), plus a per-plugin rate limit. <c>telemetry.moving_average</c> and
/// <c>telemetry.detect_spike</c> are the backend's pure helpers with the same names and results (no capability).
/// </summary>
public static class TelemetryLuaApi
{
    public static void Register(Script script, LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        const string localApi = PluginCapabilityNames.LocalApi;
        var telemetry = new Table(script);

        telemetry["emit"] = DynValue.NewCallback((_, args) =>
        {
            if (!ctx.Allows("telemetry.emit", localApi)) return LuaApiContext.Denied(localApi);
            string? key = LuaApiContext.String(args, 0);
            double? value = LuaApiContext.Number(args, 1);
            if (args.Count > 1 && args[1].Type == DataType.Boolean) value = args[1].Boolean ? 1 : 0;
            if (string.IsNullOrWhiteSpace(key)) return LuaApiContext.Refuse("expected a metric key");
            if (value is not { } number || !double.IsFinite(number)) return LuaApiContext.Refuse("expected a finite number (or a boolean)");
            var meta = LuaApiContext.TableArg(args, 2);
            // Cut as the forwarding queue cuts it, before the hub keeps it (security review r9 N3: the hub kept the raw
            // unit, 1,000 keys x 1 MB per plugin).
            string? unit = meta?.Get("unit") is { Type: DataType.String } u ? ExtensionRegistry.NormalizeUnit(u.String) : null;
            DateTimeOffset? timestamp = null;
            if (meta?.Get("timestamp") is { } ts && !ts.IsNil())
            {
                if (ts.Type == DataType.Number && double.IsFinite(ts.Number)) timestamp = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(ts.Number * 1000));
                else if (ts.Type == DataType.String && DateTimeOffset.TryParse(ts.String, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) timestamp = parsed;
                else return LuaApiContext.Refuse("meta.timestamp must be Unix seconds or an ISO 8601 string");
            }
            if (ctx.Services.Extensions is not { } registry) return LuaApiContext.Refuse("this agent has no telemetry queue");
            if (!ctx.TelemetryLimiter.TryTake()) return LuaApiContext.Refuse($"rate limit: more than {LuaLimits.TelemetryPointsPerSecond} points per second");
            var submission = new CustomTelemetrySubmission
            {
                Source = ctx.PluginId,
                Metrics = new List<CustomMetricPoint> { new() { Key = key.Trim(), Value = number, Unit = unit, Timestamp = timestamp } }
            };
            if (!registry.EnqueueTelemetry(submission, out var error)) return LuaApiContext.Refuse(error ?? "refused");
            ctx.Services.TelemetryHub.Record(new LuaMetricValue(ctx.PluginId, key.Trim(), number, unit, timestamp ?? ctx.Services.Time.GetUtcNow()));
            return DynValue.True;
        }, "telemetry.emit");

        telemetry["latest"] = DynValue.NewCallback((_, args) =>
        {
            if (!ctx.Allows("telemetry.latest", localApi)) return LuaApiContext.Denied(localApi);
            string? name = LuaApiContext.String(args, 0);
            if (string.IsNullOrWhiteSpace(name)) return LuaApiContext.Refuse("expected a metric key");
            // '<plugin id>:<key>' reads another Lua plugin's metric; a bare key is the plugin's own.
            int colon = name.IndexOf(':', StringComparison.Ordinal);
            string source = colon > 0 && PluginIds.IsValid(name[..colon]) ? name[..colon] : ctx.PluginId;
            string key = colon > 0 && PluginIds.IsValid(name[..colon]) ? name[(colon + 1)..] : name;
            var latest = ctx.Services.TelemetryHub.Latest(source, key.Trim());
            if (latest == null) return LuaApiContext.Refuse($"no value of '{source}:{key}' emitted since the agent started");
            var row = new Table(script);
            row["key"] = latest.Key;
            row["source"] = latest.Source;
            row["value"] = latest.Value;
            row["unit"] = latest.Unit is { } unit ? DynValue.NewString(unit) : DynValue.Nil;
            row["timestamp"] = LuaApiContext.Iso(latest.Timestamp);
            return DynValue.NewTable(row);
        }, "telemetry.latest");

        telemetry["moving_average"] = DynValue.NewCallback((_, args) =>
        {
            var values = Numbers(LuaApiContext.TableArg(args, 0));
            if (values.Count == 0) return DynValue.Nil;
            int window = (int)(LuaApiContext.Number(args, 1) ?? 0);
            window = window <= 0 ? values.Count : Math.Min(window, values.Count);
            return DynValue.NewNumber(values.Skip(values.Count - window).Average());
        }, "telemetry.moving_average");

        telemetry["detect_spike"] = DynValue.NewCallback((_, args) =>
        {
            double current = LuaApiContext.Number(args, 0) ?? 0;
            var history = Numbers(LuaApiContext.TableArg(args, 1));
            double sensitivity = LuaApiContext.Number(args, 2) ?? 0;
            var result = new Table(script);
            result["is_spike"] = false;
            result["deviation"] = 0.0;
            result["mean"] = current;
            if (history.Count < 3) return DynValue.NewTable(result);
            double mean = history.Average();
            double stdDev = Math.Sqrt(history.Sum(x => Math.Pow(x - mean, 2)) / history.Count);
            double threshold = sensitivity <= 0 ? 2.5 : sensitivity;
            double deviation = stdDev > 0.0001 ? Math.Abs(current - mean) / stdDev : 0.0;
            result["is_spike"] = deviation >= threshold;
            result["deviation"] = deviation;
            result["mean"] = mean;
            result["std_dev"] = stdDev;
            return DynValue.NewTable(result);
        }, "telemetry.detect_spike");

        script.Globals["telemetry"] = telemetry;

        var events = new Table(script);
        events["emit"] = DynValue.NewCallback((_, args) =>
        {
            if (!ctx.Allows("events.emit", localApi)) return LuaApiContext.Denied(localApi);
            string? level = LuaApiContext.String(args, 0);
            string? message = LuaApiContext.String(args, 1);
            if (level == null || message == null) return LuaApiContext.Refuse("expected a level and a message");
            if (ctx.Services.Extensions is not { } registry) return LuaApiContext.Refuse("this agent has no event queue");
            if (!ctx.EventLimiter.TryTake()) return LuaApiContext.Refuse($"rate limit: more than {LuaLimits.EventsPerSecond} events per second");
            JsonNode? payload = null;
            if (args.Count > 2 && !args[2].IsNil()
                && !LuaValues.TryToJsonNode(args[2], LuaLimits.MaxReturnValueNodes, ExtensionRegistry.MaxPayloadChars, out payload))
                return LuaApiContext.Refuse($"the payload is larger than {ExtensionRegistry.MaxPayloadChars} characters");
            var submission = new CustomEventSubmission { Source = ctx.PluginId, Level = level, Message = message, Payload = payload, Timestamp = ctx.Services.Time.GetUtcNow() };
            return registry.EnqueueEvent(submission, out var error) ? DynValue.True : LuaApiContext.Refuse(error ?? "refused");
        }, "events.emit");
        script.Globals["events"] = events;
    }

    /// <summary>The numbers of an array (numbers, or tables with a numeric <c>value</c>, like the backend's helpers).</summary>
    private static List<double> Numbers(Table? table)
    {
        var numbers = new List<double>();
        if (table == null) return numbers;
        for (int i = 1; i <= table.Length && numbers.Count < LuaLimits.MaxReturnValueNodes; i++)
        {
            var v = table.Get(i);
            if (v.Type == DataType.Number) numbers.Add(v.Number);
            else if (v.Type == DataType.Table && v.Table.Get("value") is { Type: DataType.Number } inner) numbers.Add(inner.Number);
        }
        return numbers;
    }
}
