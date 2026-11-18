namespace App.Agent.Daemon.Infrastructure.Beckhoff;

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
    /// Raised, with the reason, when the target invalidated this connection's notifications or symbol
    /// handles (a new PLC program was downloaded: the symbol version changed; or the target sent the 0-size
    /// notifications that announce invalid handles). The driver then ends the session, so the next one
    /// reloads the symbols and registers its notifications again.
    /// </summary>
    event EventHandler<string>? Invalidated;
}

/// <summary>Creates connections for a driver configuration.</summary>
public interface IAdsConnectionFactory
{
    IAdsConnection Create(App.Agent.Daemon.Configuration.PlcDriverConfig config);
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
