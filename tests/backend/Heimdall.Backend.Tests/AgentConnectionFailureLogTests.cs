using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// An unreachable broker must not flood the log (as a Windows service: the Application event log). Seen on the
/// test VM: an Error with the full exception plus two warnings every 10-20 s for as long as the broker was away.
/// </summary>
public class AgentConnectionFailureLogTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 13, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    [Fact]
    public void RepeatedFailureLog_WarnsOnTheFirstFailure_ThenOncePerInterval_AndResetsOnSuccess()
    {
        var clock = new ManualClock();
        var log = new RepeatedFailureLog(TimeSpan.FromMinutes(10), clock);
        var start = clock.Now;

        Assert.True(log.Fail(out int attempts, out var since));
        Assert.Equal(1, attempts);
        Assert.Equal(start, since);

        int warnings = 0;
        for (int i = 0; i < 60; i++) // 20 minutes of attempts every 20 s
        {
            clock.Now += TimeSpan.FromSeconds(20);
            if (log.Fail(out attempts, out since)) warnings++;
        }
        Assert.Equal(2, warnings); // reminders at 10 and 20 minutes
        Assert.Equal(61, attempts);
        Assert.Equal(start, since);

        Assert.Equal(61, log.Succeed(out var outage));
        Assert.Equal(TimeSpan.FromMinutes(20), outage);
        Assert.Equal(0, log.Succeed(out _));

        // A new outage starts a new series with its own first warning.
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(log.Fail(out attempts, out since));
        Assert.Equal(1, attempts);
        Assert.Equal(clock.Now, since);
    }

    [Fact]
    public async Task MqttClient_UnreachableBroker_LogsOneWarningWithoutStackTrace_ThenDebug()
    {
        // A host that cannot resolve (.invalid is reserved): every attempt fails fast. No environment
        // variables, so tests running in parallel keep their broker endpoints.
        const string host = "heimdall-broker-test.invalid";
        var logger = new RecordingLogger<MqttAgentClient>();
        var config = new ConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ConfigurationService>.Instance,
            new AgentConfig { BackendUrl = $"http://{host}:5001" });
        Assert.Null(Environment.GetEnvironmentVariable("MQTT_BROKER_HOST"));

        await using (var client = new MqttAgentClient(logger, config))
        {
            for (int i = 0; i < 5; i++)
            {
                Assert.False(await client.PublishRawAsync("heimdall/devices/x/system_info", new byte[] { 1 }));
            }
        }

        List<(LogLevel Level, string Message, Exception? Exception)> entries;
        lock (logger.Entries) entries = logger.Entries.ToList();
        var loud = entries.Where(e => e.Level >= LogLevel.Warning).ToList();
        var warning = Assert.Single(loud);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Null(warning.Exception);
        Assert.Contains($"{host}:1883", warning.Message);
        Assert.True(entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains("connection attempt")) >= 4);
    }
}
