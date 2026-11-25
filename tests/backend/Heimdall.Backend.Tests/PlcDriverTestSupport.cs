using System.Collections.Concurrent;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Shared.Protos;
using Google.Protobuf;

namespace Heimdall.Backend.Tests;

/// <summary>
/// A test against a real OPC UA server, skipped unless HEIMDALL_TEST_OPCUA holds its endpoint URL. The
/// tests expect the OPC PLC simulation server (opc-plc) started with auto-accept and the unsecured
/// endpoint enabled, e.g.
/// <c>docker run -d --rm --name heimdall-test-opcplc -p 127.0.0.1:50000:50000 mcr.microsoft.com/iotedge/opc-plc:2.15.13 --pn=50000 --autoaccept --unsecuretransport --ph=localhost</c>
/// and <c>HEIMDALL_TEST_OPCUA=opc.tcp://localhost:50000</c>. With HEIMDALL_TEST_OPCUA_CONTAINER set to
/// the container name, the reconnect test restarts the container.
/// </summary>
internal sealed class OpcUaFactAttribute : Xunit.FactAttribute
{
    public const string EnvironmentVariable = "HEIMDALL_TEST_OPCUA";
    public const string ContainerVariable = "HEIMDALL_TEST_OPCUA_CONTAINER";

    public OpcUaFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable)))
        {
            Skip = $"Set {EnvironmentVariable} to an opc-plc endpoint to run against a real OPC UA server.";
        }
    }
}

/// <summary>Records what the PLC host publishes.</summary>
internal sealed class RecordingMqttClient : IMqttAgentClient
{
    public ConcurrentQueue<(string Topic, IMessage Message, int Qos)> Published { get; } = new();

    public bool IsConnected { get; set; } = true;
    public string BrokerHost => "test";
    public int BrokerPort => 1883;

    public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(IsConnected);

    public Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : IMessage
    {
        Published.Enqueue((topic, message, qos));
        return Task.FromResult(true);
    }

    public Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A driver whose sessions are scripted by the test.</summary>
internal sealed class ScriptedPlcDriver : PlcDriverBase
{
    private readonly Func<ScriptedPlcDriver, int, CancellationToken, Task> _session;
    private int _sessions;

    public ScriptedPlcDriver(PlcDriverConfig config, Func<ScriptedPlcDriver, int, CancellationToken, Task> session, TimeProvider? time = null, Func<int, TimeSpan>? backoff = null)
        : base(config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, time, backoff)
    {
        _session = session;
    }

    public int Sessions => _sessions;

    protected override Task RunSessionAsync(CancellationToken cancellationToken) =>
        _session(this, Interlocked.Increment(ref _sessions), cancellationToken);

    public void Connected() => MarkConnected();

    public void Store(string field, object? value, bool good = true)
    {
        var point = Config.Points.First(p => p.Field == field);
        StoreValue(point, value, good);
    }
}

/// <summary>
/// A <see cref="TimeProvider"/> on the real clocks (timers and delays run in real time) whose wall clock and
/// monotonic timestamp a test can move: <see cref="Advance"/> moves both (time passed), <see cref="StepWallClock"/>
/// only the wall clock (NTP or an operator setting the clock).
/// </summary>
internal sealed class PlcTestClock : TimeProvider
{
    private long _monotonicOffset; // TimestampFrequency ticks
    private long _wallOffset;      // TimeSpan ticks

    /// <summary>Added to the wall clock after every read: a negative step makes it run backwards (the monotonic clock does not).</summary>
    public TimeSpan WallStepPerRead { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
        long step = WallStepPerRead.Ticks;
        long offset = step == 0 ? Interlocked.Read(ref _wallOffset) : Interlocked.Add(ref _wallOffset, step) - step;
        return base.GetUtcNow() + TimeSpan.FromTicks(offset);
    }

    public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _monotonicOffset);

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _monotonicOffset, (long)(by.TotalSeconds * TimestampFrequency));
        Interlocked.Add(ref _wallOffset, by.Ticks);
    }

    public void StepWallClock(TimeSpan by) => Interlocked.Add(ref _wallOffset, by.Ticks);
}

internal static class PlcTestWait
{
    public static Task UntilAsync(Func<bool> condition, TimeSpan timeout, string what) => UntilAsync(condition, timeout, () => what);

    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what()}");
            await Task.Delay(50);
        }
    }
}
