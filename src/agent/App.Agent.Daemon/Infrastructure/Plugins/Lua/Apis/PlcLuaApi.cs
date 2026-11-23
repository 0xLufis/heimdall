namespace App.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Collections.Generic;
using System.Linq;
using App.Agent.Daemon.Infrastructure.Plc;
using App.Contracts.Plugins;
using App.Lua.Sandbox;
using MoonSharp.Interpreter;

/// <summary>One PLC point as the Lua API names it: <c>&lt;driver&gt;/&lt;field&gt;</c>.</summary>
public sealed record LuaPlcPoint(string Symbol, string Driver, string Kind, PlcPointSample Sample);

/// <summary>
/// <c>plc</c>: the latest values of the points the agent's PLC drivers read (<c>AgentConfig.PlcDrivers</c>), capability
/// <c>plc.read</c>; <c>plc.write</c> needs <c>plc.write</c> and answers that no driver supports writes yet. A symbol is
/// <c>&lt;driver name&gt;/&lt;field&gt;</c>, or the field alone when exactly one driver has it. Values are what the driver
/// read (scaled), never invented: a point that was never read or whose last reading was bad answers nil with the reason.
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
            var (point, problem) = Resolve(ctx, LuaApiContext.String(args, 0));
            if (point == null) return LuaApiContext.Refuse(problem!);
            // None of the drivers (OPC UA, Modbus TCP, ADS, OPC UA PubSub) writes yet; say so instead of pretending.
            return LuaApiContext.Refuse($"PLC writes are not supported by the agent's {point.Kind} driver yet");
        }, "plc.write");

        script.Globals["plc"] = plc;
    }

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
