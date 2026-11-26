namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Contracts.Plugins;
using Heimdall.Lua.Sandbox;
using Microsoft.Extensions.Logging;
using MoonSharp.Interpreter;

/// <summary>One PLC point as the Lua API names it: <c>&lt;driver&gt;/&lt;field&gt;</c>.</summary>
public sealed record LuaPlcPoint(string Symbol, string Driver, string Kind, PlcPointSample Sample);

/// <summary>
/// <c>plc</c>: the latest values of the points the agent's PLC drivers read (<c>AgentConfig.PlcDrivers</c>), capability
/// <c>plc.read</c>. A symbol is <c>&lt;driver name&gt;/&lt;field&gt;</c>, or the field alone when exactly one driver has it.
/// Values are what the driver read (scaled), never invented: a point that was never read or whose last reading was bad
/// answers nil with the reason.
/// <para>
/// <c>plc.write(symbol, value)</c> and <c>plc.command(driver, command, params)</c> need <c>plc.write</c> and write only into
/// the command inbox of the Heimdall bridge block of an ADS driver (<see cref="IPlcWriter"/>, <c>Ads.BridgeInstance</c>);
/// the symbol of plc.write is <c>&lt;driver&gt;/&lt;member path inside stCommand&gt;</c>. Every attempt that passed the
/// capability check is audited (<see cref="IPlcWriteAudit"/>; refusals at most once per second and the same reason at
/// most once a minute, the rest counted into the next record), and refused when the agent cannot audit it durably. Rate limit <see cref="LuaLimits.PlcWritesPerSecond"/>.
/// </para>
/// </summary>
public static class PlcLuaApi
{
    public const char Separator = '/';

    public static void Register(Script script, LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        var plc = new Table(script);
        const string read = PluginCapabilityNames.PlcRead;

        plc["read"] = DynValue.NewCallback((_, args) =>
        {
            if (!ctx.Allows("plc.read", read)) return LuaApiContext.Denied(read);
            var (point, problem) = Resolve(ctx, LuaApiContext.String(args, 0));
            if (point == null) return LuaApiContext.Refuse(problem!);
            return Value(point, out var reason) is { } value ? LuaValues.ToDynValue(script, value) : LuaApiContext.Refuse(reason!);
        }, "plc.read");

        plc["sample"] = DynValue.NewCallback((_, args) =>
        {
            if (!ctx.Allows("plc.sample", read)) return LuaApiContext.Denied(read);
            var (point, problem) = Resolve(ctx, LuaApiContext.String(args, 0));
            return point == null ? LuaApiContext.Refuse(problem!) : DynValue.NewTable(SampleTable(script, point));
        }, "plc.sample");

        plc["read_many"] = DynValue.NewCallback((_, args) =>
        {
            if (!ctx.Allows("plc.read_many", read)) return LuaApiContext.Denied(read);
            var symbols = LuaApiContext.TableArg(args, 0);
            if (symbols == null) return LuaApiContext.Refuse("expected an array of symbols");
            var values = new Table(script);
            var missing = new Table(script);
            var points = Points(ctx);
            foreach (var entry in symbols.Values.Take(LuaLimits.MaxListEntries))
            {
                if (entry.Type != DataType.String) continue;
                var (point, problem) = Resolve(points, entry.String);
                if (point == null)
                {
                    missing[entry.String] = problem;
                    continue;
                }
                if (Value(point, out var reason) is { } value) values[entry.String] = LuaValues.ToDynValue(script, value);
                else missing[entry.String] = reason;
            }
            return DynValue.NewTuple(DynValue.NewTable(values), DynValue.NewTable(missing));
        }, "plc.read_many");

        plc["symbols"] = DynValue.NewCallback((_, _) =>
        {
            if (!ctx.Allows("plc.symbols", read)) return LuaApiContext.Denied(read);
            var list = new Table(script);
            int i = 1;
            foreach (var point in Points(ctx).Take(LuaLimits.MaxListEntries)) list[i++] = SampleTable(script, point);
            return DynValue.NewTable(list);
        }, "plc.symbols");

        plc["drivers"] = DynValue.NewCallback((_, _) =>
        {
            if (!ctx.Allows("plc.drivers", read)) return LuaApiContext.Denied(read);
            var list = new Table(script);
            int i = 1;
            foreach (var health in ctx.Services.Plc?.GetHealth() ?? Array.Empty<PlcDriverHealth>())
            {
                var row = new Table(script);
                row["name"] = health.Name;
                row["kind"] = health.Kind;
                row["endpoint"] = health.Endpoint;
                row["state"] = health.State;
                row["connected"] = health.Connected;
                row["last_read_at"] = health.LastReadAt is { } lastRead ? DynValue.NewString(LuaApiContext.Iso(lastRead)) : DynValue.Nil;
                row["last_error"] = health.LastError is { } lastError ? DynValue.NewString(lastError) : DynValue.Nil;
                row["points_configured"] = health.PointsConfigured;
                row["points_good"] = health.PointsGood;
                list[i++] = row;
            }
            return DynValue.NewTable(list);
        }, "plc.drivers");

        plc["write"] = DynValue.NewCallback((_, args) =>
        {
            const string write = PluginCapabilityNames.PlcWrite;
            if (!ctx.Allows("plc.write", write)) return LuaApiContext.Denied(write);
            string? symbol = LuaApiContext.String(args, 0);
            object? value = args.Count > 1 ? WriteValue(args[1]) : null;
            string valueText = args.Count > 1 ? ValueText(args[1]) : "nil";
            int slash = symbol?.IndexOf(Separator, StringComparison.Ordinal) ?? -1;
            string driverName = slash > 0 ? symbol![..slash] : symbol ?? string.Empty;
            string member = slash > 0 ? symbol![(slash + 1)..] : string.Empty;
            var attempt = new PlcWriteAttempt("plc.write", driverName, member, valueText);
            string? problem = slash <= 0 || member.Length == 0 ? "expected '<driver>/<member of stCommand>' (e.g. 'cx-1/nMode'; the command itself is sent with plc.command)" : null;
            return Finish(ctx, attempt, problem, (writer, token) => writer.WriteCommandMemberAsync(member, value, token));
        }, "plc.write");

        plc["command"] = DynValue.NewCallback((_, args) =>
        {
            const string write = PluginCapabilityNames.PlcWrite;
            if (!ctx.Allows("plc.command", write)) return LuaApiContext.Denied(write);
            string driverName = LuaApiContext.String(args, 0) ?? string.Empty;
            double? command = LuaApiContext.Number(args, 1);
            var parameters = new List<double>();
            string? problem = command == null ? "expected a command number" : null;
            if (args.Count > 2 && !args[2].IsNil())
            {
                if (LuaApiContext.TableArg(args, 2) is not { } list) problem ??= "params must be an array of numbers";
                else
                {
                    int length = list.Length;
                    if (length != list.Pairs.Count()) problem ??= "params must be an array of numbers (1..n, no other keys)";
                    if (length > AdsPlcDriver.CommandParameterCount) problem ??= $"a command takes at most {AdsPlcDriver.CommandParameterCount} parameters, got {length}";
                    for (int i = 1; i <= Math.Min(length, AdsPlcDriver.CommandParameterCount); i++)
                    {
                        if (list.Get(i) is { Type: DataType.Number } number) parameters.Add(number.Number);
                        else problem ??= $"params[{i}] is not a number";
                    }
                }
            }
            string valueText = string.Create(CultureInfo.InvariantCulture,
                $"command {(command is { } c ? Format(c) : ValueText(args.Count > 1 ? args[1] : DynValue.Nil))}, params [{string.Join(", ", parameters.Select(Format))}]");
            var attempt = new PlcWriteAttempt("plc.command", driverName, AdsPlcDriver.CommandMember, valueText);
            if (driverName.Length == 0) problem ??= "expected the driver name";
            return Finish(ctx, attempt, problem, (writer, token) => writer.SendCommandAsync(command!.Value, parameters, token), requestIdResult: true);
        }, "plc.command");

        script.Globals["plc"] = plc;
    }

    private sealed record PlcWriteAttempt(string Function, string Driver, string Symbol, string Value);

    /// <summary>
    /// Runs a write after the checks every write shares (audit path, rate limit, argument problem, driver exists and can
    /// write), audits the outcome and answers Lua: <c>true</c> (plc.write) or the request id (plc.command), or
    /// <c>nil, reason</c>. <paramref name="problem"/> is a refusal decided from the arguments alone.
    /// </summary>
    private static DynValue Finish(LuaApiContext ctx, PlcWriteAttempt attempt, string? problem,
        Func<IPlcWriter, CancellationToken, Task<PlcWriteResult>> run, bool requestIdResult = false)
    {
        var audit = ctx.Services.PlcWriteAudit;
        string? cannotAudit = null;
        if (audit == null) cannotAudit = "this agent has no audit path for them";
        else if (!audit.CanRecord(out var why)) cannotAudit = why;
        if (cannotAudit != null)
        {
            // Fail closed: a write that cannot be audited durably is not made.
            if (ctx.TryLog()) ctx.Logger.LogWarning("Lua plugin '{PluginId}': {Function} refused: {Reason}", ctx.PluginId, attempt.Function, cannotAudit);
            return LuaApiContext.Refuse("PLC writes are refused: " + cannotAudit);
        }
        if (!ctx.PlcWriteLimiter.TryTake())
        {
            string limited = string.Create(CultureInfo.InvariantCulture, $"rate limit: more than {LuaLimits.PlcWritesPerSecond} PLC writes per second");
            Audit(ctx, attempt, PlcWriteResult.Refused(limited));
            return LuaApiContext.Refuse(limited);
        }

        PlcWriteResult result;
        try
        {
            result = Execute(ctx, attempt, problem, run);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not ScriptRuntimeException)
        {
            // An unexpected error of the driver or the ADS library: whether something was sent is unknown, so "failed".
            ctx.Logger.LogWarning(ex, "Lua plugin '{PluginId}': {Function} failed", ctx.PluginId, attempt.Function);
            result = new PlcWriteResult(false, true, $"the write failed: {ex.GetType().Name}: {ex.Message}");
        }
        Audit(ctx, attempt, result);
        if (!result.Accepted) return LuaApiContext.Refuse(result.Reason ?? result.Outcome);
        return requestIdResult && result.RequestId is { } id ? DynValue.NewNumber(id) : DynValue.True;
    }

    private static PlcWriteResult Execute(LuaApiContext ctx, PlcWriteAttempt attempt, string? problem, Func<IPlcWriter, CancellationToken, Task<PlcWriteResult>> run)
    {
        if (problem != null) return PlcWriteResult.Refused(problem);
        var driver = (ctx.Services.Plc?.Drivers ?? Array.Empty<IPlcDriver>())
            .FirstOrDefault(d => string.Equals(d.Config.Name, attempt.Driver, StringComparison.Ordinal));
        if (driver == null) return PlcWriteResult.Refused($"unknown driver '{PlcWriteAuditReport.Clean(attempt.Driver, 64)}'");
        if (driver is not IPlcWriter writer)
            return PlcWriteResult.Refused($"PLC writes are not supported by the agent's {driver.Config.Kind} driver; only the ADS driver writes, into the Heimdall bridge block");

        var budget = ctx.RemainingBudget(LuaLimits.MaxPlcWriteTime);
        if (budget <= TimeSpan.Zero) return PlcWriteResult.Refused("the call's time budget is spent");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ctx.Guard?.CancellationToken ?? CancellationToken.None);
        cancel.CancelAfter(budget);
        try
        {
            // A Lua call is synchronous: the host call blocks the script's own thread, bounded by the call budget.
            return run(writer, cancel.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Cancelled while waiting for another write of this driver to finish: nothing of this call was sent.
            return PlcWriteResult.Refused(string.Create(CultureInfo.InvariantCulture, $"timed out after {budget.TotalMilliseconds:0} ms waiting for the driver"));
        }
    }

    private static void Audit(LuaApiContext ctx, PlcWriteAttempt attempt, PlcWriteResult result)
    {
        if (result.Outcome == PlcWriteResult.OutcomeRefused && !ctx.AuditPlcWriteRefusal(result.Reason)) return;
        var record = new PlcWriteAuditRecord(ctx.PluginId, attempt.Function, attempt.Driver, attempt.Symbol, attempt.Value, result.Outcome,
            result.Reason, ctx.Services.Time.GetUtcNow(), result.Target, result.RequestId, ctx.TakeSuppressedPlcWriteRefusals());
        if (!ctx.Services.PlcWriteAudit!.Record(record) && result.Accepted)
            ctx.Logger.LogError("Lua plugin '{PluginId}': {Function} was written but its audit record could not be stored durably (it is in the agent log)",
                ctx.PluginId, attempt.Function);
    }

    /// <summary>The value of a write as the driver takes it: a number as double, a boolean, otherwise the Lua type name (refused).</summary>
    private static object? WriteValue(DynValue value) => value.Type switch
    {
        DataType.Number => value.Number,
        DataType.Boolean => value.Boolean,
        DataType.Nil or DataType.Void => null,
        _ => value.Type.ToString().ToLowerInvariant()
    };

    private static string ValueText(DynValue value) => value.Type switch
    {
        DataType.Number => Format(value.Number),
        DataType.Boolean => value.Boolean ? "true" : "false",
        DataType.Nil or DataType.Void => "nil",
        DataType.String => "\"" + PlcWriteAuditReport.Clean(value.String, 64) + "\"",
        _ => "<" + value.Type.ToString().ToLowerInvariant() + ">"
    };

    private static string Format(double number) => number.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Every point the running drivers have read at least once, as <c>driver/field</c>.</summary>
    public static List<LuaPlcPoint> Points(LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var points = new List<LuaPlcPoint>();
        foreach (var driver in ctx.Services.Plc?.Drivers ?? Array.Empty<IPlcDriver>())
        {
            foreach (var (field, sample) in driver.Values)
                points.Add(new LuaPlcPoint(driver.Config.Name + Separator + field, driver.Config.Name, driver.Config.Kind, sample));
        }
        return points;
    }

    private static (LuaPlcPoint? Point, string? Problem) Resolve(LuaApiContext ctx, string? symbol) => Resolve(Points(ctx), symbol);

    private static (LuaPlcPoint? Point, string? Problem) Resolve(List<LuaPlcPoint> points, string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return (null, "expected a symbol ('<driver>/<field>' or a field)");
        var exact = points.FirstOrDefault(p => string.Equals(p.Symbol, symbol, StringComparison.Ordinal));
        if (exact != null) return (exact, null);
        if (symbol.Contains(Separator, StringComparison.Ordinal)) return (null, $"unknown symbol '{symbol}' (not configured, or not read yet)");
        var byField = points.Where(p => string.Equals(p.Sample.Field, symbol, StringComparison.Ordinal)).ToList();
        return byField.Count switch
        {
            1 => (byField[0], null),
            0 => (null, $"unknown symbol '{symbol}' (not configured, or not read yet)"),
            _ => (null, $"'{symbol}' is read by {byField.Count} drivers; name one ('{byField[0].Symbol}')")
        };
    }

    private static object? Value(LuaPlcPoint point, out string? reason)
    {
        reason = null;
        if (point.Sample.Value == null) reason = $"'{point.Symbol}' has not been read yet";
        else if (!point.Sample.IsGood) reason = $"'{point.Symbol}' has bad quality (last reading {LuaApiContext.Iso(point.Sample.Timestamp)})";
        return reason == null ? point.Sample.Value : null;
    }

    /// <summary>The sample of a point as a Lua table: <c>{ symbol, driver, field, kind, value, good, timestamp }</c>.</summary>
    public static Table SampleTable(Script script, LuaPlcPoint point)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(point);
        var row = new Table(script);
        row["symbol"] = point.Symbol;
        row["driver"] = point.Driver;
        row["field"] = point.Sample.Field;
        row["kind"] = point.Kind;
        row["value"] = LuaValues.ToDynValue(script, point.Sample.Value);
        row["good"] = point.Sample.IsGood && point.Sample.Value != null;
        row["timestamp"] = LuaApiContext.Iso(point.Sample.Timestamp);
        return row;
    }
}
