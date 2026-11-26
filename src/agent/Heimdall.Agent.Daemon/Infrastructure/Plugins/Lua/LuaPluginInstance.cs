namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;
using Heimdall.Contracts.Plugins;
using Heimdall.Lua.Sandbox;
using Microsoft.Extensions.Logging;
using MoonSharp.Interpreter;

/// <summary>Outcome of one call into a Lua plugin instance.</summary>
/// <param name="BudgetExceeded">The call overran its time or memory budget (or was abandoned inside a host call): the instance is dead.</param>
/// <param name="Cancelled">The call was cancelled (the plugin is stopping): the instance is dead.</param>
public sealed record LuaCallResult(bool Success, DynValue Value, string? Error, bool BudgetExceeded = false, bool Cancelled = false)
{
    public static LuaCallResult Ok(DynValue value) => new(true, value, null);
    public static LuaCallResult Failed(string error, bool budgetExceeded = false, bool cancelled = false) => new(false, DynValue.Nil, error, budgetExceeded, cancelled);
}

/// <summary>
/// One loaded Lua plugin: a hardened script (<see cref="LuaSandbox"/>) with the agent API tables registered, the
/// plugin's signed entrypoint and a guard. Calls are serialized (one at a time) and each runs on a worker thread under
/// its own budget: time (the guard checks the deadline every 1,024 instructions; a call stuck inside one host call is
/// abandoned after the budget plus <see cref="LuaLimits.AbandonGrace"/>), allocation on the executing thread, and
/// callback depth. A call that overran its budget, was abandoned or cancelled leaves the instance dead: every later
/// call fails at once, and the owner (command run, service runtime) treats it as a crash. A Lua error in a call is an
/// error of that call only.
/// </summary>
public sealed class LuaPluginInstance
{
    private readonly Script _script;
    private readonly LuaSandboxGuard _guard;
    private readonly LuaApiContext _ctx;
    private readonly string _entrypoint;
    private readonly string _source;
    private readonly IReadOnlyDictionary<string, string> _files;
    private readonly Dictionary<string, DynValue> _modules = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile string? _dead;
    private long _callStarted;
    private long _callDeadlineTicks;

    private LuaPluginInstance(Script script, LuaSandboxGuard guard, LuaApiContext ctx, string entrypoint, string source, IReadOnlyDictionary<string, string> files)
    {
        _script = script;
        _guard = guard;
        _ctx = ctx;
        _entrypoint = entrypoint;
        _source = source;
        _files = files;
    }

    /// <summary>Why the instance cannot be called any more, or null while it can.</summary>
    public string? Dead => _dead;

    public LuaApiContext Context => _ctx;

    /// <summary>
    /// Whether a call has been running longer than its budget plus the abandon grace (a host call that does not return).
    /// </summary>
    public bool IsStuck
    {
        get
        {
            long started = Interlocked.Read(ref _callStarted);
            return started != 0 && Stopwatch.GetTimestamp() > Interlocked.Read(ref _callDeadlineTicks);
        }
    }

    /// <summary>
    /// Builds the instance of <paramref name="bundle"/> (its signed files) without running anything. Print output goes to
    /// <paramref name="output"/> (a command run) or, when null, to the agent log (a service).
    /// </summary>
    public static LuaPluginInstance Create(PluginPackageBundle bundle, LuaApiContext ctx, LuaOutputBuffer? output)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(ctx);
        var files = bundle.Files.ToDictionary(p => NormalizePath(p.Key), p => p.Value, StringComparer.OrdinalIgnoreCase);
        string entrypoint = NormalizePath(bundle.Manifest.Entrypoint);
        if (!files.TryGetValue(entrypoint, out var source))
            throw new InvalidOperationException($"The Lua entrypoint '{bundle.Manifest.Entrypoint}' is not a file of the package.");

        var options = new LuaSandboxOptions
        {
            MaxExecutionTime = PluginLuaOptions.CallBudget(bundle.Manifest.Lua),
            MaxAllocatedBytes = PluginLuaOptions.MemoryBytes(bundle.Manifest.Lua),
            MaxScriptLength = LuaLimits.MaxScriptLength,
            MaxOutputLines = LuaLimits.MaxOutputLines,
            MaxOutputLength = LuaLimits.MaxOutputChars,
            AbandonGracePeriod = LuaLimits.AbandonGrace
        };
        if (LuaSandbox.Refusal(source, options) is { } refusal) throw new InvalidOperationException($"{bundle.Manifest.Entrypoint}: {refusal}");

        Action<string> print = output != null
            ? output.Append
            : line => AgentLuaApi.Write(ctx, LogLevel.Information, line);
        var script = LuaSandbox.CreateScript(options, print);
        var guard = new LuaSandboxGuard(options, CancellationToken.None);
        guard.Attach(script);
        ctx.Guard = guard;

        var instance = new LuaPluginInstance(script, guard, ctx, entrypoint, source, files);
        AgentLuaApi.Register(script, ctx);
        KvLuaApi.Register(script, ctx, new LuaKeyValueStore(ctx.Plugin.DataDirectory));
        PlcLuaApi.Register(script, ctx);
        TelemetryLuaApi.Register(script, ctx);
        SystemLuaApi.Register(script, ctx);
        FsLuaApi.Register(script, ctx);
        HttpLuaApi.Register(script, ctx);
        script.Globals["require"] = DynValue.NewCallback((_, args) => instance.Require(LuaApiContext.String(args, 0), options), "require");
        return instance;
    }

    /// <summary>Runs the entrypoint (its top-level code defines the handlers) within <paramref name="budget"/>.</summary>
    public Task<LuaCallResult> LoadAsync(TimeSpan budget, CancellationToken cancellationToken) =>
        RunAsync(() => _script.DoString(_source, null, _entrypoint), budget, cancellationToken);

    /// <summary>Whether the script defines a global function <paramref name="name"/> (after <see cref="LoadAsync"/>).</summary>
    public bool HasFunction(string name) => _script.Globals.Get(name).Type == DataType.Function;

    /// <summary>The script's global <paramref name="name"/> converted to plain data (e.g. a command plugin's <c>result</c>).</summary>
    public DynValue Global(string name) => _script.Globals.Get(name);

    /// <summary>Calls the global function <paramref name="name"/> with <paramref name="args"/> (converted to Lua values).</summary>
    public Task<LuaCallResult> CallAsync(string name, TimeSpan budget, CancellationToken cancellationToken, params object?[] args) =>
        RunAsync(() =>
        {
            var function = _script.Globals.Get(name);
            if (function.Type != DataType.Function) throw new ScriptRuntimeException($"'{name}' is not a function.");
            var values = args.Select(a => LuaValues.ToDynValue(_script, a)).ToArray();
            return _script.Call(function, values);
        }, budget, cancellationToken);

    /// <summary>Makes the instance unusable (the owner gave up on it, e.g. a kill); a running call stops at its next instruction.</summary>
    public void Abandon(string reason)
    {
        _dead ??= reason;
        _guard.Abort(reason);
    }

    private async Task<LuaCallResult> RunAsync(Func<DynValue> body, TimeSpan budget, CancellationToken cancellationToken)
    {
        if (_dead is { } dead) return LuaCallResult.Failed(dead);
        var wait = budget + LuaLimits.AbandonGrace;
        try
        {
            if (!await _lock.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
                return LuaCallResult.Failed("The plugin is busy with another call.");
        }
        catch (OperationCanceledException)
        {
            return LuaCallResult.Failed("Cancelled before the call started.", cancelled: true);
        }

        bool release = true;
        var watch = Stopwatch.StartNew();
        try
        {
            if (_dead is { } deadNow) return LuaCallResult.Failed(deadNow);
            Interlocked.Exchange(ref _callDeadlineTicks, Stopwatch.GetTimestamp() + (long)(wait.TotalSeconds * Stopwatch.Frequency));
            Interlocked.Exchange(ref _callStarted, Stopwatch.GetTimestamp());
            var execution = Task.Run(() =>
            {
                _guard.Begin(budget, cancellationToken);
                var value = body();
                _guard.ThrowIfViolated();
                return value;
            }, CancellationToken.None);

            using (var watchdogCancel = new CancellationTokenSource())
            {
                var watchdog = Task.Delay(wait, watchdogCancel.Token);
                var completed = await Task.WhenAny(execution, watchdog).ConfigureAwait(false);
                await watchdogCancel.CancelAsync().ConfigureAwait(false);
                if (completed != execution)
                {
                    // Stuck inside one host call the instruction guard cannot interrupt: give the instance up. Its lock is
                    // never released, so nothing else runs on the abandoned script.
                    string reason = $"Abandoned: a call did not return within its budget of {budget.TotalMilliseconds:0} ms plus {LuaLimits.AbandonGrace.TotalSeconds:0} s.";
                    Abandon(reason);
                    release = false;
                    _ = execution.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    _ctx.Stats.RecordBudgetOverrun(reason, _ctx.Services.Time.GetUtcNow());
                    return LuaCallResult.Failed(reason, budgetExceeded: true);
                }
            }

            var result = await execution.ConfigureAwait(false);
            _ctx.Stats.RecordCall(watch.Elapsed);
            return LuaCallResult.Ok(result);
        }
        catch (Exception ex) when (_guard.Violation != null)
        {
            string violation = _guard.Violation!;
            _dead ??= violation;
            _ctx.Stats.RecordCall(watch.Elapsed);
            if (cancellationToken.IsCancellationRequested)
                return LuaCallResult.Failed(violation, cancelled: true);
            _ctx.Stats.RecordBudgetOverrun(violation, _ctx.Services.Time.GetUtcNow());
            _ctx.Logger.LogWarning("Lua plugin '{PluginId}' overran its budget: {Reason} ({Type})", _ctx.PluginId, violation, ex.GetType().Name);
            return LuaCallResult.Failed(violation, budgetExceeded: true);
        }
        catch (InterpreterException ex)
        {
            // The script chooses this text (error("...")): cut and without control characters, so it cannot forge log
            // lines or write a megabyte per line wherever it goes (log, status, command output; security review r9 N4).
            string error = "Lua error: " + LuaApiContext.Printable(ex.DecoratedMessage ?? ex.Message, LuaLimits.MaxLogLineLength);
            _ctx.Stats.RecordCall(watch.Elapsed);
            _ctx.Stats.RecordError(error, _ctx.Services.Time.GetUtcNow());
            return LuaCallResult.Failed(error);
        }
        catch (IndexOutOfRangeException)
        {
            // MoonSharp's fixed-size VM stacks overflow this way on unbounded recursion; the VM state is not trusted after it.
            const string error = "Lua error: stack overflow (recursion too deep).";
            _dead ??= error;
            _ctx.Stats.RecordError(error, _ctx.Services.Time.GetUtcNow());
            return LuaCallResult.Failed(error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string error = $"Host error: {ex.GetType().Name}: {LuaApiContext.Printable(ex.Message, LuaLimits.MaxLogLineLength)}";
            _dead ??= error;
            _ctx.Stats.RecordError(error, _ctx.Services.Time.GetUtcNow());
            _ctx.Logger.LogError(ex, "Lua plugin '{PluginId}' failed in a host call.", _ctx.PluginId);
            return LuaCallResult.Failed(error);
        }
        finally
        {
            Interlocked.Exchange(ref _callStarted, 0);
            if (release) _lock.Release();
        }
    }

    /// <summary>
    /// <c>require(name)</c>: runs another <c>.lua</c> file of the plugin's own signed package once (<c>a.b</c> =
    /// <c>a/b.lua</c>) and returns its value (true when it returns nothing). There is no file-system or library search.
    /// </summary>
    private DynValue Require(string? name, LuaSandboxOptions options)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..", StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal) || name.StartsWith('/'))
            throw new ScriptRuntimeException("require: expected a module name of the plugin's package (e.g. 'lib.filters').");
        string path = NormalizePath(name.EndsWith(PluginRuntimes.LuaEntrypointExtension, StringComparison.OrdinalIgnoreCase) ? name : name.Replace('.', '/') + PluginRuntimes.LuaEntrypointExtension);
        if (_modules.TryGetValue(path, out var cached)) return cached;
        if (!_files.TryGetValue(path, out var code)) throw new ScriptRuntimeException($"require: '{path}' is not a file of the plugin's package.");
        if (LuaSandbox.Refusal(code, options) is { } refusal) throw new ScriptRuntimeException($"require: {path}: {refusal}");
        _modules[path] = DynValue.True;   // a module that requires itself sees true instead of recursing
        using (_guard.EnterCallback())
        {
            var value = _script.DoString(code, null, path);
            var module = value.IsNil() || value.Type == DataType.Void ? DynValue.True : value;
            _modules[path] = module;
            return module;
        }
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/').TrimStart('.', '/');
}
