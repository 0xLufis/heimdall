using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Mqtt;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The broker the backend's ingestion client subscribes to (review finding sweep-07): with the embedded broker it is always
/// that broker (loopback, MQTT_EMBEDDED_PORT); MQTT_BROKER_HOST / MQTT_BROKER_PORT naming another one is refused outside
/// Development, since one of the two brokers would then have no subscriber and acknowledge agent reports into the void.
/// </summary>
public class MqttIngestionEndpointTests
{
    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    [Fact]
    public void EmbeddedBroker_IsDialledOnLoopbackAndItsOwnPort()
    {
        // Only the embedded port was moved (the finding's scenario): the client used to dial the default 127.0.0.1:1883.
        var moved = MqttIngestionHostedService.ResolveIngestionEndpoint(new MqttOptions { EmbeddedBrokerPort = 8883 }, Config(), 8883);
        Assert.Equal(("127.0.0.1", 8883, (string?)null), (moved.Host, moved.Port, moved.Mismatch));

        // The development and staging environment files name the embedded broker: consistent.
        var consistent = MqttIngestionHostedService.ResolveIngestionEndpoint(new MqttOptions(),
            Config(("MQTT_BROKER_HOST", "localhost"), ("MQTT_BROKER_PORT", "1883")), 1883);
        Assert.Equal(("127.0.0.1", 1883, (string?)null), (consistent.Host, consistent.Port, consistent.Mismatch));
        Assert.Null(MqttIngestionHostedService.ResolveIngestionEndpoint(new MqttOptions(), Config(("Mqtt:BrokerHost", "::1")), 1883).Mismatch);
    }

    [Fact]
    public void BrokerSettings_NamingAnotherBroker_AreAMismatch_WithTheEmbeddedBroker()
    {
        var otherHost = MqttIngestionHostedService.ResolveIngestionEndpoint(new MqttOptions(), Config(("MQTT_BROKER_HOST", "mosquitto")), 1883);
        Assert.Contains("MQTT_EMBEDDED_BROKER=false", otherHost.Mismatch);
        Assert.Equal(("127.0.0.1", 1883), (otherHost.Host, otherHost.Port));

        var otherPort = MqttIngestionHostedService.ResolveIngestionEndpoint(new MqttOptions { EmbeddedBrokerPort = 8883 }, Config(("MQTT_BROKER_PORT", "1883")), 8883);
        Assert.Contains("MQTT_EMBEDDED_PORT 8883", otherPort.Mismatch);

        // Without the embedded broker the settings name the external broker, whatever they are.
        var external = MqttIngestionHostedService.ResolveIngestionEndpoint(
            new MqttOptions { EmbeddedBrokerEnabled = false, BrokerHost = "mosquitto", BrokerPort = 1884 }, Config(("MQTT_BROKER_HOST", "mosquitto")), 1883);
        Assert.Equal(("mosquitto", 1884, (string?)null), (external.Host, external.Port, external.Mismatch));
    }

    [Fact]
    public async Task Mismatch_RefusesToStart_OutsideDevelopment()
    {
        var configuration = Config(("MQTT_BROKER_HOST", "mosquitto"));
        var options = Options.Create(new MqttOptions());
        var production = new HostingEnvironment { EnvironmentName = "Production" };
        var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance, options, configuration, production);
        using var service = new MqttIngestionHostedService(NullLogger<MqttIngestionHostedService>.Instance, broker,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), options, configuration,
            environment: production);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
        Assert.Contains("MQTT_BROKER_HOST is 'mosquitto'", refused.Message);
        Assert.False(broker.IsRunning); // refused before the embedded broker was started
    }
}
