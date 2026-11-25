namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using TwinCAT;
using TwinCAT.Ads;
using TwinCAT.Ads.TypeSystem;
using TwinCAT.TypeSystem;

/// <summary>
/// <see cref="IAdsConnection"/> on Beckhoff's <c>TwinCAT.Ads.AdsClient</c> with the symbol loader
/// (symbol access by instance path, typed values, on-change notifications). With
/// <c>RouterMode = Embedded</c> the route to the target is registered with the agent's
/// <see cref="AdsRouterService"/> first. A new PLC program (the target's symbol version changed) and the
/// 0-size notifications a target sends for invalid handles raise <see cref="Invalidated"/>.
/// <para>
/// Not verified against a TwinCAT runtime (none is available to the test suite): symbol lookup of
/// nested members and array elements, value types of structured symbols, writes
/// (<c>IValueSymbol.WriteValueAsync</c>) and notification behaviour after a PLC online change or program
/// download rely on Beckhoff's documented behaviour.
/// </para>
/// </summary>
public sealed class BeckhoffAdsConnection : IAdsConnection
{
    private readonly PlcDriverConfig _config;
    private readonly AdsRouterService _router;
    private readonly AdsClient _client = new();
    private readonly List<(IValueSymbol Symbol, EventHandler<ValueChangedEventArgs> Handler)> _subscriptions = new();
    private ISymbolLoader? _loader;
    private bool _symbolVersionRegistered;

    public BeckhoffAdsConnection(PlcDriverConfig config, AdsRouterService router)
    {
        _config = config;
        _router = router;
    }

    public event EventHandler<string>? Invalidated;

    private AdsDriverOptions Options => _config.Ads ?? new AdsDriverOptions();

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var (netId, port) = PlcMemoryBlockBuilder.SplitAmsAddress(_config.Endpoint);
        var target = AmsNetId.Parse(netId);
        if (string.Equals(Options.RouterMode, "Embedded", StringComparison.OrdinalIgnoreCase))
        {
            await _router.EnsureRouteAsync(_config, cancellationToken).ConfigureAwait(false);
        }

        _client.Timeout = Options.TimeoutMs;
        await _client.ConnectAsync(target, (int)port, cancellationToken).ConfigureAwait(false);
        _loader = SymbolLoaderFactory.Create(_client, SymbolLoaderSettings.Default);

        // "All registered notification handles are invalidated" when the PLC downloads a new program
        // (Beckhoff: AdsNotificationsInvalidated, AdsSymbolVersionChanged); the driver then starts over.
        _client.AdsNotificationsInvalidated += OnNotificationsInvalidated;
        try
        {
            var registered = await _client.RegisterSymbolVersionChangedAsync(OnSymbolVersionChanged, cancellationToken).ConfigureAwait(false);
            _symbolVersionRegistered = registered.ErrorCode == AdsErrorCode.NoError;
        }
        catch (AdsException)
        {
            // A target without the symbol version notification: the ADS state keep-alive still sees restarts.
        }
    }

    private void OnNotificationsInvalidated(object? sender, AdsNotificationsInvalidatedEventArgs e) =>
        Invalidated?.Invoke(this, "the target invalidated the ADS notifications");

    private void OnSymbolVersionChanged(object? sender, AdsSymbolVersionChangedEventArgs e) =>
        Invalidated?.Invoke(this, "the PLC symbol version changed (new program)");

    public async Task<string> ReadStateAsync(CancellationToken cancellationToken)
    {
        var result = await _client.ReadStateAsync(cancellationToken).ConfigureAwait(false);
        result.ThrowOnError();
        return result.State.AdsState.ToString();
    }

    public async Task<object?> ReadAsync(string symbolPath, CancellationToken cancellationToken)
    {
        var symbol = Find(symbolPath);
        // The loader returns a structure's raw memory (non-dynamic settings): say what it is instead of reading it.
        if (IsStructured(symbol.DataType)) return new AdsStructureValue(symbol.TypeName);
        var result = await symbol.ReadValueAsync(cancellationToken).ConfigureAwait(false);
        var error = (AdsErrorCode)result.ErrorCode;
        if (IsSymbolError(error)) throw new AdsSymbolException($"symbol {symbolPath}: {error}");
        if (error != AdsErrorCode.NoError) throw new AdsErrorException($"reading {symbolPath} failed", error);
        return result.Value;
    }

    public Task SubscribeAsync(string symbolPath, int cycleMs, Action<object?> onChange, CancellationToken cancellationToken)
    {
        var symbol = Find(symbolPath);
        if (IsStructured(symbol.DataType))
        {
            throw new AdsSymbolException($"symbol {symbolPath} is a structure ({symbol.TypeName}): configure its members as points");
        }
        symbol.NotificationSettings = new NotificationSettings(AdsTransMode.OnChange, Math.Max(1, cycleMs), 0);
        EventHandler<ValueChangedEventArgs> handler = (_, e) => onChange(e.Value);
        try
        {
            // Registers the ADS device notification on the target.
            symbol.ValueChanged += handler;
        }
        catch (AdsErrorException ex) when (IsSymbolError(ex.ErrorCode))
        {
            throw new AdsSymbolException($"symbol {symbolPath} cannot be monitored: {ex.ErrorCode}", ex);
        }
        catch (NotSupportedException ex)
        {
            // E.g. a property or reference the symbol loader cannot register a notification for.
            throw new AdsSymbolException($"symbol {symbolPath} cannot be monitored: {ex.Message}", ex);
        }
        lock (_subscriptions) _subscriptions.Add((symbol, handler));
        return Task.CompletedTask;
    }

    public AdsSymbolInfo Describe(string symbolPath)
    {
        var symbol = FindForWrite(symbolPath);
        var declared = symbol.DataType;
        var resolved = declared?.Resolve();
        AdsSymbolKind kind;
        if (symbol.IsReference || symbol.IsPointer || declared?.Category is DataTypeCategory.Reference or DataTypeCategory.Pointer
            || resolved?.Category is DataTypeCategory.Reference or DataTypeCategory.Pointer) kind = AdsSymbolKind.Reference;
        else if (symbol.IsProperty || resolved == null) kind = AdsSymbolKind.Other;
        else if (resolved.Category == DataTypeCategory.Primitive) kind = AdsSymbolKind.Primitive;
        else if (resolved.Category == DataTypeCategory.Array) kind = AdsSymbolKind.Array;
        else if (IsStructuredCategory(resolved.Category)) kind = AdsSymbolKind.Structured;
        else kind = AdsSymbolKind.Other;
        return new AdsSymbolInfo(symbol.InstancePath, symbol.TypeName, resolved?.Name, kind, symbol.IsReadOnly);
    }

    public async Task WriteAsync(string symbolPath, object value, CancellationToken cancellationToken)
    {
        if (FindForWrite(symbolPath) is not IValueSymbol symbol) throw new AdsSymbolException($"symbol {symbolPath} has no value to write");
        var result = await symbol.WriteValueAsync(value, cancellationToken).ConfigureAwait(false);
        var error = (AdsErrorCode)result.ErrorCode;
        if (IsSymbolError(error)) throw new AdsSymbolException($"symbol {symbolPath}: {error}");
        if (error != AdsErrorCode.NoError) throw new AdsErrorException($"writing {symbolPath} failed", error);
    }

    /// <summary>
    /// Finds a symbol by instance path for a write: the symbol table's own lookup first, then a walk from the root
    /// symbol (<c>&lt;POU or GVL&gt;.&lt;variable&gt;</c>) through the sub-symbols, member by member and array element by
    /// array element (<c>MAIN.fbBridge.stCommand.fParam[0]</c>), each step keyed by the instance path the symbol table
    /// gave the step before. An array element outside the declared bounds is not a sub-symbol, so it is not found.
    /// </summary>
    private ISymbol FindForWrite(string symbolPath)
    {
        var loader = _loader ?? throw new InvalidOperationException("not connected");
        var path = (symbolPath ?? string.Empty).Trim();
        if (loader.Symbols.TryGetInstance(path, out var direct)) return direct;

        var tokens = new List<(string? Name, string? Index)>();
        foreach (var part in path.Split('.'))
        {
            int bracket = part.IndexOf('[', StringComparison.Ordinal);
            tokens.Add((bracket < 0 ? part : part[..bracket], null));
            while (bracket >= 0)
            {
                int close = part.IndexOf(']', bracket);
                if (close < 0) throw new AdsSymbolException($"symbol {symbolPath} not found on {_config.Endpoint}");
                tokens.Add((null, part[(bracket + 1)..close]));
                bracket = part.IndexOf('[', close);
            }
        }

        for (int rootLength = Math.Min(2, tokens.Count); rootLength >= 1; rootLength--)
        {
            if (tokens.Take(rootLength).Any(t => t.Name == null)) continue;
            if (!loader.Symbols.TryGetInstance(string.Join('.', tokens.Take(rootLength).Select(t => t.Name)), out var current)) continue;
            for (int i = rootLength; i < tokens.Count && current != null; i++)
            {
                string key = tokens[i].Name != null ? current.InstancePath + "." + tokens[i].Name : current.InstancePath + "[" + tokens[i].Index + "]";
                current = current.SubSymbols.TryGetInstance(key, out var child) ? child : null;
            }
            if (current != null) return current;
        }
        throw new AdsSymbolException($"symbol {symbolPath} not found on {_config.Endpoint}");
    }

    /// <summary>
    /// ADS errors that concern one symbol (it cannot be read or monitored: unknown, wrong size or offset,
    /// access, notification not supported or the target's notification limit reached), as opposed to the
    /// connection or the target as a whole. Such a symbol is marked bad; the session goes on.
    /// </summary>
    public static bool IsSymbolError(AdsErrorCode error) => error is
        AdsErrorCode.DeviceSymbolNotFound or AdsErrorCode.DeviceInvalidOffset or AdsErrorCode.DeviceInvalidSize or
        AdsErrorCode.DeviceInvalidGroup or AdsErrorCode.DeviceInvalidAccess or AdsErrorCode.DeviceInvalidData or
        AdsErrorCode.DeviceInvalidParam or AdsErrorCode.DeviceInvalidArrayIndex or AdsErrorCode.DeviceSymbolNotActive or
        AdsErrorCode.DeviceAccessDenied or AdsErrorCode.DeviceServiceNotSupported or AdsErrorCode.DeviceTransModeNotSupported or
        AdsErrorCode.DeviceNoMoreHandles or AdsErrorCode.DeviceInvalidWatchsize;

    /// <summary>
    /// True for a structured type (after resolving aliases and references): STRUCT, UNION, function block, program,
    /// function, or an array of them. The symbol loader's default (non-dynamic) settings return such a value as its
    /// raw memory, which says nothing without decoding the members.
    /// </summary>
    public static bool IsStructured(IDataType? type)
    {
        var resolved = type?.Resolve();
        if (resolved == null) return false;
        return resolved.Category == DataTypeCategory.Array
            ? IsStructured((resolved as IArrayType)?.ElementType)
            : IsStructuredCategory(resolved.Category);
    }

    /// <summary>The categories of <see cref="IsStructured"/> (an array is decided by its element type).</summary>
    public static bool IsStructuredCategory(DataTypeCategory category) => category is
        DataTypeCategory.Struct or DataTypeCategory.Union or DataTypeCategory.FunctionBlock or DataTypeCategory.Program or DataTypeCategory.Function;

    /// <summary>Finds a symbol by instance path, descending into sub-symbols (<c>MAIN.stData.fValue</c>).</summary>
    private IValueSymbol Find(string symbolPath)
    {
        var loader = _loader ?? throw new InvalidOperationException("not connected");
        var path = (symbolPath ?? string.Empty).Trim();
        if (loader.Symbols.TryGetInstance(path, out var direct) && direct is IValueSymbol directValue) return directValue;

        // Root symbols are "<POU or GVL>.<variable>"; members below them are sub-symbols.
        var segments = path.Split('.');
        for (int rootLength = Math.Min(2, segments.Length); rootLength >= 1; rootLength--)
        {
            if (!loader.Symbols.TryGetInstance(string.Join('.', segments[..rootLength]), out var current)) continue;
            for (int i = rootLength; i < segments.Length && current != null; i++)
            {
                current = current.SubSymbols.TryGetInstance(string.Join('.', segments[..(i + 1)]), out var child) ? child : null;
            }
            if (current is IValueSymbol value) return value;
        }
        throw new AdsSymbolException($"symbol {symbolPath} not found on {_config.Endpoint}");
    }

    public ValueTask DisposeAsync()
    {
        lock (_subscriptions)
        {
            foreach (var (symbol, handler) in _subscriptions)
            {
                try
                {
                    symbol.ValueChanged -= handler;
                }
                catch (AdsException)
                {
                    // The notification handle is gone with the lost connection; nothing to release.
                }
            }
            _subscriptions.Clear();
        }
        _client.AdsNotificationsInvalidated -= OnNotificationsInvalidated;
        if (_symbolVersionRegistered)
        {
            _symbolVersionRegistered = false;
            try
            {
                _client.UnregisterSymbolVersionChanged(OnSymbolVersionChanged);
            }
            catch (AdsException)
            {
                // Gone with the lost connection, like the notification handles above.
            }
        }
        try
        {
            _client.Disconnect();
        }
        catch (AdsException)
        {
            // Already disconnected (router or PLC gone); Dispose below releases the client.
        }
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Creates <see cref="BeckhoffAdsConnection"/>s.</summary>
public sealed class BeckhoffAdsConnectionFactory : IAdsConnectionFactory
{
    private readonly AdsRouterService _router;

    public BeckhoffAdsConnectionFactory(AdsRouterService router) => _router = router;

    public IAdsConnection Create(PlcDriverConfig config) => new BeckhoffAdsConnection(config, _router);
}
