using System.Net;
using System.Net.Sockets;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.TaskTracking;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Outbound calls for administrator-supplied URLs (task trackers) stay off internal addresses (review r9 A-3).</summary>
public class OutboundAddressGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.10.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("169.254.169.254")]
    [InlineData("fe80::1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.18.0.3")]
    [InlineData("192.168.1.10")]
    [InlineData("100.64.0.1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public void InternalAddresses_AreRefused_ByDefault(string address)
        => Assert.False(new OutboundAddressGuard().IsPermitted(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("2606:4700:4700::1111")]
    public void PublicAddresses_ArePermitted(string address)
        => Assert.True(new OutboundAddressGuard().IsPermitted(IPAddress.Parse(address)));

    [Fact]
    public void OpenedPrivateNetworks_ArePermitted_LoopbackAndLinkLocalNever()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OutboundAddressGuard.AllowedPrivateNetworksKey] = "10.20.0.0/16; 192.168.5.7, 127.0.0.0/8 169.254.0.0/16"
        }).Build();
        var guard = OutboundAddressGuard.FromConfiguration(configuration);

        Assert.True(guard.IsPermitted(IPAddress.Parse("10.20.3.4")));
        Assert.True(guard.IsPermitted(IPAddress.Parse("192.168.5.7")));
        Assert.False(guard.IsPermitted(IPAddress.Parse("10.21.0.1")));
        Assert.False(guard.IsPermitted(IPAddress.Parse("127.0.0.1")));
        Assert.False(guard.IsPermitted(IPAddress.Parse("169.254.169.254")));

        var broken = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OutboundAddressGuard.AllowedPrivateNetworksKey] = "intranet"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => OutboundAddressGuard.FromConfiguration(broken));
    }

    /// <summary>
    /// The connect callback decides on the address it connects to: a name resolving to loopback (as after a DNS
    /// rebinding) never gets a connection, and nothing reaches the listener.
    /// </summary>
    [Fact]
    public async Task GuardedHandler_NeverConnectsToLoopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new HttpClient(TaskTrackerHttp.GuardedHandler(new OutboundAddressGuard()));

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://localhost:{port}/api/v1/secrets"));
        Assert.Contains("loopback", refused.ToString());
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://127.0.0.1:{port}/"));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task OnPremiseConnection_IsAccepted_WhenTheOperatorOpenedItsNetwork()
    {
        var guard = new OutboundAddressGuard(new[] { IPNetwork.Parse("10.1.0.0/16") });
        Assert.Null(await guard.CheckUrlAsync("http://10.1.2.3/rest/api/2/issue/{key}"));
        Assert.NotNull(await guard.CheckUrlAsync("http://10.2.0.1/"));
        Assert.NotNull(await guard.CheckUrlAsync("http://[::ffff:169.254.169.254]/"));
    }

    [Fact]
    public void TestAnswer_CarriesABoundedPrintableStatusOnly()
    {
        Assert.Null(TaskTrackerConnectionController.TestStatus("  "));
        Assert.Equal("Done", TaskTrackerConnectionController.TestStatus("Done\r\n"));
        Assert.Equal(64, TaskTrackerConnectionController.TestStatus(new string('x', 5000))!.Length);
    }
}
