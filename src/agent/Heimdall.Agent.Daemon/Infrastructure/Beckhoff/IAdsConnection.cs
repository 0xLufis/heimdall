namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// One ADS connection to a TwinCAT runtime, as <see cref="AdsPlcDriver"/> uses it. The real
/// implementation is <see cref="BeckhoffAdsConnection"/> (Beckhoff.TwinCAT.Ads); tests use fakes.
/// </summary>
public interface IAdsConnection : IAsyncDisposable
{
    /// <summary>Connects to the target and loads its symbol table.</summary>
    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>ADS state of the target (<c>Run</c>, <c>Stop</c>, <c>Config</c>, ...); throws when it does not answer.</summary>
    Task<string> ReadStateAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads a symbol by its instance path; throws <see cref="AdsSymbolException"/> for an unknown symbol. A symbol of a
    /// structured type answers <see cref="AdsStructureValue"/> instead of its raw memory.
    /// </summary>
    Task<object?> ReadAsync(string symbolPath, CancellationToken cancellationToken);

    /// <summary>
    /// Registers an ADS device notification (on change, checked every <paramref name="cycleMs"/>) for a
    /// symbol; throws <see cref="AdsSymbolException"/> for an unknown symbol. Notifications end with the connection.
    /// </summary>
    Task SubscribeAsync(string symbolPath, int cycleMs, Action<object?> onChange, CancellationToken cancellationToken);

    /// <summary>
    /// Describes a symbol by its instance path from the loaded symbol table, without reading its value: the instance
    /// path the target resolved it to, its type and whether it is writable. Throws <see cref="AdsSymbolException"/> for an
    /// unknown symbol. Used to check a write target before anything is written.
    /// </summary>
    AdsSymbolInfo Describe(string symbolPath);

    /// <summary>
    /// Writes a scalar symbol. <paramref name="value"/> is already of the symbol's managed type (<c>uint</c> for UDINT,
    /// <c>double</c> for LREAL, ...; see <see cref="AdsWriteValueConverter"/>). Throws <see cref="AdsSymbolException"/>
    /// for an unknown or not writable symbol and another exception when the target answers with an error.
    /// </summary>
    Task WriteAsync(string symbolPath, object value, CancellationToken cancellationToken);

    /// <summary>
    /// Raised, with the reason, when the target invalidated this connection's notifications or symbol
    /// handles (a new PLC program was downloaded: the symbol version changed; or the target sent the 0-size
    /// notifications that announce invalid handles). The driver then ends the session, so the next one
    /// reloads the symbols and registers its notifications again.
    /// </summary>
    event EventHandler<string>? Invalidated;
}

/// <summary>What a symbol is, as far as a write needs to know.</summary>
public enum AdsSymbolKind
{
    /// <summary>A primitive (BOOL, integers, REAL, LREAL, ...), possibly behind an alias.</summary>
    Primitive,
    /// <summary>STRUCT, UNION, function block, program or function.</summary>
    Structured,
    Array,
    /// <summary>POINTER TO / REFERENCE TO: a write would land somewhere else.</summary>
    Reference,
    /// <summary>Enumerations, strings, properties, sub-ranges, bit sets, interfaces and anything unknown.</summary>
    Other
}

/// <summary>A symbol of the target's symbol table (<see cref="IAdsConnection.Describe"/>).</summary>
/// <param name="InstancePath">The instance path the target's symbol table gives the symbol (not the requested text).</param>
/// <param name="TypeName">The declared type name (<c>FB_HeimdallTelemetryBridge</c>, <c>UDINT</c>, an alias name).</param>
/// <param name="BaseTypeName">The type name after resolving aliases (<c>UDINT</c>), or null when it cannot be resolved.</param>
/// <param name="Kind">What the symbol is after resolving aliases.</param>
/// <param name="IsReadOnly">The symbol table marks it read-only (constant, property without setter, ...).</param>
public sealed record AdsSymbolInfo(string InstancePath, string TypeName, string? BaseTypeName, AdsSymbolKind Kind, bool IsReadOnly);

/// <summary>Creates connections for a driver configuration.</summary>
public interface IAdsConnectionFactory
{
    IAdsConnection Create(Heimdall.Agent.Daemon.Configuration.PlcDriverConfig config);
}

/// <summary>A configured symbol does not exist on the target (or is not readable).</summary>
public sealed class AdsSymbolException : Exception
{
    public AdsSymbolException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// The session's symbols or notification handles may no longer be valid (the PLC program started again,
/// a new program was downloaded): the driver ends the session and reconnects.
/// </summary>
public sealed class AdsSessionInvalidatedException : Exception
{
    public AdsSessionInvalidatedException(string message) : base(message)
    {
    }
}
