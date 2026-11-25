using System;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Heimdall.Backend.Tests;

public class DependencyInjectionIntegrityTests : IClassFixture<WebApplicationFactory<Heimdall.Backend.Api.Program>>
{
    private readonly WebApplicationFactory<Heimdall.Backend.Api.Program> _factory;

    public DependencyInjectionIntegrityTests(WebApplicationFactory<Heimdall.Backend.Api.Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=localhost;Database=dummy;Username=test;Password=test");
            builder.UseSetting("REDIS_CONNECTION_STRING", "localhost:6379");
            builder.ConfigureServices(services =>
            {
                var distCache = services.FirstOrDefault(d => d.ServiceType == typeof(IDistributedCache));
                if (distCache != null) services.Remove(distCache);
                services.AddDistributedMemoryCache();

                var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
                foreach (var h in hosted) services.Remove(h);
            });
        });
    }

    [Fact]
    public void ServiceProvider_ValidatesAllDescriptors_WithoutCaptiveDependencies()
    {
        // Act: Resolving Services triggers full DI descriptor and scope validation
        var services = _factory.Services;
        Assert.NotNull(services);

        // Verify key services can be resolved without runtime exceptions
        using var scope = services.CreateScope();
        var pluginService = scope.ServiceProvider.GetService<Heimdall.Backend.Api.Services.Plugins.IPluginService>();
        Assert.NotNull(pluginService);
    }
}
