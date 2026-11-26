namespace Heimdall.Backend.Api.Security;

using System;
using System.Linq;
using Heimdall.Contracts.Configuration;
using Heimdall.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// States at start-up which security-relevant secrets are missing and what the backend refuses
/// because of it, so an operator sees it in the first lines of the log instead of on the first failure.
/// </summary>
public static class StartupSecurityPosture
{
    /// <summary>
    /// Refuses to start outside Development and Test when <c>HEIMDALL_AGENT_KEY</c> or <c>HEIMDALL_ENCRYPTION_KEY</c> is a
    /// value committed to the repository (<see cref="PublishedSecrets"/>; security review r9 S2: the staging values were
    /// committed and git history keeps them), or when the database or Redis connection uses a committed development
    /// password (review r10 B-7).
    /// </summary>
    public static void EnsureNoPublishedSecrets(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.IsDevelopmentOrTest()) return;
        if (PublishedSecrets.IsPublished(PublishedSecrets.AgentKeys, configuration["HEIMDALL_AGENT_KEY"]))
            throw new InvalidOperationException("CRITICAL SECURITY CONFIGURATION ERROR: HEIMDALL_AGENT_KEY is a value published in the Heimdall repository. Generate a new one (openssl rand -hex 32) and give it to every agent.");
        if (PublishedSecrets.IsPublished(PublishedSecrets.EncryptionKeys, configuration["HEIMDALL_ENCRYPTION_KEY"]))
            throw new InvalidOperationException("CRITICAL SECURITY CONFIGURATION ERROR: HEIMDALL_ENCRYPTION_KEY is a value published in the Heimdall repository. Generate a new one and re-encrypt the stored secrets (docs/guide/PRODUCTION_AND_STAGING_GUIDE.md).");
        foreach (var key in DatabaseConnectionKeys)
        {
            if (PublishedSecrets.IsPublished(PublishedSecrets.DatabasePasswords, DatabasePassword(configuration[key])))
                throw new InvalidOperationException($"CRITICAL SECURITY CONFIGURATION ERROR: the database password in {key} is a development password published in the Heimdall repository. Set a new password for the database role (ALTER ROLE ... PASSWORD) and in the connection string.");
        }
        if (PublishedSecrets.IsPublished(PublishedSecrets.RedisPasswords, RedisPassword(configuration["REDIS_CONNECTION_STRING"])))
            throw new InvalidOperationException("CRITICAL SECURITY CONFIGURATION ERROR: the Redis password in REDIS_CONNECTION_STRING is a development password published in the Heimdall repository. Set a new requirepass (REDIS_PASSWORD) and use it in the connection string.");
    }

    /// <summary>Configuration keys that may hold the backend's PostgreSQL connection (Program.cs reads them in this order).</summary>
    private static readonly string[] DatabaseConnectionKeys = ["DATABASE_URL", "ConnectionStrings:DefaultConnection"];

    /// <summary>
    /// The password of a PostgreSQL connection string (<c>Password=...</c>) or URL (<c>postgres://user:pw@host/db</c>);
    /// null when there is none or it cannot be read.
    /// </summary>
    public static string? DatabasePassword(string? connection)
    {
        if (string.IsNullOrWhiteSpace(connection)) return null;
        var value = connection.Trim();
        if (value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
            var separator = uri.UserInfo.IndexOf(':', StringComparison.Ordinal);
            return separator < 0 ? null : Uri.UnescapeDataString(uri.UserInfo[(separator + 1)..]);
        }
        try
        {
            return new Npgsql.NpgsqlConnectionStringBuilder(value).Password;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The <c>password=</c> option of a StackExchange.Redis connection string; null when there is none.</summary>
    public static string? RedisPassword(string? connection)
    {
        if (string.IsNullOrWhiteSpace(connection)) return null;
        try
        {
            return StackExchange.Redis.ConfigurationOptions.Parse(connection, ignoreUnknown: true).Password;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Refuses to start a release build (no <c>HEIMDALL_DEV</c>, <see cref="HeimdallBuild.DevFeatures"/> false) in the
    /// Development environment (review r10 B-3). Development turns off the published-secret refusal, falls back to the
    /// published development encryption key, opens the broker without an agent key and accepts the unsigned Copia
    /// webhook; one stray <c>ASPNETCORE_ENVIRONMENT=Development</c> (a copied <c>.env.example</c>, an
    /// <c>EnvironmentFile</c> line) must not switch that on in a production installation. The build flag decides, as
    /// for the other dev features. The Test environment stays open: the test suite runs on Release builds in CI.
    /// </summary>
    public static void EnsureEnvironmentMatchesBuild(IHostEnvironment environment, bool devFeaturesCompiledIn)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!devFeaturesCompiledIn && environment.IsDevelopment())
            throw new InvalidOperationException("CRITICAL SECURITY CONFIGURATION ERROR: ASPNETCORE_ENVIRONMENT is Development, but this is a release build (no HEIMDALL_DEV). Development relaxes the secret checks and is for dev builds only: set ASPNETCORE_ENVIRONMENT=Production (or Staging), or build with -p:HeimdallDevFeatures=true for a dev-feature build.");
    }

    /// <summary>Logs the posture; resolves the command signer so its key status is logged too.</summary>
    public static void Log(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SecurityPosture");
        var environment = app.Environment;
        var configuration = app.Configuration;
        var flags = app.Services.GetRequiredService<BackendFeatureFlags>();
        bool permissive = environment.IsDevelopmentOrTest();

        if (flags.DevFeaturesNotInBuild)
        {
            logger.LogWarning("Dev features were requested ({Variable} or the Development environment) but this is a release build without them (HEIMDALL_DEV not compiled in; build with -p:HeimdallDevFeatures=true for a dev-feature build).", BackendFeatureFlags.EnableDevEnvVar);
        }

        if (flags.DebugFeaturesNotInBuild)
        {
            logger.LogWarning("Debug features were requested ({Variable} / {LegacyVariable}) but this is a release build without them (they share the dev features' HEIMDALL_DEV build flag; build with -p:HeimdallDevFeatures=true for a dev-feature build).", BackendFeatureFlags.EnableDebugEnvVar, BackendFeatureFlags.LegacyDebugEnvVar);
        }

        if (flags.DevFeaturesRefusedInProduction)
        {
            logger.LogWarning("Dev features were requested ({Variable}) but stay off in the Production environment.", BackendFeatureFlags.EnableDevEnvVar);
        }

        var modules = app.Services.GetRequiredService<PlatformModuleFlags>();
        var disabled = Enum.GetValues<PlatformModuleId>().Where(m => !modules.IsEnabled(m)).Select(PlatformModuleFlags.Name).ToList();
        if (disabled.Count > 0)
        {
            logger.LogInformation("Platform modules disabled: {Modules}. Their endpoints answer 503 ModuleDisabled; give the web app the same module variables.", string.Join(", ", disabled));
        }

        if (modules.Unrecognised.Count > 0)
        {
            logger.LogWarning("Ignored module settings (not a known preset, module or switch word; the BFF ignores them too): {Settings}.", string.Join("; ", modules.Unrecognised));
        }

        var origins = app.Services.GetRequiredService<BrowserOrigins>();
        if (!origins.IsDevelopmentList && origins.Origins.Count == 0 && !permissive)
        {
            logger.LogInformation("No ALLOWED_ORIGINS: browser requests with the session cookie to /api/v1 and /hubs are accepted from this server's own origin only, taken from X-Forwarded-Proto / X-Forwarded-Host of a proxy in RateLimiting:TrustedProxies (HEIMDALL_REVERSE_PROXY_ADDRESS) or else from the request. Behind a TLS proxy that is not listed they are refused (403 CrossSiteRequestRejected).");
        }

        if (string.IsNullOrEmpty(configuration["HEIMDALL_AGENT_KEY"]))
        {
            if (permissive)
                logger.LogWarning("HEIMDALL_AGENT_KEY is not set: agents connect and report without a key ({Environment} only).", environment.EnvironmentName);
            else
                logger.LogError("HEIMDALL_AGENT_KEY is not set: the embedded MQTT broker refuses every client and telemetry is rejected.");
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COPIA_WEBHOOK_SECRET")) && !permissive)
        {
            logger.LogWarning("COPIA_WEBHOOK_SECRET is not set: the Copia webhook answers 503.");
        }

        var serviceKey = configuration[BffServiceKey.EnvironmentVariable];
        if ((string.IsNullOrEmpty(serviceKey) || serviceKey.Length < BffServiceKey.MinLength) && !permissive)
        {
            logger.LogWarning("{Variable} is not set (or shorter than {Min} characters): kiosk workstation identity and terminal tickets answer 503.",
                BffServiceKey.EnvironmentVariable, BffServiceKey.MinLength);
        }

        if (!string.IsNullOrWhiteSpace(configuration[BetterAuthHandler.LegacyAutomationApiKeysConfigKey]))
        {
            logger.LogWarning("{Variable} is set but no longer supported: those keys are refused. Create scoped keys through api/v1/automation-api-keys and remove the variable.",
                BetterAuthHandler.LegacyAutomationApiKeysConfigKey);
        }

        // Constructing the signer logs whether HEIMDALL_MASTER_PRIVATE_KEY is configured.
        _ = app.Services.GetRequiredService<ICommandSigner>();
    }
}
