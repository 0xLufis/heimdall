using System.Security.Claims;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Tests;

/// <summary>Shared builders for controller-level tests (in-memory database, signed-in callers).</summary>
internal static class TestSupport
{
    /// <summary>A factory over a fresh, uniquely named in-memory database.</summary>
    public static TestDbContextFactory NewFactory(string prefix = "test") =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"{prefix}_{Guid.NewGuid():N}").Options);

    /// <summary>An authenticated caller holding <paramref name="roles"/>, optionally with an active organization.</summary>
    public static ClaimsPrincipal Caller(string? organizationId, string userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Name, userId) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        if (organizationId != null) claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, organizationId));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    /// <summary>Puts <paramref name="user"/> on <paramref name="controller"/>'s request and returns the controller.</summary>
    public static T As<T>(this T controller, ClaimsPrincipal user) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return controller;
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
    };

    /// <summary>
    /// <paramref name="source"/> as the request body type <typeparamref name="T"/> would bind it from JSON (camelCase,
    /// unknown properties ignored), e.g. a ticket entity PUT back the way a client that read it sends it.
    /// </summary>
    public static T Body<T>(object source) =>
        System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(source, source.GetType(), WebJson), WebJson)!;

    /// <summary>A platform administrator (system_admin) without an active organization.</summary>
    public static ClaimsPrincipal PlatformAdmin(string userId = "u-platform") => Caller(null, userId, HeimdallRoles.SystemAdmin);

    /// <summary>
    /// The test-only plant dataset of the simulated Active Directory (five OUs of <c>factory.corp</c>), for
    /// <c>ActiveDirectoryController.PlantDatasetPaths</c>: the controller itself invents no OUs.
    /// </summary>
    public static IReadOnlyList<string> SimulatedDirectoryDataset { get; } =
        new[] { TestRepository.PathOf("tests", "fixtures", "active_directory", "simulated_directory.json") };
}

/// <summary>A <see cref="TimeProvider"/> whose clock only moves when the test advances it.</summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now;

    public ManualClock(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// A test against a real PostgreSQL server, skipped unless HEIMDALL_TEST_POSTGRES holds an administrative
/// connection string (allowed to create and drop a throwaway database).
/// </summary>
internal sealed class PostgresFactAttribute : Xunit.FactAttribute
{
    public const string EnvironmentVariable = "HEIMDALL_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable)))
        {
            Skip = $"Set {EnvironmentVariable} to run against PostgreSQL.";
        }
    }
}

/// <summary>A throwaway PostgreSQL database with the EF schema (EnsureCreated or the migrations), dropped on dispose.</summary>
internal sealed class ScratchPostgresDatabase : IAsyncDisposable
{
    private readonly string _admin;
    private readonly string _name;

    public string ConnectionString { get; }

    private ScratchPostgresDatabase(string admin, string name, string connectionString)
    {
        _admin = admin;
        _name = name;
        ConnectionString = connectionString;
    }

    /// <summary>
    /// Runs DDL whose identifiers (database and index names) cannot be SQL parameters. Callers pass identifiers
    /// generated in code (GUID suffixes, migration constants), never input.
    /// </summary>
    public static Task<int> ExecuteDdlAsync(Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade database, string ddl) =>
        database.ExecuteSqlRawAsync(ddl);

    public static AppDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().Options);

    /// <summary>
    /// A data source configured like the backend's (dynamic JSON, which the jsonb-mapped value objects such as
    /// <c>ClientPc.FreeDiskSpace</c> need); dispose it after the contexts made from it.
    /// </summary>
    public Npgsql.NpgsqlDataSource BackendDataSource() => new Npgsql.NpgsqlDataSourceBuilder(ConnectionString).EnableDynamicJson().Build();

    public static AppDbContext Context(Npgsql.NpgsqlDataSource dataSource) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(dataSource).UseSnakeCaseNamingConvention().Options);

    /// <summary>
    /// Better-Auth's tables as the BFF's Drizzle migrations create them (the EF model excludes them from its own
    /// schema), for tests whose code reads users, organisations or memberships.
    /// </summary>
    public async Task CreateAuthTablesAsync()
    {
        await using var db = Context(ConnectionString);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS auth."user" (id text PRIMARY KEY, name text NOT NULL, email text NOT NULL UNIQUE, role text, permissions text,
                banned boolean, created_at timestamp NOT NULL DEFAULT now());
            CREATE TABLE IF NOT EXISTS auth.organization (id text PRIMARY KEY, name text NOT NULL, slug text UNIQUE, created_at timestamp NOT NULL DEFAULT now());
            CREATE TABLE IF NOT EXISTS auth.member (id text PRIMARY KEY, organization_id text NOT NULL REFERENCES auth.organization(id) ON DELETE CASCADE,
                user_id text NOT NULL REFERENCES auth."user"(id) ON DELETE CASCADE, role text NOT NULL, created_at timestamp NOT NULL DEFAULT now());
            """);
    }

    /// <summary>
    /// Creates the database with the <c>backend</c> and <c>auth</c> schemas, then the EF schema: from the model
    /// (<c>EnsureCreated</c>, no hand-written triggers or trigram indexes) or, with <paramref name="applyMigrations"/>,
    /// by applying the migrations as <c>dotnet ef database update</c> does.
    /// </summary>
    public static async Task<ScratchPostgresDatabase> CreateAsync(string prefix, bool applyMigrations = false)
    {
        var admin = Environment.GetEnvironmentVariable(PostgresFactAttribute.EnvironmentVariable)!;
        var name = $"{prefix}_{Guid.NewGuid():N}";
        var target = new Npgsql.NpgsqlConnectionStringBuilder(admin) { Database = name, Pooling = false }.ConnectionString;
        await using (var adminDb = Context(admin))
        {
            await ExecuteDdlAsync(adminDb.Database, $"CREATE DATABASE {name}");
        }
        await using (var db = Context(target))
        {
            await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA backend; CREATE SCHEMA auth;");
            if (applyMigrations)
            {
                await db.Database.MigrateAsync();
            }
            else
            {
                await db.Database.EnsureCreatedAsync();
            }
        }
        return new ScratchPostgresDatabase(admin, name, target);
    }

    public async ValueTask DisposeAsync()
    {
        await using var adminDb = Context(_admin);
        await ExecuteDdlAsync(adminDb.Database, $"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");
    }
}
