using App.Backend.Api.Services.Retention;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// The hourly retention sweep: processed agent commands and commands that expired undelivered (dead PCs) are deleted
/// after <c>AgentCommands:RetentionDays</c> (default 90); queued, live and recent commands stay (backend-14 remainder).
/// </summary>
public class RetentionSweeperTests
{
    internal static readonly DateTimeOffset Now = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

    internal static (RetentionSweeper Sweeper, TestDbContextFactory Factory) NewSweeper(Dictionary<string, string?>? settings = null)
    {
        var factory = TestSupport.NewFactory("retention");
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new()).Build();
        var clock = new ManualClock(Now);
        return (new RetentionSweeper(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RetentionSweeper>.Instance, configuration, clock), factory);
    }

    private static QueuedAgentCommand Command(string name, int ageDays, bool processed, int? deliveredDaysAgo = null, int? expiresDaysAgo = null) => new()
    {
        Id = Guid.NewGuid(), ClientPcId = Guid.NewGuid(), Type = "FILE_CHECK", Payload = name, OrganizationId = "org-a",
        CreatedAt = Now.AddDays(-ageDays), IsProcessed = processed,
        DeliveredAt = deliveredDaysAgo is { } d ? Now.AddDays(-d) : null,
        ExpiresAt = expiresDaysAgo is { } e ? Now.AddDays(-e) : null
    };

    [Fact]
    public async Task ProcessedAndLongExpiredCommands_AreDeletedAfterTheRetention_OthersStay()
    {
        var (sweeper, factory) = NewSweeper();
        Assert.Equal(90, sweeper.CommandRetentionDays);
        await using (var db = factory.CreateDbContext())
        {
            db.QueuedAgentCommands.AddRange(
                Command("old-delivered", 120, processed: true, deliveredDaysAgo: 119),
                Command("old-dropped-expired", 120, processed: true),
                Command("dead-pc", 200, processed: false, expiresDaysAgo: 199),
                Command("recent-delivered", 30, processed: true, deliveredDaysAgo: 30),
                Command("delivered-late", 120, processed: true, deliveredDaysAgo: 10),
                Command("expired-recently", 100, processed: false, expiresDaysAgo: 80),
                Command("queued-no-expiry", 400, processed: false));
            await db.SaveChangesAsync();
        }

        var result = await sweeper.SweepAsync();

        Assert.Equal(3, result.AgentCommands);
        await using var check = factory.CreateDbContext();
        Assert.Equal(new[] { "delivered-late", "expired-recently", "queued-no-expiry", "recent-delivered" },
            (await check.QueuedAgentCommands.Select(c => c.Payload).ToListAsync()).Order().ToArray());
    }

    [Fact]
    public async Task CommandRetention_IsConfigurable_AndInvalidValuesFallBackToTheDefault()
    {
        var (sweeper, factory) = NewSweeper(new() { [RetentionSweeper.CommandRetentionConfigKey] = "20" });
        Assert.Equal(20, sweeper.CommandRetentionDays);
        await using (var db = factory.CreateDbContext())
        {
            db.QueuedAgentCommands.Add(Command("recent-delivered", 30, processed: true, deliveredDaysAgo: 30));
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, (await sweeper.SweepAsync()).AgentCommands);

        Assert.Equal(90, NewSweeper(new() { [RetentionSweeper.CommandRetentionConfigKey] = "0" }).Sweeper.CommandRetentionDays);
        Assert.Equal(90, NewSweeper(new() { [RetentionSweeper.CommandRetentionConfigKey] = "soon" }).Sweeper.CommandRetentionDays);
    }
}
