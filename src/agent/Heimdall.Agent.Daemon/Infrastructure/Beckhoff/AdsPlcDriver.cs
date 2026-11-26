namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging;

/// <summary>
/// Beckhoff TwinCAT ADS driver. Per connection it connects to <c>AmsNetId:port</c> through the host's
/// AMS router or the embedded router (<see cref="AdsRouterService"/>), reads every configured symbol
/// by name once, then either registers an on-change device notification per symbol
/// (<c>ReadMode = Notification</c>) or reads all symbols every publish interval (<c>Poll</c>). The ADS
/// state is read every few seconds as a keep-alive; when it fails the connection ends and
/// <see cref="PlcDriverBase"/> reconnects with back-off. Unknown symbols are reported and skipped. A
/// structured symbol (STRUCT, function block, an array of them) has no value: the point is bad, the error
/// says "structure not supported", and no notification is registered for it.
/// Values are good only while the runtime is in <c>Run</c> (in any other state the program does not
/// run and its variables are not live). When the runtime returns to <c>Run</c>, or the target
/// invalidates the notifications (program download), the session ends, so the next one reloads the
/// symbols and registers the notifications again instead of keeping handles that no longer fire.
/// <para>
/// Writes (<see cref="IPlcWriter"/>) go only into the command inbox of the Heimdall bridge block named by
/// <see cref="AdsDriverOptions.BridgeInstance"/> (<c>FB_HeimdallTelemetryBridge</c>, docs/plc): see
/// <see cref="WriteCommandMemberAsync"/>. Without that setting every write is refused.
/// </para>
/// </summary>
public sealed partial class AdsPlcDriver : PlcDriverBase, IPlcWriter
{
    /// <summary>The type of the block writes may go into, and of its command inbox (docs/plc/FB_HeimdallTelemetryBridge.TcPOU).</summary>
    public const string BridgeTypeName = "FB_HeimdallTelemetryBridge";
    public const string CommandTypeName = "ST_HeimdallBridgeCommand";
    /// <summary>The inbox member of the block, its members and the block's acknowledgement output.</summary>
    public const string CommandMember = "stCommand";
    public const string RequestIdMember = "nRequestId";
    public const string CommandCodeMember = "nCommand";
    public const string ParameterMember = "fParam";
    public const string AckRequestIdMember = "nAckRequestId";
    /// <summary>Parameters of one command (<c>fParam[0..3]</c>).</summary>
    public const int CommandParameterCount = 4;

    /// <summary>
    /// A member path inside <c>stCommand</c>: identifiers joined by '.', each optionally with one non-negative decimal
    /// index; no '^', no empty part, no whitespace, at most 8 parts.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}(\[[0-9]{1,5}\])?(\.[A-Za-z_][A-Za-z0-9_]{0,63}(\[[0-9]{1,5}\])?){0,7}$")]
    private static partial Regex MemberPathPattern();

    /// <summary>Whether <paramref name="memberPath"/> is a well-formed path inside <c>stCommand</c> (<c>fParam[0]</c>).</summary>
    public static bool IsMemberPath(string? memberPath) => memberPath != null && MemberPathPattern().IsMatch(memberPath);

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    /// <summary>How often the ADS state is read to detect a lost target.</summary>
    public static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(5);

    /// <summary>The ADS state of a running PLC program.</summary>
    public const string RunState = "Run";

    private readonly IAdsConnectionFactory _factory;
    private readonly TimeSpan _keepAliveInterval;
    private IAdsConnection? _connection;
    private volatile bool _running;

    public AdsPlcDriver(PlcDriverConfig config, IAdsConnectionFactory factory, ILogger logger, TimeProvider? timeProvider = null,
        Func<int, TimeSpan>? backoff = null, TimeSpan? keepAliveInterval = null)
        : base(config, logger, timeProvider, backoff)
    {
        _factory = factory;
        _keepAliveInterval = keepAliveInterval ?? DefaultKeepAliveInterval;
    }

    private AdsDriverOptions Options => Config.Ads ?? new AdsDriverOptions();

    /// <summary>The ADS state read last (<c>Run</c>, <c>Stop</c>, ...), or null before the first read.</summary>
    public string? RuntimeState { get; private set; }

    private static bool IsRun(string? state) => string.Equals(state, RunState, StringComparison.OrdinalIgnoreCase);

    protected override async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        var connection = _factory.Create(Config);
        _connection = connection;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? invalidation = null;
        void OnInvalidated(object? sender, string reason)
        {
            if (Interlocked.CompareExchange(ref invalidation, reason, null) != null) return;
            try
            {
                session.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The session already ended.
            }
        }

        connection.Invalidated += OnInvalidated;
        try
        {
            await RunConnectedAsync(connection, session.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref invalidation) != null)
        {
            Logger.LogInformation("ADS driver {Driver}: {Reason}; reconnecting", Config.Name, invalidation);
            throw new AdsSessionInvalidatedException($"{invalidation}: reconnecting to reload the symbols and notifications");
        }
        finally
        {
            connection.Invalidated -= OnInvalidated;
        }
    }

    private async Task RunConnectedAsync(IAdsConnection connection, CancellationToken cancellationToken)
    {
        await connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        RuntimeState = await connection.ReadStateAsync(cancellationToken).ConfigureAwait(false);
        _running = IsRun(RuntimeState);
        SetDetail($"ADS state {RuntimeState}");
        MarkConnected();
        if (!_running) RecordError($"ADS state {RuntimeState}: the PLC program does not run, its values are not live");

        bool notify = !string.Equals(Options.ReadMode, "Poll", StringComparison.OrdinalIgnoreCase);
        foreach (var point in Config.Points)
        {
            bool plain = await ReadPointAsync(connection, point, cancellationToken).ConfigureAwait(false);
            if (!notify || !plain) continue;
            var captured = point;
            try
            {
                await connection.SubscribeAsync(point.Address, point.SamplingIntervalMs ?? Config.PublishIntervalMs,
                    value => StoreRead(captured, value), cancellationToken).ConfigureAwait(false);
            }
            catch (AdsSymbolException ex)
            {
                // Readable but not monitorable: no notification will replace the value read above.
                StoreValue(point, null, false);
                RecordError(ex.Message);
            }
        }

        var pollInterval = TimeSpan.FromMilliseconds(Math.Max(50, Config.PublishIntervalMs));
        long lastKeepAlive = Time.GetTimestamp(); // monotonic: a wall-clock step does not delay it
        while (!cancellationToken.IsCancellationRequested)
        {
            var wait = notify ? _keepAliveInterval : (pollInterval < _keepAliveInterval ? pollInterval : _keepAliveInterval);
            await Task.Delay(wait, Time, cancellationToken).ConfigureAwait(false);

            if (!notify)
            {
                foreach (var point in Config.Points) await ReadPointAsync(connection, point, cancellationToken).ConfigureAwait(false);
            }

            if (Time.GetElapsedTime(lastKeepAlive) >= _keepAliveInterval)
            {
                // Throws when the target or the route is gone: the session ends and reconnects.
                var state = await connection.ReadStateAsync(cancellationToken).ConfigureAwait(false);
                if (state != RuntimeState) OnRuntimeStateChanged(state);
                lastKeepAlive = Time.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// Leaving <c>Run</c> marks the values bad (the program no longer updates them); returning to
    /// <c>Run</c> ends the session: a restarted runtime or a downloaded program may have dropped or
    /// moved the notification handles, so they are registered again on a fresh connection.
    /// </summary>
    private void OnRuntimeStateChanged(string state)
    {
        string? old = RuntimeState;
        Logger.LogInformation("ADS driver {Driver}: runtime state {Old} -> {New}", Config.Name, old, state);
        bool wasRunning = _running;
        RuntimeState = state;
        _running = IsRun(state);
        SetDetail($"ADS state {state}");
        if (wasRunning && !_running)
        {
            MarkAllBad();
            RecordError($"ADS state {old} -> {state}: the PLC program stopped, its values are not live");
        }
        else if (!wasRunning && _running)
        {
            throw new AdsSessionInvalidatedException($"ADS state {old} -> {state}: the PLC program started again; reconnecting to reload the symbols and notifications");
        }
    }

    /// <summary>Reads a point; false when its value has no plain form (a structure), so there is nothing to subscribe to.</summary>
    private async Task<bool> ReadPointAsync(IAdsConnection connection, PlcPointConfig point, CancellationToken cancellationToken)
    {
        try
        {
            return StoreRead(point, await connection.ReadAsync(point.Address, cancellationToken).ConfigureAwait(false));
        }
        catch (AdsSymbolException ex)
        {
            StoreValue(point, null, false);
            RecordError(ex.Message);
            return true;
        }
    }

    /// <summary>
    /// Stores a value read or notified. A structure (or another value without a plain form) is no value and bad,
    /// never its raw memory or type name as a good value. Returns false in that case.
    /// </summary>
    private bool StoreRead(PlcPointConfig point, object? value)
    {
        if (AdsValueConverter.TryToPlain(value, out var plain))
        {
            StoreValue(point, plain, _running);
            return true;
        }
        StoreValue(point, null, false);
        string type = value is AdsStructureValue structure ? $" {structure.TypeName}" : string.Empty;
        RecordError($"symbol {point.Address} ({point.Field}): structure{type} not supported; configure its members as points");
        return false;
    }

    /// <summary>
    /// Writes one scalar member of the bridge's command inbox. Refused (nothing written) unless: the bridge instance is
    /// configured; the driver is connected and the runtime is in <c>Run</c>; the instance exists on the PLC with type
    /// <see cref="BridgeTypeName"/> and its <c>stCommand</c> with type <see cref="CommandTypeName"/>; the member path is
    /// well formed (<see cref="IsMemberPath"/>); the symbol table resolves the target to exactly that instance path, inside
    /// <c>&lt;instance&gt;.stCommand</c>, as a writable primitive (no pointer, reference, property, array or structure);
    /// the value converts to the member's type without loss (<see cref="AdsWriteValueConverter"/>); the member is not one
    /// of the command hand-over (<see cref="IsCommandProtocolMember"/>: <c>nRequestId</c>, <c>nCommand</c>, <c>fParam</c>
    /// are written by <see cref="SendCommandAsync"/> only); and the block has taken the last command (<c>nAckRequestId</c> =
    /// <c>stCommand.nRequestId</c>, so nothing pending is changed under its request id). Writes of this driver are serialised.
    /// </summary>
    public async Task<PlcWriteResult> WriteCommandMemberAsync(string memberPath, object? value, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (OpenBridge(out var bridge) is { } refused) return refused;
            var (connection, inbox) = (bridge!.Connection, bridge.Inbox);
            if (!IsMemberPath(memberPath))
                return PlcWriteResult.Refused($"'{Printable(memberPath)}' is not a member path inside {CommandMember} (e.g. {CommandCodeMember}, {ParameterMember}[0])");
            if (ParameterIndex(memberPath) is >= CommandParameterCount)
                return PlcWriteResult.Refused($"{ParameterMember} has {CommandParameterCount} elements ({ParameterMember}[0] to [{CommandParameterCount - 1}])");
            string target = inbox + "." + memberPath;
            if (CheckTarget(connection, inbox, target, value, out var converted) is { } invalid) return invalid;
            if (IsCommandProtocolMember(memberPath))
                return PlcWriteResult.Refused(
                    $"{CommandMember}.{Printable(memberPath)} is written only by plc.command, which hands a whole command over at once ({ParameterMember}[0..3], {CommandCodeMember}, {RequestIdMember}); plc.write writes the other members of {CommandMember}",
                    target);

            // Never into a command the block has not taken yet (it would change it under its request id).
            var (ids, idProblem) = await ReadRequestIdsAsync(connection, inbox, cancellationToken).ConfigureAwait(false);
            if (idProblem != null) return idProblem with { Target = target };
            if (ids.Acknowledged != ids.Current) return Pending(ids, target);
            return await WriteAsync(connection, target, converted!, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Sends one command through the inbox (<see cref="IPlcWriter.SendCommandAsync"/>): every target is checked like
    /// <see cref="WriteCommandMemberAsync"/> before the first write; refused while <c>nAckRequestId</c> of the block has not
    /// caught up with <c>stCommand.nRequestId</c> (the block has not taken the previous command, so new parameters could
    /// reach it under the old request id). Then <c>fParam[0..3]</c>, <c>nCommand</c> and <c>nRequestId</c> are written in
    /// that order as separate ADS writes; the block hands a command over only when <c>nRequestId</c> changes, so a write
    /// that fails before the last one leaves the previous command in force and nothing new handed over.
    /// </summary>
    public async Task<PlcWriteResult> SendCommandAsync(double command, IReadOnlyList<double> parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (OpenBridge(out var bridge) is { } refused) return refused;
            var (connection, inbox) = (bridge!.Connection, bridge.Inbox);
            if (parameters.Count > CommandParameterCount)
                return PlcWriteResult.Refused($"a command takes at most {CommandParameterCount} parameters, got {parameters.Count}", inbox);

            var writes = new List<(string Target, object Value)>();
            for (int i = 0; i < CommandParameterCount; i++)
            {
                string target = string.Create(CultureInfo.InvariantCulture, $"{inbox}.{ParameterMember}[{i}]");
                if (CheckTarget(connection, inbox, target, i < parameters.Count ? parameters[i] : 0.0, out var value) is { } invalid) return invalid;
                writes.Add((target, value!));
            }
            string commandTarget = inbox + "." + CommandCodeMember;
            if (CheckTarget(connection, inbox, commandTarget, command, out var commandValue) is { } badCommand) return badCommand;
            writes.Add((commandTarget, commandValue!));

            string requestTarget = inbox + "." + RequestIdMember;
            var (ids, idProblem) = await ReadRequestIdsAsync(connection, inbox, cancellationToken).ConfigureAwait(false);
            if (idProblem != null) return idProblem;
            if (ids.Acknowledged != ids.Current) return Pending(ids, inbox);
            uint current = ids.Current;
            uint next = NextRequestId(current);
            if (CheckTarget(connection, inbox, requestTarget, (double)next, out var requestValue) is { } badRequest) return badRequest;
            writes.Add((requestTarget, requestValue!));

            for (int i = 0; i < writes.Count; i++)
            {
                var result = await WriteAsync(connection, writes[i].Target, writes[i].Value, cancellationToken).ConfigureAwait(false);
                if (result.Accepted) continue;
                string effect = i < writes.Count - 1
                    ? $"{RequestIdMember} was not written, so the block hands nothing new over"
                    : $"{RequestIdMember} may or may not have reached the PLC; read {AckRequestIdMember}";
                // The request id is named only when its write was attempted.
                return new PlcWriteResult(false, true, $"{result.Reason}; {effect}", inbox, i == writes.Count - 1 ? next : null);
            }
            return new PlcWriteResult(true, true, null, inbox, next);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private readonly record struct RequestIds(uint Current, uint Acknowledged);

    /// <summary>Reads <c>stCommand.nRequestId</c> and the block's <c>nAckRequestId</c>; the refusal when they cannot be read.</summary>
    private async Task<(RequestIds Ids, PlcWriteResult? Problem)> ReadRequestIdsAsync(IAdsConnection connection, string inbox, CancellationToken cancellationToken)
    {
        string requestSource = inbox + "." + RequestIdMember;
        string ackSource = BridgeInstance! + "." + AckRequestIdMember;
        try
        {
            if (!TryReadId(await connection.ReadAsync(requestSource, cancellationToken).ConfigureAwait(false), out var current))
                return (default, PlcWriteResult.Refused($"{requestSource} is not a UDINT; is the block the Heimdall bridge block?", inbox));
            if (!TryReadId(await connection.ReadAsync(ackSource, cancellationToken).ConfigureAwait(false), out var acknowledged))
                return (default, PlcWriteResult.Refused($"{ackSource} is not a UDINT; is the block the Heimdall bridge block?", inbox));
            return (new RequestIds(current, acknowledged), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (default, PlcWriteResult.Refused($"reading the request ids of {BridgeInstance} failed: {ex.Message}", inbox));
        }
    }

    private PlcWriteResult Pending(RequestIds ids, string target) => PlcWriteResult.Refused(string.Create(CultureInfo.InvariantCulture,
        $"the bridge has not taken request {ids.Current} yet ({AckRequestIdMember} is {ids.Acknowledged}); is {BridgeInstance} called every cycle with bEnable TRUE?"), target);

    /// <summary>The request id after <paramref name="current"/>: +1, and after UDINT's maximum 1 (0 means "no command").</summary>
    public static uint NextRequestId(uint current) => current == uint.MaxValue ? 1u : current + 1u;

    /// <summary>The index of <c>fParam[i]</c> (case-insensitive), or null for any other member.</summary>
    /// <summary>
    /// Whether <paramref name="memberPath"/> is one of the members the command hand-over consists of (<c>nRequestId</c>,
    /// <c>nCommand</c>, <c>fParam</c> and its elements; PLC names are case-insensitive). Written piecewise by
    /// <c>plc.write</c>, one writer could hand over a command with another writer's parameters, or replay the last command
    /// by moving the request id on (security review r8 F4), so only <see cref="SendCommandAsync"/> writes them.
    /// </summary>
    public static bool IsCommandProtocolMember(string memberPath)
    {
        ArgumentNullException.ThrowIfNull(memberPath);
        int end = memberPath.IndexOfAny(new[] { '.', '[' });
        string first = end < 0 ? memberPath : memberPath[..end];
        return first.Equals(RequestIdMember, StringComparison.OrdinalIgnoreCase)
            || first.Equals(CommandCodeMember, StringComparison.OrdinalIgnoreCase)
            || first.Equals(ParameterMember, StringComparison.OrdinalIgnoreCase);
    }

    private static int? ParameterIndex(string memberPath)
    {
        string prefix = ParameterMember + "[";
        if (!memberPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !memberPath.EndsWith(']')) return null;
        return int.TryParse(memberPath.AsSpan(prefix.Length, memberPath.Length - prefix.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            ? index : int.MaxValue;
    }

    private string? BridgeInstance => string.IsNullOrWhiteSpace(Options.BridgeInstance) ? null : Options.BridgeInstance.Trim();

    /// <summary>
    /// The connection and the inbox path (<c>&lt;instance&gt;.stCommand</c>) when a write may go ahead, otherwise the
    /// refusal: no bridge configured, not connected, runtime not in Run, block or inbox missing or of another type.
    /// </summary>
    private PlcWriteResult? OpenBridge(out OpenedBridge? opened)
    {
        opened = null;
        string? bridge = BridgeInstance;
        if (bridge == null)
            return PlcWriteResult.Refused($"driver '{Config.Name}' has no bridge block configured (Ads.BridgeInstance): writes are refused");
        if (!PlcDriverConfigValidator.IsAdsInstancePath(bridge))
            return PlcWriteResult.Refused($"Ads.BridgeInstance '{Printable(bridge)}' is not a plain instance path");
        var current = Volatile.Read(ref _connection);
        if (current == null || State != PlcConnectionState.Connected)
            return PlcWriteResult.Refused($"driver '{Config.Name}' is not connected");
        if (!_running)
            return PlcWriteResult.Refused($"the PLC runtime is not in Run (ADS state {RuntimeState ?? "unknown"}): the bridge block does not run");

        try
        {
            var block = current.Describe(bridge);
            if (!SamePath(block.InstancePath, bridge))
                return PlcWriteResult.Refused($"the PLC resolves {bridge} to {block.InstancePath}, not to the configured instance");
            if (block.Kind != AdsSymbolKind.Structured || !IsType(block, BridgeTypeName))
                return PlcWriteResult.Refused($"{bridge} is of type {block.TypeName}, not {BridgeTypeName}: writes go only into the Heimdall bridge block");
            string inboxPath = bridge + "." + CommandMember;
            var command = current.Describe(inboxPath);
            if (!SamePath(command.InstancePath, inboxPath) || command.Kind != AdsSymbolKind.Structured || !IsType(command, CommandTypeName))
                return PlcWriteResult.Refused($"{inboxPath} is of type {command.TypeName}, not {CommandTypeName}: update the bridge block on the PLC (docs/plc)");
            opened = new OpenedBridge(current, inboxPath);
            return null;
        }
        catch (Exception ex) when (ex is AdsSymbolException or InvalidOperationException)
        {
            return PlcWriteResult.Refused($"the bridge block cannot be checked on the PLC: {ex.Message}");
        }
    }

    /// <summary>
    /// Checks one write target against the PLC's symbol table (resolved instance path inside the inbox, writable
    /// primitive) and converts the value; the refusal, or null with <paramref name="converted"/> set.
    /// </summary>
    private static PlcWriteResult? CheckTarget(IAdsConnection connection, string inbox, string target, object? value, out object? converted)
    {
        converted = null;
        AdsSymbolInfo symbol;
        try
        {
            symbol = connection.Describe(target);
        }
        catch (Exception ex) when (ex is AdsSymbolException or InvalidOperationException)
        {
            return PlcWriteResult.Refused($"{target} does not exist on the PLC ({ex.Message})", target);
        }
        // The symbol table's own path decides, not the requested text: it must be the requested member and lie below the inbox.
        if (!SamePath(symbol.InstancePath, target) || !symbol.InstancePath.StartsWith(inbox + ".", StringComparison.OrdinalIgnoreCase))
            return PlcWriteResult.Refused($"the PLC resolves {target} to {symbol.InstancePath}, outside {inbox}", target);
        if (symbol.Kind != AdsSymbolKind.Primitive)
            return PlcWriteResult.Refused($"{target} is not a scalar ({symbol.TypeName}); write its scalar members", target);
        if (symbol.IsReadOnly)
            return PlcWriteResult.Refused($"{target} is read-only on the PLC", target);
        if (!AdsWriteValueConverter.TryConvert(symbol.BaseTypeName ?? symbol.TypeName, value, out converted, out var reason))
            return PlcWriteResult.Refused($"{target}: {reason}", target);
        return null;
    }

    private async Task<PlcWriteResult> WriteAsync(IAdsConnection connection, string target, object value, CancellationToken cancellationToken)
    {
        try
        {
            await connection.WriteAsync(target, value, cancellationToken).ConfigureAwait(false);
            return new PlcWriteResult(true, true, null, target);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PlcWriteResult(false, true, $"writing {target} was cancelled (time budget); it may still have reached the PLC", target);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("ADS driver {Driver}: writing {Target} failed: {Error}", Config.Name, target, ex.Message);
            return new PlcWriteResult(false, true, $"writing {target} failed: {ex.Message}", target);
        }
    }

    /// <summary>The session's connection (owned by the session, not by this record) and the inbox path.</summary>
    private sealed record OpenedBridge(IAdsConnection Connection, string Inbox);

    private static bool TryReadId(object? value, out uint id)
    {
        id = 0;
        if (value is uint u)
        {
            id = u;
            return true;
        }
        return false;
    }

    private static bool SamePath(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The declared or resolved type is <paramref name="name"/>, possibly qualified by a library namespace.</summary>
    private static bool IsType(AdsSymbolInfo symbol, string name) =>
        Matches(symbol.TypeName, name) || Matches(symbol.BaseTypeName, name);

    private static bool Matches(string? typeName, string name) =>
        typeName != null && (string.Equals(typeName, name, StringComparison.OrdinalIgnoreCase)
                             || typeName.EndsWith("." + name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A plugin's text for a refusal: control characters replaced, at most 120 characters.</summary>
    private static string Printable(string? text) => PlcWriteAuditReport.Clean(text, 120);

    protected override async Task CloseSessionAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection == null) return;
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Closing the ADS connection of {Driver} failed", Config.Name);
        }
    }
}
