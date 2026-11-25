using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Agent.Daemon;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

public class MultiTenancyAndGovernanceTests
{
    [Fact]
    public async Task MultiTenancy_WhenCurrentOrganizationIdIsSet_FiltersOutOtherTenants()
    {
        // Arrange
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;

        using (var seedContext = new AppDbContext(options))
        {
            seedContext.ClientPcs.AddRange(
                new ClientPc { Id = Guid.NewGuid(), Name = "PC-PlantA-1", MacAddress = "00:11:22:33:44:01", OrganizationId = "Plant-A" },
                new ClientPc { Id = Guid.NewGuid(), Name = "PC-PlantA-2", MacAddress = "00:11:22:33:44:02", OrganizationId = "Plant-A" },
                new ClientPc { Id = Guid.NewGuid(), Name = "PC-PlantB-1", MacAddress = "00:11:22:33:44:03", OrganizationId = "Plant-B" }
            );
            await seedContext.SaveChangesAsync();
        }

        // Act - Query with Plant-A tenant filter
        using var tenantContext = new AppDbContext(options);
        tenantContext.CurrentOrganizationId = "Plant-A";
        var plantAPcs = await tenantContext.ClientPcs.ToListAsync();

        // Assert
        Assert.Equal(2, plantAPcs.Count);
        Assert.All(plantAPcs, pc => Assert.Equal("Plant-A", pc.OrganizationId));
    }

    [Fact]
    public void ConfigurationService_WhenServerPublicKeyMissingAndAllowUnsignedFalse_RejectsCommand()
    {
        // Arrange
        var config = new AgentConfig
        {
            ServerPublicKey = null,
            AllowUnsignedCommands = false
        };
        var service = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);

        // Act
        bool isValid = service.VerifySignature("TEST_PAYLOAD", "invalid_signature");

        // Assert - Fail-secure rejection
        Assert.False(isValid);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void ConfigurationService_WhenServerPublicKeyMissingAndAllowUnsignedTrue_AcceptsOnlyInDevBuildsOutsideProduction(string environment)
    {
        var config = new AgentConfig
        {
            ServerPublicKey = null,
            AllowUnsignedCommands = true,
            Environment = environment
        };
        var service = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);

        bool isValid = service.VerifySignature("TEST_PAYLOAD", null);

#if HEIMDALL_DEV
        // Insecure dev override: development builds, never in the Production environment.
        Assert.Equal(environment != "Production", isValid);
#else
        // Release builds do not contain the bypass.
        Assert.False(isValid);
        Assert.NotNull(ConfigurationService.UnsignedCommandsIgnoredBecause(config));
#endif
    }

    [Fact]
    public async Task LocalTelemetrySpooler_BuffersAndDrainsPayloadsCorrectly()
    {
        // Arrange
        string testDir = Path.Combine(Path.GetTempPath(), "heimdall_test_spool_" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new AgentConfig { MaxSpoolDiskMb = 10 };
            var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);
            var spooler = new Heimdall.Agent.Daemon.Infrastructure.Spooling.LocalTelemetrySpooler(
                NullLogger<Heimdall.Agent.Daemon.Infrastructure.Spooling.LocalTelemetrySpooler>.Instance,
                configService,
                testDir
            );

            // Act - Buffer 2 items
            await spooler.SpoolPayloadAsync("{\"event\": 1}");
            await spooler.SpoolPayloadAsync("{\"event\": 2}");

            Assert.Equal(2, spooler.PendingCount);
            Assert.True(spooler.TotalSizeBytes > 0);

            var received = new List<string>();
            int drainedCount = await spooler.DrainSpoolAsync(payload =>
            {
                received.Add(payload);
                return Task.FromResult(true);
            });

            // Assert
            Assert.Equal(2, drainedCount);
            Assert.Equal(2, received.Count);
            Assert.Contains("{\"event\": 1}", received);
            Assert.Contains("{\"event\": 2}", received);
            Assert.Equal(0, spooler.PendingCount);
            Assert.Equal(0, spooler.TotalSizeBytes);

            // Second drain should be 0 because spooled files are cleared
            int secondDrain = await spooler.DrainSpoolAsync(_ => Task.FromResult(true));
            Assert.Equal(0, secondDrain);
        }
        finally
        {
            if (Directory.Exists(testDir))
            {
                Directory.Delete(testDir, true);
            }
        }
    }
}
