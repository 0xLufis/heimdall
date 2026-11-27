using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Builds the real service provider with scope and build-time validation on, so a captive dependency or an
/// unresolvable registration fails here. The host runs in the Test environment of
/// <see cref="CustomWebApplicationFactory"/> (in-memory database, no hosted services): the default Development
/// environment is refused by a release build (<c>StartupSecurityPosture.EnsureEnvironmentMatchesBuild</c>), and CI
/// tests the Release build. Test does not switch the validation on by itself, so it is switched on explicitly.
/// </summary>
public class DependencyInjectionIntegrityTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WebApplicationFactory<Heimdall.Backend.Api.Program> _factory;

    public DependencyInjectionIntegrityTests(CustomWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder => builder.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        }));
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
