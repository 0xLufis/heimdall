namespace Heimdall.Agent.Daemon.Infrastructure.Modbus;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using FluentModbus;
using Microsoft.Extensions.Logging;

/// <summary>
/// Modbus TCP client driver (FluentModbus for the framing). It polls the configured coils, discrete
/// inputs, holding and input registers every <c>PollIntervalMs</c>, merging neighbouring points of one
/// area into as few requests as possible (<see cref="ModbusReadPlan"/>). An exception response
/// (illegal address, device busy) marks only that request's points bad; a timeout or a socket error
/// ends the connection and <see cref="PlcDriverBase"/> reconnects with back-off.
/// </summary>
public sealed class ModbusTcpPlcDriver : PlcDriverBase
{
    public const int DefaultPort = 502;

    private readonly IReadOnlyList<ModbusRequest> _requests;
    private ModbusTcpClient? _client;

    public ModbusTcpPlcDriver(PlcDriverConfig config, ILogger logger, TimeProvider? timeProvider = null)
        : base(config, logger, timeProvider)
    {
        var options = Options;
        _requests = ModbusReadPlan.Build(config.Points, options.MaxRegistersPerRead, options.MaxGap);
    }

    private ModbusDriverOptions Options => Config.Modbus ?? new ModbusDriverOptions();

    /// <summary>The requests one poll sends.</summary>
    public IReadOnlyList<ModbusRequest> Requests => _requests;

    /// <summary>Parses <c>host[:port]</c> (IPv6 literals in brackets).</summary>
    public static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var text = (endpoint ?? string.Empty).Trim();
        if (text.StartsWith("modbus+tcp://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            text = text[(text.IndexOf("//", StringComparison.Ordinal) + 2)..].TrimEnd('/');
        }
        if (!Uri.TryCreate("tcp://" + text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || uri.AbsolutePath.Length > 1)
        {
            throw new ArgumentException($"'{endpoint}' is not host[:port]");
        }
        return (uri.Host.Trim('[', ']'), uri.IsDefaultPort || uri.Port <= 0 ? DefaultPort : uri.Port);
    }

    protected override async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        var options = Options;
        var (host, port) = ParseEndpoint(Config.Endpoint);
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ?? addresses.FirstOrDefault()
            ?? throw new InvalidOperationException($"'{host}' does not resolve");

        var client = new ModbusTcpClient
        {
            ConnectTimeout = options.TimeoutMs,
            ReadTimeout = options.TimeoutMs,
            WriteTimeout = options.TimeoutMs
        };
        _client = client;
        // FluentModbus connects synchronously (bounded by ConnectTimeout).
        await Task.Run(() => client.Connect(new IPEndPoint(address, port), ModbusEndianness.BigEndian), cancellationToken).ConfigureAwait(false);
        MarkConnected();

        var interval = TimeSpan.FromMilliseconds(Math.Max(50, options.PollIntervalMs ?? Config.PublishIntervalMs));
        byte unit = (byte)Math.Clamp(options.UnitId, 0, 255);
        while (!cancellationToken.IsCancellationRequested)
        {
            // Monotonic: a wall-clock step during a poll must not stretch the wait by the size of the step.
            long started = Time.GetTimestamp();
            foreach (var request in _requests)
            {
                await ReadAsync(client, unit, request, options.TimeoutMs, cancellationToken).ConfigureAwait(false);
            }
            var wait = interval - Time.GetElapsedTime(started);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, Time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReadAsync(ModbusTcpClient client, byte unit, ModbusRequest request, int timeoutMs, CancellationToken cancellationToken)
    {
        Memory<byte> response;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        try
        {
            response = request.Area switch
            {
                ModbusArea.Coil => await client.ReadCoilsAsync(unit, request.Start, request.Count, timeout.Token).ConfigureAwait(false),
                ModbusArea.DiscreteInput => await client.ReadDiscreteInputsAsync(unit, request.Start, request.Count, timeout.Token).ConfigureAwait(false),
                ModbusArea.InputRegister => await client.ReadInputRegistersAsync(unit, request.Start, request.Count, timeout.Token).ConfigureAwait(false),
                _ => await client.ReadHoldingRegistersAsync(unit, request.Start, request.Count, timeout.Token).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The stream is out of step after a timeout: reconnect.
            throw new TimeoutException($"no response to {request.Area} {request.Start}+{request.Count} within {timeoutMs} ms");
        }
        catch (ModbusException ex)
        {
            // An exception response: the device is reachable, this range is not readable.
            foreach (var point in request.Points) StoreValue(point.Config, null, false);
            RecordError($"{request.Area} {request.Start}+{request.Count}: {ex.ExceptionCode} ({ex.Message})");
            return;
        }

        foreach (var point in request.Points)
        {
            try
            {
                StoreValue(point.Config, ModbusReadPlan.Decode(request, point, response.Span), true);
            }
            catch (FormatException ex)
            {
                StoreValue(point.Config, null, false);
                RecordError($"{point.Config.Field}: {ex.Message}");
            }
        }
    }

    protected override Task CloseSessionAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client != null)
        {
            try { client.Disconnect(); } catch (Exception ex) { Logger.LogDebug(ex, "Modbus disconnect of {Driver} failed", Config.Name); }
            client.Dispose();
        }
        return Task.CompletedTask;
    }
}
