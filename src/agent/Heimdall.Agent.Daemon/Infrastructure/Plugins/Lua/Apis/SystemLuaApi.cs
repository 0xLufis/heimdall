namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using MoonSharp.Interpreter;

/// <summary>
/// <c>system.metrics()</c>: CPU, memory and disk of this host, the agent's working set. No capability (the agent reports
/// the same in its system report). A value that cannot be read is nil, never a guess.
/// </summary>
public static class SystemLuaApi
{
    public static void Register(Script script, LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        var system = new Table(script);
        system["metrics"] = DynValue.NewCallback((_, _) =>
        {
            var m = ctx.Services.Metrics.Read(ctx.Plugin.DataDirectory);
            var result = new Table(script);
            result["cpu_percent"] = Number(m.CpuPercent);

            var memory = new Table(script);
            memory["total_bytes"] = Number(m.MemoryTotalBytes);
            memory["available_bytes"] = Number(m.MemoryAvailableBytes);
            memory["used_percent"] = m is { MemoryTotalBytes: > 0, MemoryAvailableBytes: { } available }
                ? DynValue.NewNumber(Math.Round((m.MemoryTotalBytes.Value - available) * 100.0 / m.MemoryTotalBytes.Value, 1))
                : DynValue.Nil;
            result["memory"] = memory;

            var disk = new Table(script);
            disk["path"] = m.DiskPath is { } path ? DynValue.NewString(path) : DynValue.Nil;
            disk["total_bytes"] = Number(m.DiskTotalBytes);
            disk["free_bytes"] = Number(m.DiskFreeBytes);
            disk["used_percent"] = m is { DiskTotalBytes: > 0, DiskFreeBytes: { } free }
                ? DynValue.NewNumber(Math.Round((m.DiskTotalBytes.Value - free) * 100.0 / m.DiskTotalBytes.Value, 1))
                : DynValue.Nil;
            result["disk"] = disk;

            result["uptime_s"] = Number(m.UptimeSeconds);
            var process = new Table(script);
            process["working_set_bytes"] = Number(m.ProcessWorkingSetBytes);
            result["agent_process"] = process;
            return DynValue.NewTable(result);
        }, "system.metrics");
        script.Globals["system"] = system;
    }

    private static DynValue Number(double? value) => value is { } v && double.IsFinite(v) ? DynValue.NewNumber(v) : DynValue.Nil;

    private static DynValue Number(long? value) => value is { } v ? DynValue.NewNumber(v) : DynValue.Nil;
}
