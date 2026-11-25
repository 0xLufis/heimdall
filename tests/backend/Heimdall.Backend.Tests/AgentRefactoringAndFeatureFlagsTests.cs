using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.CommandHandling;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
using Heimdall.Agent.Daemon.Infrastructure.Drivers;
using Heimdall.Agent.Daemon.Infrastructure.FileSystem;
using Heimdall.Agent.Daemon.Infrastructure.Opc;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Agent.Daemon.Reporting.Triggers;
using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Protos;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

public class AgentRefactoringAndFeatureFlagsTests
{
    [Fact]
    public void AgentFeatureFlags_DefaultsToFalse_InProduction()
    {
        var flags = AgentFeatureFlags.FromEnvironment("Production");
        Assert.False(flags.EnableDevFeatures);
        Assert.False(flags.EnableDebugFeatures);
    }

    [Fact]
    public void AgentFeatureFlags_EnablesDevFeatures_WhenEnvironmentIsDevelopment()
    {
        var flags = AgentFeatureFlags.FromEnvironment("Development");
        // A build without HEIMDALL_DEV contains no dev features: requested, but off.
        Assert.Equal(HeimdallBuild.DevFeatures, flags.EnableDevFeatures);
        Assert.Equal(!HeimdallBuild.DevFeatures, flags.DevFeaturesNotInBuild);
        Assert.False(flags.EnableDebugFeatures);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    public void AgentFeatureFlags_IsTruthy_ParsesCorrectly(string input, bool expected)
    {
        Assert.Equal(expected, AgentFeatureFlags.IsTruthy(input));
    }

    [Fact]
    public void AgentFeatureFlags_FromProvider_CascadesSettingsProperly()
    {
        var dict = new Dictionary<string, string?>
        {
            ["AgentFeatureFlags:EnableDevFeatures"] = "true",
            ["AgentFeatureFlags:EnableDebugFeatures"] = "true"
        };

        var flags = AgentFeatureFlags.FromProvider(key => dict.GetValueOrDefault(key), "Staging");
        Assert.Equal(HeimdallBuild.DevFeatures, flags.EnableDevFeatures);
        // Debug features share the dev features' build flag.
        Assert.Equal(HeimdallBuild.DevFeatures, flags.EnableDebugFeatures);
        Assert.Equal(!HeimdallBuild.DevFeatures, flags.DebugFeaturesNotInBuild);

        // Production never runs dev features, whatever the flags say (fail closed).
        var production = AgentFeatureFlags.FromProvider(key => dict.GetValueOrDefault(key), "Production");
        Assert.False(production.EnableDevFeatures);
        Assert.Equal(HeimdallBuild.DevFeatures, production.DevFeaturesRefusedInProduction);
        Assert.Equal(HeimdallBuild.DevFeatures, production.EnableDebugFeatures);
    }

#pragma warning disable CA1416 // Testing Windows PInvoke constants across cross-platform test runner
    [Fact]
    public void SetupApiNative_DeviceClassGuids_MatchStandardMicrosoftConstants()
    {
        Assert.Equal(new Guid("{4d36e972-e325-11ce-bfc1-08002be10318}"), SetupApiNative.DeviceSetupClasses.Net);
        Assert.Equal(new Guid("{4d36e97d-e325-11ce-bfc1-08002be10318}"), SetupApiNative.DeviceSetupClasses.System);
        Assert.Equal(new Guid("{4d36e978-e325-11ce-bfc1-08002be10318}"), SetupApiNative.DeviceSetupClasses.Ports);
        Assert.Equal(new Guid("{36fc9e60-c465-11cf-8056-444553540000}"), SetupApiNative.DeviceSetupClasses.Usb);
        Assert.Equal(new Guid("{86e0d1e0-8089-11d0-9ce4-08003e301f73}"), SetupApiNative.DeviceInterfaceClasses.ComPort);

        // Verify backward-compatibility aliases
        Assert.Equal(SetupApiNative.DeviceSetupClasses.Net, SetupApiNative.GUID_DEVCLASS_NET);
        Assert.Equal(SetupApiNative.DeviceSetupClasses.System, SetupApiNative.GUID_DEVCLASS_SYSTEM);
        Assert.Equal(SetupApiNative.DeviceInterfaceClasses.ComPort, SetupApiNative.GUID_DEVINTERFACE_COMPORT);
    }
#pragma warning restore CA1416

    private sealed class AcceptAllCommands : ICommandAuthenticator
    {
        public CommandAuthentication Authenticate(ServerCommand command) => CommandAuthentication.Accept("test");
    }

    [Fact]
    public async Task UpdateConfig_WithAnUnknownKey_FailsWithTheReason_ForTheCommandResult()
    {
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
        var handler = new CommandHandler(configService, NullLogger<CommandHandler>.Instance, authenticator: new AcceptAllCommands());

        var result = await handler.HandleCommandAsync(new ServerCommand { Type = "UPDATE_CONFIG", Payload = "{\"SamplingIntervalSeconds\":30}" });

        Assert.False(result.Success); // was "Configuration updated successfully"
        Assert.Equal("Configuration update rejected: SamplingIntervalSeconds is not a setting of this agent version; nothing was changed", result.Message);
    }

    [Fact]
    public async Task CommandHandler_GuardsDiagnosticDumps_UnderFeatureFlags()
    {
        var config = new AgentConfig { AllowRemoteExecution = true };
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);

        // Production flags (EnableDebugFeatures = false); authentication is not what this test is about.
        var prodFlags = new AgentFeatureFlags { EnableDebugFeatures = false };
        var prodHandler = new CommandHandler(configService, NullLogger<CommandHandler>.Instance, featureFlags: prodFlags,
            authenticator: new AcceptAllCommands());

        var dumpCommand = new ServerCommand
        {
            Type = "DIAGNOSTIC_DUMP",
            Payload = "{\"target\": \"memory\"}",
            Signature = "sig"
        };

        var prodResult = await prodHandler.HandleCommandAsync(dumpCommand);
        Assert.False(prodResult.Success);
        Assert.Equal(ErrorCode.RemoteExecutionDisabled, prodResult.ErrorCode);

        // Debug flags enabled (EnableDebugFeatures = true)
        var debugFlags = new AgentFeatureFlags { EnableDebugFeatures = true };
        var debugHandler = new CommandHandler(configService, NullLogger<CommandHandler>.Instance, featureFlags: debugFlags,
            authenticator: new AcceptAllCommands());

        var debugResult = await debugHandler.HandleCommandAsync(dumpCommand);
#if HEIMDALL_DEV
        // Past the gate, but the agent has no diagnostic runner: it says so instead of reporting a run.
        Assert.False(debugResult.Success);
        Assert.Equal(ErrorCode.InvalidInput, debugResult.ErrorCode);
        Assert.Contains("not implemented", debugResult.Message);
#else
        // A release build has no diagnostic dumps, whatever the flags say.
        Assert.False(debugResult.Success);
        Assert.Equal(ErrorCode.RemoteExecutionDisabled, debugResult.ErrorCode);
#endif
    }

    [Fact]
    public async Task Worker_RunsWithoutInjectedSimulationServers()
    {
        // The constructor shape a release build has (no simulation servers): starts and stops cleanly.
        var flags = new AgentFeatureFlags { EnableDevFeatures = false };
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
        var cmdHandler = new CommandHandler(configService, NullLogger<CommandHandler>.Instance, featureFlags: flags);
        using var worker = new Worker(NullLogger<Worker>.Instance, new MockSystemInfoService(), new MockReporter(), cmdHandler, featureFlags: flags);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await worker.StartAsync(cts.Token);
        await Task.Delay(60);
        await worker.StopAsync(CancellationToken.None);
    }

#if HEIMDALL_DEV
    // The ADS / OPC UA simulation servers exist in dev builds only (HEIMDALL_DEV).
    [Fact]
    public async Task Worker_GuardsMockSimulationServers_WhenDevFeaturesDisabled()
    {
        var prodFlags = new AgentFeatureFlags { EnableDevFeatures = false };
        var mockAds = new MockAdsServer();
        var mockOpc = new MockOpcServer();

        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
        var cmdHandler = new CommandHandler(configService, NullLogger<CommandHandler>.Instance, featureFlags: prodFlags);
        var sysInfo = new MockSystemInfoService();

        var worker = new Worker(
            NullLogger<Worker>.Instance,
            sysInfo,
            new MockReporter(),
            cmdHandler,
            adsServer: mockAds,
            opcServer: mockOpc,
            featureFlags: prodFlags
        );

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await worker.StartAsync(cts.Token);
        await Task.Delay(60);
        await worker.StopAsync(CancellationToken.None);

        // In production mode, mock ADS and OPC servers should NOT have been started
        Assert.False(mockAds.WasStarted);
        Assert.False(mockOpc.WasStarted);
    }

    [Fact]
    public async Task Worker_StartsMockSimulationServers_WhenDevFeaturesEnabled()
    {
        var devFlags = new AgentFeatureFlags { EnableDevFeatures = true };
        var mockAds = new MockAdsServer();
        var mockOpc = new MockOpcServer();

        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
        var cmdHandler = new CommandHandler(configService, NullLogger<CommandHandler>.Instance, featureFlags: devFlags);
        var sysInfo = new MockSystemInfoService();

        var worker = new Worker(
            NullLogger<Worker>.Instance,
            sysInfo,
            new MockReporter(),
            cmdHandler,
            adsServer: mockAds,
            opcServer: mockOpc,
            featureFlags: devFlags
        );

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await worker.StartAsync(cts.Token);
        await Task.Delay(60);
        await worker.StopAsync(CancellationToken.None);

        // In dev mode, mock ADS and OPC servers SHOULD have been started
        Assert.True(mockAds.WasStarted);
        Assert.True(mockOpc.WasStarted);
    }

#endif

    private class MockSystemInfoService : ISystemInfoService
    {
        public SystemInfoData GetSystemInfo() => new SystemInfoData();
        public List<Heimdall.Contracts.Drivers.DeviceDriver> GetInstalledDrivers() => new();
    }

#if HEIMDALL_DEV
    private class MockAdsServer : IAdsSimulationServer
    {
        public bool WasStarted { get; private set; }
        public string AmsNetId => "127.0.0.1.1.1";
        public ushort AmsPort => 851;
        public int Port => 48898;
        public ushort CurrentAdsState { get; set; } = AdsSimulationServer.ADSSTATE_RUN;
        public bool IsListening => WasStarted;
        public long TotalRequestsHandled => 0;
        public System.Collections.Concurrent.ConcurrentDictionary<string, object> SimulatedVariables => new();

        public void Start() => WasStarted = true;
        public void Stop() => WasStarted = false;
        public void Dispose() { }
    }

    private class MockOpcServer : IMinimalOpcServer
    {
        public bool WasStarted { get; private set; }
        public int Port => 4840;
        public string EndpointUrl => $"opc.tcp://127.0.0.1:{Port}";
        public bool IsListening => WasStarted;
        public long TotalConnectionsHandled => 0;
        public System.Collections.Concurrent.ConcurrentDictionary<string, object> ServerNodes => new();

        public void Start() => WasStarted = true;
        public void Stop() => WasStarted = false;
        public void Dispose() { }
    }

#endif

    private sealed class ThrowingFirstHandler : ICommandHandler
    {
        public List<string> Executed { get; } = new();
        public Task<CommandExecutionResult> HandleCommandAsync(ServerCommand command)
        {
            if (command.Nonce == "bad") throw new ArgumentOutOfRangeException("IssuedAtUnixMs", "out of the DateTimeOffset range");
            Executed.Add(command.Nonce);
            return Task.FromResult(new CommandExecutionResult(true, "Configuration updated successfully"));
        }
    }

    private sealed class RecordingMqtt : IMqttAgentClient
    {
        public List<(string Topic, AgentEventMessage Event)> Published { get; } = new();
        public bool IsConnected => true;
        public string BrokerHost => "test";
        public int BrokerPort => 1883;
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : Google.Protobuf.IMessage
        {
            Published.Add((topic, AgentEventMessage.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(message))));
            return Task.FromResult(true);
        }
        public Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task OneCommandThatThrows_DoesNotCostTheRestOfItsBatch_AndIsReportedFailed()
    {
        var handler = new ThrowingFirstHandler();
        var mqtt = new RecordingMqtt();
        using var worker = new Worker(NullLogger<Worker>.Instance, new MockSystemInfoService(), new MockReporter(), handler, mqttClient: mqtt);
        var execute = typeof(Worker).GetMethod("ExecuteCommandAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        // The batch of one system-info response (or one commands-topic message): the first command blows up.
        foreach (var nonce in new[] { "bad", "good" })
        {
            await (Task)execute.Invoke(worker, new object[] { new ServerCommand { Type = "UPDATE_CONFIG", Nonce = nonce }, "HMD-BATCH-1", "ipc-batch", CancellationToken.None })!;
        }

        Assert.Equal(new[] { "good" }, handler.Executed);
        Assert.Equal(new[] { "UPDATE_CONFIG failed", "UPDATE_CONFIG executed" },
            mqtt.Published.Select(p => p.Event.Message.Split(':')[0]).ToArray());
        Assert.All(mqtt.Published, p => Assert.Equal(Heimdall.Contracts.Mqtt.MqttTopics.Events("HMD-BATCH-1"), p.Topic));
    }

    private sealed class ForcedOnlyTriggers : ITelemetryTriggerEngine
    {
        private long _evaluations;
        public List<string?> ForcedReasons { get; } = new();
        public long TotalEvaluations => Interlocked.Read(ref _evaluations);
        public long TotalTriggeredReports => ForcedReasons.Count;
        public DateTimeOffset LastEvaluationTime => DateTimeOffset.UtcNow;
        public TriggerEvaluation? LastEvaluationResult => null;
        public void RegisterTrigger(ITelemetryTrigger trigger) { }
        public TriggerEvaluation Evaluate(TriggerContext context)
        {
            Interlocked.Increment(ref _evaluations);
            if (context.ForceReport) lock (ForcedReasons) ForcedReasons.Add(context.ForceReason);
            return new TriggerEvaluation { Triggered = context.ForceReport, Reason = context.ForceReason ?? string.Empty };
        }
    }

    private sealed class CallbackReporter : ISystemInfoReporter
    {
        public Action? DuringReport { get; set; }
        public Task<SystemInfoResponse?> ReportInfoAsync(SystemInfoData data)
        {
            var during = DuringReport;
            DuringReport = null;
            during?.Invoke();
            return Task.FromResult<SystemInfoResponse?>(new SystemInfoResponse { Success = true });
        }
        public IConfigurationService GetConfigService() => new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
        public Task<SystemInfoResponse?> TriggerSyncAsync() => Task.FromResult<SystemInfoResponse?>(new SystemInfoResponse { Success = true });
    }

    [Fact]
    public async Task RequestImmediateReport_WakesTheLoop_AndARequestDuringAReportIsKept()
    {
        var triggers = new ForcedOnlyTriggers();
        var reporter = new CallbackReporter();
        using var worker = new Worker(NullLogger<Worker>.Instance, new MockSystemInfoService(), reporter, new ThrowingFirstHandler(),
            triggerEngine: triggers, featureFlags: new AgentFeatureFlags());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // After the start-up spread (up to 3 s) the first, unforced cycle runs; the loop then sleeps for ~10 s.
            for (int i = 0; i < 300 && triggers.TotalEvaluations == 0; i++) await Task.Delay(25);
            Assert.True(triggers.TotalEvaluations > 0);

            // The dashboard's "report now"; a second request (an ADS state change) arrives while that report is sent.
            reporter.DuringReport = () => worker.RequestImmediateReport("second");
            var requestedAt = DateTime.UtcNow;
            worker.RequestImmediateReport("first");
            for (int i = 0; i < 200 && triggers.ForcedReasons.Count < 2; i++) await Task.Delay(25);

            Assert.Equal(new[] { "first", "second" }, triggers.ForcedReasons.ToArray()); // the old loop slept through it and cleared "second"
            Assert.True(DateTime.UtcNow - requestedAt < TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private class MockReporter : ISystemInfoReporter
    {
        public Task<SystemInfoResponse?> ReportInfoAsync(SystemInfoData data)
            => Task.FromResult<SystemInfoResponse?>(new SystemInfoResponse { Success = true });

        public IConfigurationService GetConfigService()
            => new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());

        public Task<SystemInfoResponse?> TriggerSyncAsync()
            => Task.FromResult<SystemInfoResponse?>(new SystemInfoResponse { Success = true });
    }
}
