namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Sanitization;
using Heimdall.Lua.Sandbox;
using Microsoft.Extensions.Logging;
using MoonSharp.Interpreter;

/// <summary>
/// <c>agent</c> (identity, own configuration, secrets, capabilities), <c>log</c>, <c>time</c> and <c>json</c>: the
/// tables every Lua plugin has, most without a capability. Reference: <c>docs/api/LUA_AGENT_API.md</c>.
/// </summary>
public static class AgentLuaApi
{
    /// <summary>When the agent's process started (UTC), or null when the platform does not say.</summary>
    private static readonly DateTimeOffset? AgentStartedUtc = ReadProcessStart();

    private static DateTimeOffset? ReadProcessStart()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public static void Register(Script script, LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        RegisterAgent(script, ctx);
        RegisterLog(script, ctx);
        RegisterTime(script, ctx);
        RegisterJson(script);
    }

    private static void RegisterAgent(Script script, LuaApiContext ctx)
    {
        var agent = new Table(script);

        agent["info"] = DynValue.NewCallback((_, _) =>
        {
            var now = ctx.Services.Time.GetUtcNow();
            var info = new Table(script);
            string? id = null;
            try { id = ctx.Services.MachineIdentifier?.Invoke(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException) { /* not known yet: nil */ }
            info["id"] = string.IsNullOrWhiteSpace(id) ? DynValue.Nil : DynValue.NewString(id);
            info["hostname"] = Environment.MachineName;
            info["version"] = ctx.Services.AgentVersion;
            info["os"] = PluginManager.CurrentOs;
            info["os_description"] = RuntimeInformation.OSDescription;
            info["architecture"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
            info["environment"] = ctx.Services.Configuration.Config.Environment;
            var plugin = new Table(script);
            plugin["id"] = ctx.PluginId;
            plugin["version"] = ctx.Plugin.Manifest.Version;
            plugin["kind"] = PluginKinds.Normalize(ctx.Plugin.Manifest.Kind);
            plugin["runtime"] = PluginRuntimes.Lua;
            info["plugin"] = plugin;
            var clock = new Table(script);
            clock["utc"] = LuaApiContext.Iso(now);
            clock["unix"] = now.ToUnixTimeMilliseconds() / 1000.0;
            clock["uptime_s"] = AgentStartedUtc is { } started ? DynValue.NewNumber(Math.Round((now - started).TotalSeconds, 3)) : DynValue.Nil;
            info["clock"] = clock;
            return DynValue.NewTable(info);
        }, "agent.info");

        agent["config"] = DynValue.NewCallback((_, args) =>
        {
            var configuration = ctx.Plugin.Configuration;
            if (args.Count == 0 || args[0].IsNil()) return LuaValues.JsonNodeToDynValue(script, configuration);
            string? key = LuaApiContext.String(args, 0);
            if (key == null) return LuaApiContext.Refuse("the key must be a string");
            var match = configuration.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            return match.Key == null ? LuaApiContext.Refuse($"'{key}' is not set") : LuaValues.JsonNodeToDynValue(script, match.Value);
        }, "agent.config");

        agent["secret"] = DynValue.NewCallback((_, args) =>
        {
            string? name = LuaApiContext.String(args, 0);
            if (string.IsNullOrWhiteSpace(name)) return LuaApiContext.Refuse("the secret name must be a string");
            string capability = PluginCapabilityNames.Secret + ":" + name.Trim();
            if (!ctx.Allows("agent.secret", capability)) return LuaApiContext.Denied(capability);
            // The plugins' own namespace (HEIMDALL_PLUGIN_SECRET_<NAME>), not the agent's HEIMDALL_<NAME> (security review r8 F7).
            string? value = ctx.Services.Secrets.GetSecret(name.Trim());
            return value == null ? LuaApiContext.Refuse($"secret '{name}' is not set on this agent") : DynValue.NewString(value);
        }, "agent.secret");

        agent["capabilities"] = DynValue.NewCallback((_, _) =>
        {
            var list = new Table(script);
            int i = 1;
            foreach (var capability in ctx.Plugin.GrantedCapabilities.OrderBy(c => c, StringComparer.Ordinal)) list[i++] = capability;
            return DynValue.NewTable(list);
        }, "agent.capabilities");

        agent["has"] = DynValue.NewCallback((_, args) =>
            DynValue.NewBoolean(LuaApiContext.String(args, 0) is { } capability && ctx.Has(capability)), "agent.has");

        script.Globals["agent"] = agent;
    }

    private static void RegisterLog(Script script, LuaApiContext ctx)
    {
        var log = new Table(script);
        log["debug"] = LogFunction(ctx, LogLevel.Debug, "log.debug");
        log["info"] = LogFunction(ctx, LogLevel.Information, "log.info");
        log["warn"] = LogFunction(ctx, LogLevel.Warning, "log.warn");
        log["error"] = LogFunction(ctx, LogLevel.Error, "log.error");
        script.Globals["log"] = log;
    }

    private static DynValue LogFunction(LuaApiContext ctx, LogLevel level, string name) =>
        DynValue.NewCallback((_, args) =>
        {
            var parts = new string[args.Count];
            for (int i = 0; i < args.Count; i++) parts[i] = args[i].ToPrintString();
            Write(ctx, level, string.Join("\t", parts));
            return DynValue.Nil;
        }, name);

    /// <summary>
    /// Writes one line to the agent log under the plugin's category, rate-limited per plugin (dropped lines are counted
    /// in the status), cut to <see cref="LuaLimits.MaxLogLineLength"/>, control characters replaced.
    /// </summary>
    public static void Write(LuaApiContext ctx, LogLevel level, string message)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!ctx.Logger.IsEnabled(level)) return;
        if (!ctx.LogLimiter.TryTake())
        {
            ctx.Stats.RecordDroppedLogLine();
            return;
        }
        string line = StringSanitizer.Truncate(new string((message ?? string.Empty).Select(c => char.IsControl(c) && c != '\t' ? ' ' : c).ToArray()), LuaLimits.MaxLogLineLength);
        // The template is constant: the plugin's text is an argument, never a template.
        ctx.Logger.Log(level, "[lua:{PluginId}] {Message}", ctx.PluginId, line);
    }

    private static void RegisterTime(Script script, LuaApiContext ctx)
    {
        var time = new Table(script);
        time["now"] = DynValue.NewCallback((_, _) => DynValue.NewString(LuaApiContext.Iso(ctx.Services.Time.GetUtcNow())), "time.now");
        time["unix"] = DynValue.NewCallback((_, _) => DynValue.NewNumber(ctx.Services.Time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0), "time.unix");
        time["monotonic"] = DynValue.NewCallback((_, _) =>
            DynValue.NewNumber(Math.Round(ctx.Services.Time.GetElapsedTime(ctx.StartedTimestamp).TotalMilliseconds, 3)), "time.monotonic");
        time["parse"] = DynValue.NewCallback((_, args) =>
        {
            string? text = LuaApiContext.String(args, 0);
            if (text == null) return LuaApiContext.Refuse("expected an ISO 8601 string");
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? DynValue.NewNumber(parsed.ToUnixTimeMilliseconds() / 1000.0)
                : LuaApiContext.Refuse($"'{StringSanitizer.Truncate(text, 64)}' is not a date");
        }, "time.parse");
        time["iso"] = DynValue.NewCallback((_, args) =>
        {
            double? unix = LuaApiContext.Number(args, 0);
            if (unix is not { } seconds || !double.IsFinite(seconds) || Math.Abs(seconds) > 253_402_300_799) return LuaApiContext.Refuse("expected Unix seconds");
            return DynValue.NewString(LuaApiContext.Iso(DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(seconds * 1000))));
        }, "time.iso");
        script.Globals["time"] = time;
    }

    private static void RegisterJson(Script script)
    {
        var json = new Table(script);
        json["encode"] = DynValue.NewCallback((_, args) =>
        {
            if (args.Count == 0) return LuaApiContext.Refuse("nothing to encode");
            // Counted before any text is built (security review r9 N1), then the text itself is checked.
            if (!LuaValues.TryToJsonNode(args[0], LuaLimits.MaxReturnValueNodes, LuaLimits.MaxJsonChars, out var node))
                return LuaApiContext.Refuse($"the value is larger than {LuaLimits.MaxJsonChars} characters");
            string text = node?.ToJsonString() ?? "null";
            return text.Length > LuaLimits.MaxJsonChars
                ? LuaApiContext.Refuse($"the JSON text is longer than {LuaLimits.MaxJsonChars} characters")
                : DynValue.NewString(text);
        }, "json.encode");
        json["decode"] = DynValue.NewCallback((_, args) =>
        {
            string? text = LuaApiContext.String(args, 0);
            if (text == null) return LuaApiContext.Refuse("expected a JSON string");
            if (text.Length > LuaLimits.MaxJsonChars) return LuaApiContext.Refuse($"the JSON text is longer than {LuaLimits.MaxJsonChars} characters");
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions { MaxDepth = LuaValues.MaxDepth });
                return LuaValues.JsonElementToDynValue(script, document.RootElement);
            }
            catch (System.Text.Json.JsonException ex)
            {
                return LuaApiContext.Refuse("invalid JSON: " + ex.Message);
            }
        }, "json.decode");
        script.Globals["json"] = json;
    }
}
