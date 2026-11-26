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

    /// <summary>
    /// IPv6 forms that carry an internal IPv4 address (NAT64, 6to4, IPv4-compatible) and IETF special-purpose ranges
    /// are not public addresses (review r10 B-6).
    /// </summary>
    [Theory]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b::a00:5")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("64:ff9b:1::a00:5")]
    [InlineData("2002:7f00:1::")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("::7f00:1")]
    [InlineData("::a00:5")]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")]
    [InlineData("fec0::1")]
    [InlineData("2001:db8::1")]
    [InlineData("100::1")]
    [InlineData("2001:2::1")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    public void EmbeddedAndSpecialPurposeAddresses_AreRefused_ByDefault(string address)
        => Assert.False(new OutboundAddressGuard().IsPermitted(IPAddress.Parse(address)));

    [Theory]
    [InlineData("64:ff9b::808:808")]
    [InlineData("2002:808:808::1")]
    public void EmbeddedPublicIPv4_IsPermitted(string address)
        => Assert.True(new OutboundAddressGuard().IsPermitted(IPAddress.Parse(address)));

    [Fact]
    public void OpenedPrivateNetwork_CoversItsNat64Form_TheCompatibleFormOfLoopbackNever()
    {
        var guard = new OutboundAddressGuard(new[] { IPNetwork.Parse("10.0.0.0/8") });
        Assert.True(guard.IsPermitted(IPAddress.Parse("64:ff9b::a00:5")));
        Assert.False(guard.IsPermitted(IPAddress.Parse("64:ff9b::7f00:1")));
    }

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

    /// <summary>
    /// A name the backend cannot resolve is refused before sending: behind a proxy the connect check would see only
    /// the proxy, and the proxy's resolver may know internal names (review r10 B-5).
    /// </summary>
    [Fact]
    public async Task UnresolvableName_IsRefused()
        => Assert.NotNull(await new OutboundAddressGuard().CheckUrlAsync("http://jira-admin.heimdall-test.invalid/rest"));

    /// <summary>The guarded handler ignores the environment's HTTP(S)_PROXY; only an explicit TaskTrackers:Proxy is used (review r10 B-5).</summary>
    [Fact]
    public void GuardedHandler_UsesNoProxy_UnlessOneIsConfigured()
    {
        using var direct = TaskTrackerHttp.GuardedHandler(new OutboundAddressGuard());
        Assert.False(direct.UseProxy);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TaskTrackerHttp.ProxyKey] = "http://proxy.plant.example:3128"
        }).Build();
        using var proxied = TaskTrackerHttp.GuardedHandler(new OutboundAddressGuard(), TaskTrackerHttp.ProxyFromConfiguration(configuration));
        Assert.True(proxied.UseProxy);
        Assert.Equal(new Uri("http://proxy.plant.example:3128/"), proxied.Proxy!.GetProxy(new Uri("https://jira.example.com/"))!);

        var broken = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TaskTrackerHttp.ProxyKey] = "socks://x"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => TaskTrackerHttp.ProxyFromConfiguration(broken));
    }

    [Fact]
    public void TestAnswer_CarriesABoundedPrintableStatusOnly()
    {
        Assert.Null(TaskTrackerConnectionController.TestStatus("  "));
        Assert.Equal("Done", TaskTrackerConnectionController.TestStatus("Done\r\n"));
        Assert.Equal(64, TaskTrackerConnectionController.TestStatus(new string('x', 5000))!.Length);
    }
}
