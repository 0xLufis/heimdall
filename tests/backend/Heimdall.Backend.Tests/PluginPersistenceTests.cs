using Heimdall.Backend.Api.Services.Plugins;
using Heimdall.Shared.Data;
using Heimdall.Contracts.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Plugin packages live in <c>plugin_packages</c>: they survive a restart and a tampered row is refused.</summary>
public class PluginPersistenceTests
{
    private static PluginManifest Manifest(string id) => new() { PluginId = id, Name = "Spindle monitor", Version = "1.2.0", Entrypoint = "main.py" };

    [Fact]
    public async Task RegisteredPlugins_SurviveANewServiceInstance()
    {
        var factory = TestSupport.NewFactory("plugins");
        await using (var db = factory.CreateDbContext())
        {
            var first = new PluginService(db, NullLogger<PluginService>.Instance);
            await first.RegisterAndSignPluginAsync(Manifest("spindle-monitor"), new Dictionary<string, string> { ["main.py"] = "print('x')" });
        }

        // "Restart": a new service over a new context sees the plugin, files and signature intact.
        await using var fresh = factory.CreateDbContext();
        var second = new PluginService(fresh, NullLogger<PluginService>.Instance);
        var listed = Assert.Single(await second.ListPluginsAsync());
        Assert.Equal("spindle-monitor", listed.PluginId);
        var bundle = await second.GetPluginBundleAsync("spindle-monitor");
        Assert.NotNull(bundle);
        Assert.Equal("print('x')", bundle!.Files["main.py"]);
        Assert.True(bundle.Manifest.IsSigned);
        var row = await fresh.PluginPackages.SingleAsync();
        Assert.Equal(PluginService.BundleHash(row.BundleJson), row.BundleSha256);

        Assert.True(await second.DeletePluginAsync("spindle-monitor"));
        Assert.Empty(await second.ListPluginsAsync());
        Assert.False(await second.DeletePluginAsync("spindle-monitor"));
    }

    [Fact]
    public async Task ReRegistering_ReplacesTheRow()
    {
        await using var db = TestSupport.NewFactory("plugins-replace").CreateDbContext();
        var service = new PluginService(db, NullLogger<PluginService>.Instance);
        await service.RegisterAndSignPluginAsync(Manifest("p"), new Dictionary<string, string> { ["main.py"] = "1" });
        await service.RegisterAndSignPluginAsync(Manifest("p") with { Version = "2.0.0" }, new Dictionary<string, string> { ["main.py"] = "2" });
        var row = await db.PluginPackages.SingleAsync();
        Assert.Equal("2.0.0", row.Version);
        Assert.Equal("2", (await service.GetPluginBundleAsync("p"))!.Files["main.py"]);
    }

    [Fact]
    public async Task ATamperedPackage_IsRefused()
    {
        await using var db = TestSupport.NewFactory("plugins-tamper").CreateDbContext();
        var service = new PluginService(db, NullLogger<PluginService>.Instance);
        await service.RegisterAndSignPluginAsync(Manifest("p"), new Dictionary<string, string> { ["main.py"] = "safe_payload" });

        var row = await db.PluginPackages.SingleAsync();
        row.BundleJson = row.BundleJson.Replace("safe_payload", "evil_payload");
        await db.SaveChangesAsync();

        Assert.Null(await service.GetPluginBundleAsync("p"));
        Assert.Null(await service.PushPluginToAgentAsync("p", Guid.NewGuid()));
    }
}
