namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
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
/// The embedded broker's plain TCP endpoint (replaces MQTTnet's default adapter): each connection's read
/// side goes through <see cref="MqttPacketSizeLimitingStream"/>, so an over-long packet closes the
/// connection instead of being buffered. Listens on the default endpoint's port, dual-stack when IPv6 is
/// available.
/// </summary>
public sealed class PacketSizeLimitedTcpServerAdapter : IMqttServerAdapter
{
    private readonly int _maxPacketSize;
    private readonly ILogger _logger;
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private long _oversized;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IMqttChannelAdapter, MqttPacketSizeLimitingStream> _streams = new();

    public PacketSizeLimitedTcpServerAdapter(int maxPacketSize, ILogger logger)
    {
        _maxPacketSize = maxPacketSize;
        _logger = logger;
    }

    public Func<IMqttChannelAdapter, Task>? ClientHandler { get; set; }

    /// <summary>Connections closed because of an over-long packet.</summary>
    public long OversizedPackets => Interlocked.Read(ref _oversized);

    public Task StartAsync(MqttServerOptions options, IMqttNetLogger logger)
    {
        var endpoint = options.DefaultEndpointOptions;
        if (!endpoint.IsEnabled) return Task.CompletedTask;

        _cts = new CancellationTokenSource();
        var bound = endpoint.BoundInterNetworkAddress;
        if (bound != null && !bound.Equals(IPAddress.Any))
        {
            _listener = new TcpListener(bound, endpoint.Port);
        }
        else if (Socket.OSSupportsIPv6)
        {
            _listener = new TcpListener(IPAddress.IPv6Any, endpoint.Port);
            _listener.Server.DualMode = true;
        }
        else
        {
            _listener = new TcpListener(IPAddress.Any, endpoint.Port);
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
            var stream = new MqttPacketSizeLimitingStream(new NetworkStream(socket, ownsSocket: true), _maxPacketSize, tooLarge =>
            {
                Interlocked.Increment(ref _oversized);
                _logger.LogWarning("Closing MQTT connection from {Remote}: {Reason}", remote, tooLarge.Message);
            });
            using var channel = new MqttTcpChannel(stream, socket.LocalEndPoint, socket.RemoteEndPoint, null);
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
