using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using App.Backend.Api.Services.Plugins;
using App.Infrastructure.Repositories;
using App.Infrastructure.Security;
using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>Monotonic controller LastOnline and the refusal to sign with a temporary key outside Development / Test.</summary>
public class IngestionHardeningTests
{
    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"ingest-hardening-{Guid.NewGuid()}").Options);

    [Fact]
    public async Task Upsert_DoesNotMoveLastOnlineBackwards()
    {
        await using var db = NewDb();
        var repo = new ControllerRepository(db);
        var fresh = DateTimeOffset.UtcNow;

        await repo.UpsertByMacAddressAsync(new ClientPc { MacAddress = "00:11:22:33:44:55", Hostname = "ipc-1", LastOnline = fresh });
        // A spool drain replays an older heartbeat after the newer one.
        var stored = await repo.UpsertByMacAddressAsync(new ClientPc { MacAddress = "00:11:22:33:44:55", Hostname = "ipc-1", LastOnline = fresh.AddMinutes(-30) });
        Assert.Equal(fresh, stored.LastOnline);

        var newer = fresh.AddSeconds(5);
        stored = await repo.UpsertByMacAddressAsync(new ClientPc { MacAddress = "00:11:22:33:44:55", Hostname = "ipc-1", LastOnline = newer });
        Assert.Equal(newer, stored.LastOnline);
    }

    private static PluginService ServiceIn(string environment)
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var signer = CommandSigner.FromEnvironment(CommandSigner.AllowsTemporaryKey(environment));
        return new PluginService(scopes, NullLogger<PluginService>.Instance, signer, pki: null);
    }

    private static PluginManifest Manifest() => new() { PluginId = "sig-check", Name = "Sig check", Version = "1.0.0", Entrypoint = "main.py" };

    [Fact]
    public async Task Production_WithoutMasterKey_RefusesToSign()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HEIMDALL_MASTER_PRIVATE_KEY"))) return; // a configured key signs everywhere
        var service = ServiceIn("Production");
        await Assert.ThrowsAsync<SigningKeyUnavailableException>(() =>
            service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "print(1)" }, sign: true));
    }

    [Fact]
    public async Task Development_WithoutMasterKey_SignsWithTemporaryKey()
    {
        var service = ServiceIn("Development");
        var registered = await service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "print(1)" }, sign: true);
        Assert.False(string.IsNullOrEmpty(registered.Signature));
    }
}
