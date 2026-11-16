using App.Backend.Api.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// The backend's listening endpoints follow the deployment: explicit Kestrel endpoints override ASPNETCORE_URLS,
/// which left docker-compose.prod.yml (ASPNETCORE_URLS=http://+:5001, port 5001 mapped) without a listener.
/// </summary>
public class KestrelBindingsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void Development_ListensOn5099And5001_WhateverIsConfigured()
    {
        var expected = new[] { new KestrelEndpoint(5099, false), new KestrelEndpoint(5001, false) };
        Assert.Equal(expected, KestrelBindings.Resolve(Config(), isDevelopment: true));
        Assert.Equal(expected, KestrelBindings.Resolve(Config(("urls", "http://localhost:5099")), isDevelopment: true));
    }

    [Theory]
    [InlineData("urls", "http://+:5001")]                           // docker-compose.prod.yml
    [InlineData("urls", "http://+:5099;http://+:5001")]             // docker-compose.staging.yml, the Dockerfile default
    [InlineData("Kestrel:Endpoints:Http:Url", "http://+:8080")]
    public void OutsideDevelopment_ConfiguredAddressesDecide_NoExplicitEndpointOverridesThem(string key, string value) =>
        Assert.Empty(KestrelBindings.Resolve(Config((key, value)), isDevelopment: false));

    [Fact]
    public void OutsideDevelopment_WithoutConfiguredAddresses_5099_AndHttpsOnlyWithACertificate()
    {
        Assert.Equal(new[] { new KestrelEndpoint(5099, false) }, KestrelBindings.Resolve(Config(), isDevelopment: false));
        // The aspnet base image sets ASPNETCORE_HTTP_PORTS=8080; that default is not a deployment's choice.
        Assert.Equal(new[] { new KestrelEndpoint(5099, false) }, KestrelBindings.Resolve(Config(("http_ports", "8080")), isDevelopment: false));
        Assert.Equal(new[] { new KestrelEndpoint(5099, false), new KestrelEndpoint(7158, true) },
            KestrelBindings.Resolve(Config(("Kestrel:Certificates:Default:Path", "/etc/heimdall/tls.pfx")), isDevelopment: false));
    }

    [Fact]
    public void ProductionCompose_AsksForThePortItMaps()
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "docker-compose.prod.yml"))) root = Path.GetDirectoryName(root);
        if (root == null) return; // built outside the repository (out-of-tree artifacts path)
        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.prod.yml"));
        Assert.Contains("ASPNETCORE_URLS=http://+:5001", compose);
        Assert.Contains("${BACKEND_HTTP_PORT:-5001}:5001", compose);
        Assert.Contains("BACKEND_API_URL=http://backend:5001", compose);
    }
}
