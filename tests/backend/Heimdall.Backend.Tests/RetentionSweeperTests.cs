using Heimdall.Backend.Api.Services.Retention;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The hourly retention sweep: processed agent commands and commands that expired undelivered (dead PCs) are deleted
/// after <c>AgentCommands:RetentionDays</c> (default 90); queued, live and recent commands stay (backend-14 remainder).
/// Agent events and audit rows go after <c>AgentEvents:RetentionDays</c> (90) and <c>Audit:RetentionDays</c> (365); audit
/// rows are append-only in PostgreSQL except for the sweep (Y1 audit-retention).
/// </summary>
public class RetentionSweeperTests
{
    internal static readonly DateTimeOffset Now = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

    internal static (RetentionSweeper Sweeper, TestDbContextFactory Factory) NewSweeper(Dictionary<string, string?>? settings = null)
    {
        var factory = TestSupport.NewFactory("retention");
        return (Sweeper(factory, settings), factory);
    }

    private static RetentionSweeper Sweeper(IDbContextFactory<AppDbContext> factory, Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new()).Build();
        var clock = new ManualClock(Now);
        return new RetentionSweeper(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RetentionSweeper>.Instance, configuration, clock);
    }

    private static QueuedAgentCommand Command(string name, int ageDays, bool processed, int? deliveredDaysAgo = null, int? expiresDaysAgo = null) => new()
    {
        Id = Guid.NewGuid(),
        ClientPcId = Guid.NewGuid(),
        Type = "FILE_CHECK",
        Payload = name,
        OrganizationId = "org-a",
        CreatedAt = Now.AddDays(-ageDays),
        IsProcessed = processed,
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

    private static AgentEvent Event(string message, int ageDays) =>
        new() { Id = Guid.NewGuid(), ClientPcId = Guid.NewGuid(), Source = "AgentLifecycle", Level = "Info", Message = message, Timestamp = Now.AddDays(-ageDays).UtcDateTime, OrganizationId = "org-a" };

    private static AuditLog Audit(string action, int ageDays) =>
        new() { Action = action, EntityType = "ClientPc", Timestamp = Now.AddDays(-ageDays), OrganizationId = "org-a" };

    [Fact]
    public async Task AgentEventsAndAuditRows_AreDeletedAfterTheirRetention()
    {
        var (sweeper, factory) = NewSweeper();
        Assert.Equal((365, 90), (sweeper.AuditRetentionDays, sweeper.AgentEventRetentionDays));
        await using (var db = factory.CreateDbContext())
        {
            db.AgentEvents.AddRange(Event("old", 91), Event("recent", 89));
            db.AuditLogs.AddRange(Audit("OLD", 366), Audit("RECENT", 364));
            await db.SaveChangesAsync();
        }

        var result = await sweeper.SweepAsync();

        Assert.Equal((1, 1), (result.AgentEvents, result.AuditRows));
        await using var check = factory.CreateDbContext();
        Assert.Equal("recent", (await check.AgentEvents.SingleAsync()).Message);
        Assert.Equal("RECENT", (await check.AuditLogs.SingleAsync()).Action);

        var configured = NewSweeper(new() { [RetentionSweeper.AuditRetentionConfigKey] = "3650", [RetentionSweeper.AgentEventRetentionConfigKey] = "30" }).Sweeper;
        Assert.Equal((3650, 30), (configured.AuditRetentionDays, configured.AgentEventRetentionDays));
    }

    private sealed class PostgresFactory(Npgsql.NpgsqlDataSource dataSource) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => ScratchPostgresDatabase.Context(dataSource);
    }

    [PostgresFact]
    public async Task AuditRows_AreAppendOnlyInPostgres_ExceptForTheRetentionSweep()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_audit_immutable");
        await using var dataSource = database.BackendDataSource();
        var factory = new PostgresFactory(dataSource);
        await using (var db = factory.CreateDbContext())
        {
            await ScratchPostgresDatabase.ExecuteDdlAsync(db.Database, Heimdall.Shared.Data.DatabaseObjects.AuditLogAppendOnlyTrigger.CreateSql);
            db.AuditLogs.AddRange(Audit("OLD", 400), Audit("RECENT", 10));
            await db.SaveChangesAsync();
        }

        // Application code cannot change or remove audit rows: UPDATE, DELETE and TRUNCATE are refused.
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.AuditLogs.SingleAsync(a => a.Action == "RECENT");
            row.Action = "TAMPERED";
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = factory.CreateDbContext())
        {
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.AuditLogs.ExecuteUpdateAsync(s => s.SetProperty(a => a.UserName, "x")));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.AuditLogs.ExecuteDeleteAsync());
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync("TRUNCATE backend.audit_logs"));
            // A transaction alone is not the mark.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.AuditLogs.ExecuteDeleteAsync());
        }

        var result = await Sweeper(factory).SweepAsync();

        Assert.Equal(1, result.AuditRows);
        await using var check = factory.CreateDbContext();
        Assert.Equal(new[] { "RECENT" }, await check.AuditLogs.Select(a => a.Action).ToArrayAsync());
        // The mark is transaction-local: after the sweep (on a pooled connection) deletes are refused again.
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => check.AuditLogs.ExecuteDeleteAsync());
    }
}
