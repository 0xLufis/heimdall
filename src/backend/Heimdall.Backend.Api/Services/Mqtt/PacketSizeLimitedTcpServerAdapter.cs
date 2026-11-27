namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MQTTnet.Adapter;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Formatter;
using MQTTnet.Implementations;
using MQTTnet.Server;

/// <summary>A client announced an MQTT packet larger than the broker accepts.</summary>
public sealed class MqttPacketTooLargeException(long packetSize, int maxPacketSize)
    : IOException($"MQTT packet of {packetSize} bytes exceeds the maximum of {maxPacketSize} bytes")
{
    public long PacketSize { get; } = packetSize;
}

/// <summary>
/// Read side of a broker connection that follows the MQTT framing (fixed header byte, variable-length
/// "remaining length", body) and fails the connection as soon as a packet announces more than
/// <c>maxPacketSize</c> bytes, before the broker allocates a buffer for it. MQTTnet 5.2's server has no
/// maximum packet size of its own: it buffers whatever length a client announces (up to 256 MiB).
/// </summary>
public sealed class MqttPacketSizeLimitingStream : Stream
{
    private enum State { Header, Length, Body }

    private readonly Stream _inner;
    private volatile int _maxPacketSize;
    private readonly Action<MqttPacketTooLargeException>? _onTooLarge;
    private State _state = State.Header;
    private long _lengthValue;
    private long _lengthMultiplier;
    private int _lengthBytes;
    private long _bodyRemaining;

    /// <param name="onTooLarge">Called before the exception is thrown (the broker swallows connection errors).</param>
    public MqttPacketSizeLimitingStream(Stream inner, int maxPacketSize, Action<MqttPacketTooLargeException>? onTooLarge = null)
    {
        _inner = inner;
        _maxPacketSize = maxPacketSize;
        _onTooLarge = onTooLarge;
    }

    /// <summary>Largest packet accepted from now on (raised for the backend's own client once it authenticated).</summary>
    public int MaxPacketSize
    {
        get => _maxPacketSize;
        set => _maxPacketSize = value;
    }

    /// <summary>Follows the framing of <paramref name="data"/>; throws on an over-long or malformed length.</summary>
    public void Inspect(ReadOnlySpan<byte> data)
    {
        var i = 0;
        while (i < data.Length)
        {
            switch (_state)
            {
                case State.Header:
                    i++;
                    _state = State.Length;
                    _lengthValue = 0;
                    _lengthMultiplier = 1;
                    _lengthBytes = 0;
                    break;
                case State.Length:
                    {
                        var b = data[i++];
                        _lengthBytes++;
                        _lengthValue += (b & 0x7F) * _lengthMultiplier;
                        _lengthMultiplier *= 128;
                        if ((b & 0x80) != 0)
                        {
                            if (_lengthBytes >= 4) throw new IOException("Malformed MQTT remaining length");
                            break;
                        }
                        var packetSize = 1 + _lengthBytes + _lengthValue;
                        if (packetSize > _maxPacketSize)
                        {
                            var tooLarge = new MqttPacketTooLargeException(packetSize, _maxPacketSize);
                            _onTooLarge?.Invoke(tooLarge);
                            throw tooLarge;
                        }
                        if (_lengthValue == 0)
                        {
                            _state = State.Header;
                        }
                        else
                        {
                            _bodyRemaining = _lengthValue;
                            _state = State.Body;
                        }
                        break;
                    }
                default:
                    {
                        var take = (int)Math.Min(_bodyRemaining, data.Length - i);
                        i += take;
                        _bodyRemaining -= take;
                        if (_bodyRemaining == 0) _state = State.Header;
                        break;
                    }
            }
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Inspect(buffer.Span[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Inspect(buffer.AsSpan(offset, read));
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.WriteAsync(buffer, offset, count, cancellationToken);
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// TLS for a <see cref="PacketSizeLimitedTcpServerAdapter"/>: a listener on its own port that requires a client
/// certificate (security review r10 C-1, device certificates).
/// </summary>
/// <param name="Port">Port of the TLS listener.</param>
/// <param name="ServerCertificate">The server certificate with its key, fetched per handshake (the source caches and renews it).</param>
/// <param name="BeforeHandshake">Runs before each handshake (refreshes the trusted CAs the validation uses).</param>
/// <param name="ValidateClientCertificate">The handshake's verdict on the client certificate and the intermediates it sent; false ends the connection.</param>
/// <param name="HandshakeTimeout">A client that does not finish the handshake in time is disconnected.</param>
public sealed record MqttTlsListenerOptions(
    int Port,
    Func<CancellationToken, Task<X509Certificate2>> ServerCertificate,
    Func<CancellationToken, Task> BeforeHandshake,
    Func<X509Certificate2, IReadOnlyList<X509Certificate2>, bool> ValidateClientCertificate,
    TimeSpan HandshakeTimeout);

/// <summary>
/// An embedded broker endpoint (replaces MQTTnet's default adapter): each connection's read side goes through
/// <see cref="MqttPacketSizeLimitingStream"/>, so an over-long packet closes the connection instead of being buffered.
/// Plain TCP on the default endpoint's port, or with <see cref="MqttTlsListenerOptions"/> TLS with a required client
/// certificate on its own port; dual-stack when IPv6 is available.
/// </summary>
public sealed class PacketSizeLimitedTcpServerAdapter : IMqttServerAdapter
{
    private readonly int _maxPacketSize;
    private readonly ILogger _logger;
    private readonly MqttTlsListenerOptions? _tls;
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private long _oversized;
    private long _failedHandshakes;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IMqttChannelAdapter, MqttPacketSizeLimitingStream> _streams = new();

    /// <param name="maxPacketSize">Largest packet a client may send.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="tls">TLS with a required client certificate on its own port; null: plain TCP on the default endpoint's port.</param>
    /// <param name="bindAddress">
    /// The one address to listen on (the plain listener binds loopback in <c>CertificateOnly</c>); null: the default
    /// endpoint's address, or every interface.
    /// </param>
    public PacketSizeLimitedTcpServerAdapter(int maxPacketSize, ILogger logger, MqttTlsListenerOptions? tls = null, IPAddress? bindAddress = null)
    {
        _maxPacketSize = maxPacketSize;
        _logger = logger;
        _tls = tls;
        _bindAddress = bindAddress;
    }

    private readonly IPAddress? _bindAddress;

    /// <summary>The address the listener is bound to (after start), e.g. loopback or the IPv6 any address.</summary>
    public IPAddress? BoundAddress => (_listener?.LocalEndpoint as IPEndPoint)?.Address;

    /// <summary>True for the TLS listener.</summary>
    public bool IsTls => _tls != null;

    /// <summary>The port this adapter listens on (after start; the configured one before).</summary>
    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? _tls?.Port ?? 0;

    /// <summary>TLS handshakes that failed or were refused (no or an untrusted client certificate, timeout).</summary>
    public long FailedHandshakes => Interlocked.Read(ref _failedHandshakes);

    /// <summary>Whether <paramref name="connection"/> arrived on this adapter.</summary>
    public bool Owns(IMqttChannelAdapter? connection) => connection != null && _streams.TryGetValue(connection, out _);

    public Func<IMqttChannelAdapter, Task>? ClientHandler { get; set; }

    /// <summary>Connections closed because of an over-long packet.</summary>
    public long OversizedPackets => Interlocked.Read(ref _oversized);

    public Task StartAsync(MqttServerOptions options, IMqttNetLogger logger)
    {
        var endpoint = options.DefaultEndpointOptions;
        if (!endpoint.IsEnabled) return Task.CompletedTask;

        _cts = new CancellationTokenSource();
        var port = _tls?.Port ?? endpoint.Port;
        var bound = _bindAddress ?? endpoint.BoundInterNetworkAddress;
        if (bound != null && !bound.Equals(IPAddress.Any))
        {
            _listener = new TcpListener(bound, port);
        }
        else if (Socket.OSSupportsIPv6)
        {
            _listener = new TcpListener(IPAddress.IPv6Any, port);
            _listener.Server.DualMode = true;
        }
        else
        {
            _listener = new TcpListener(IPAddress.Any, port);
        }
        if (endpoint.ReuseAddress) _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(endpoint.ConnectionBacklog);

        var listener = _listener;
        var token = _cts.Token;
        _ = Task.Run(() => AcceptLoopAsync(listener, options, logger, token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, MqttServerOptions options, IMqttNetLogger logger, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested) return;
                _logger.LogWarning(ex, "Accepting an MQTT connection failed");
                continue;
            }
            _ = Task.Run(() => HandleConnectionAsync(socket, options, logger), CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(Socket socket, MqttServerOptions options, IMqttNetLogger logger)
    {
        var endpoint = options.DefaultEndpointOptions;
        try
        {
            socket.NoDelay = endpoint.NoDelay;
            if (endpoint.LingerState != null) socket.LingerState = endpoint.LingerState;
            var remote = socket.RemoteEndPoint;
            Stream transport = new NetworkStream(socket, ownsSocket: true);
            X509Certificate2? clientCertificate = null;
            if (_tls != null)
            {
                (transport, clientCertificate) = await AuthenticateAsync(transport, remote).ConfigureAwait(false);
                if (clientCertificate == null) return;
            }
            var stream = new MqttPacketSizeLimitingStream(transport, _maxPacketSize, tooLarge =>
            {
                Interlocked.Increment(ref _oversized);
                _logger.LogWarning("Closing MQTT connection from {Remote}: {Reason}", remote, tooLarge.Message);
            });
            using var certificateOwner = clientCertificate;
            using var channel = new MqttTcpChannel(stream, socket.LocalEndPoint, socket.RemoteEndPoint, clientCertificate);
            var formatter = new MqttPacketFormatterAdapter(new MqttBufferWriter(options.WriterBufferSize, options.WriterBufferSizeMax));
            using var adapter = new MqttChannelAdapter(channel, formatter, logger)
            {
                AllowPacketFragmentation = endpoint.AllowPacketFragmentation
            };
            _streams.AddOrUpdate(adapter, stream);
            var handler = ClientHandler;
            if (handler != null) await handler(adapter).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The broker's client handler reports protocol errors itself; a failure here only ends this connection.
            _logger.LogDebug(ex, "MQTT connection from {Remote} ended with an error", socket.RemoteEndPoint);
        }
        finally
        {
            socket.Dispose();
        }
    }

    /// <summary>
    /// The TLS handshake: the server certificate, a required client certificate checked by
    /// <see cref="MqttTlsListenerOptions.ValidateClientCertificate"/>, TLS 1.2 or 1.3, a time limit. Returns the TLS stream and
    /// the client certificate, or (the transport, null) after a failed handshake (logged, connection closed).
    /// </summary>
    private async Task<(Stream Stream, X509Certificate2? ClientCertificate)> AuthenticateAsync(Stream transport, EndPoint? remote)
    {
        var tls = _tls!;
        using var timeout = new CancellationTokenSource(tls.HandshakeTimeout);
        X509Certificate2? accepted = null;
        SslStream? ssl = new SslStream(transport, leaveInnerStreamOpen: false, (_, certificate, chain, _) =>
        {
            if (certificate == null) return false;
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            var intermediates = chain?.ChainElements.Select(e => e.Certificate)
                .Where(c => !string.Equals(c.Thumbprint, leaf.Thumbprint, StringComparison.OrdinalIgnoreCase)).ToList()
                ?? new List<X509Certificate2>();
            if (!tls.ValidateClientCertificate(leaf, intermediates)) return false;
            accepted = X509CertificateLoader.LoadCertificate(leaf.RawData);
            return true;
        });
        try
        {
            await tls.BeforeHandshake(timeout.Token).ConfigureAwait(false);
            var serverCertificate = await tls.ServerCertificate(timeout.Token).ConfigureAwait(false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = serverCertificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, timeout.Token).ConfigureAwait(false);
            if (accepted == null) throw new AuthenticationException("no client certificate");
            var authenticated = ssl;
            ssl = null; // the caller owns the stream now
            return (authenticated, accepted);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or InvalidOperationException
                                       or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            Interlocked.Increment(ref _failedHandshakes);
            _logger.LogWarning("MQTT TLS handshake with {Remote} failed: {Reason}", remote, ex is OperationCanceledException ? "timed out" : ex.Message);
            accepted?.Dispose();
            return (transport, null);
        }
        finally
        {
            if (ssl != null) await ssl.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Changes the packet limit of one connection (the broker raises it for its own authenticated backend
    /// client, which publishes large commands such as plugin packages). False for an unknown connection.
    /// </summary>
    public bool SetMaxPacketSize(IMqttChannelAdapter? connection, int maxPacketSize)
    {
        if (connection == null || !_streams.TryGetValue(connection, out var stream)) return false;
        stream.MaxPacketSize = maxPacketSize;
        return true;
    }

    public async Task StopAsync()
    {
        if (_cts != null) await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
    }

    public void Dispose()
    {
        _listener?.Stop();
        _listener?.Dispose();
        _cts?.Dispose();
    }
}
