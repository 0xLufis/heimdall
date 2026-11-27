using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Security review r9 S2: docker-compose.staging.yml published Postgres and Redis with default passwords, and the
/// committed .env.staging / compose defaults carried the staging BETTER_AUTH_SECRET, agent key and encryption key.
/// These tests read the deployment files as text: the staging and production stacks publish neither database nor
/// cache, take every secret from the environment without a default, and every secret value ever committed is on the
/// list the applications refuse to start with.
/// </summary>
public class DeploymentSecretsTests
{
    private static readonly string[] ReleaseComposeFiles = { "docker-compose.staging.yml", "docker-compose.prod.yml" };

    /// <summary>Variables that hold a secret or a password: never a compose default in staging or production.</summary>
    private static readonly string[] SecretVariables =
    {
        "POSTGRES_PASSWORD", "REDIS_PASSWORD", "BETTER_AUTH_SECRET", "HEIMDALL_ENCRYPTION_KEY", "HEIMDALL_AGENT_KEY",
        "HEIMDALL_MASTER_PRIVATE_KEY", "EF_ADMIN_PASSWORD", "DOTNET_BACKEND_PASSWORD", "NUXT_FRONTEND_PASSWORD", "DRIZZLE_ADMIN_PASSWORD"
    };

    private static string Read(string file) => File.ReadAllText(TestRepository.PathOf(file)).Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The lines of one top-level service of a compose file (two-space indentation, as the files are written).</summary>
    private static string Service(string compose, string name)
    {
        var match = Regex.Match(compose, $@"^  {Regex.Escape(name)}:\n((?:(?:    .*|\s*)\n)*)", RegexOptions.Multiline);
        Assert.True(match.Success, $"service '{name}' not found");
        return match.Groups[1].Value;
    }

    [Theory]
    [InlineData("docker-compose.staging.yml", "postgres")]
    [InlineData("docker-compose.staging.yml", "redis")]
    [InlineData("docker-compose.prod.yml", "postgres")]
    [InlineData("docker-compose.prod.yml", "redis")]
    public void TheDatabaseAndTheCache_AreNotPublished(string file, string service)
    {
        string block = Service(Read(file), service);
        Assert.DoesNotMatch(new Regex(@"^    ports:", RegexOptions.Multiline), block);
    }

    /// <summary>
    /// Settings the web server reads that the release compose files leave out on purpose: dev and test switches that
    /// must never be set in production, debug switches a release build ignores, and the bare AZURE_* aliases (the
    /// Azure SDKs read those names for their own credentials).
    /// </summary>
    private static readonly string[] FrontendVariablesNotPassed =
    {
        "HEIMDALL_ENABLE_DEV", "HEIMDALL_ENABLE_SIMULATION", "HEIMDALL_TERMINAL_DEV_BYPASS", "SIMULATOR_HOST",
        "HEIMDALL_ENABLE_DEBUG", "HEIMDALL_DEBUG", "TEST_DATABASE_URL", "VITEST",
        "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_TENANT_ID"
    };

    /// <summary>
    /// The frontend service gets a fixed variable list, so a setting that is only in .env never reaches the container
    /// (audit 2026-11: HEIMDALL_TRUSTED_PROXIES, the kiosk and SSO settings were missing). Every name the server code
    /// reads as <c>env.NAME</c> is passed, or deliberately left out above.
    /// </summary>
    [Theory]
    [InlineData("docker-compose.prod.yml")]
    [InlineData("docker-compose.staging.yml")]
    public void TheFrontendService_GetsEveryVariableTheWebServerReads(string file)
    {
        string web = TestRepository.PathOf("src", "frontend", "web");
        var sources = Directory.EnumerateFiles(Path.Combine(web, "server"), "*.ts", SearchOption.AllDirectories)
            .Append(Path.Combine(web, "nuxt.config.ts")).Append(Path.Combine(web, "studio.config.ts"));
        var read = sources.SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\benv\??\.([A-Z][A-Z0-9_]+)").Select(m => m.Groups[1].Value))
            .ToHashSet();
        Assert.Contains("HEIMDALL_TRUSTED_PROXIES", read);

        var passed = Regex.Matches(Service(Read(file), "frontend"), @"^      - ([A-Z][A-Z0-9_]*)=", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToHashSet();
        var missing = read.Except(passed).Except(FrontendVariablesNotPassed).Order().ToList();
        Assert.True(missing.Count == 0, $"{file}: the frontend service does not pass {string.Join(", ", missing)}");
        if (file == "docker-compose.prod.yml") Assert.Empty(passed.Intersect(FrontendVariablesNotPassed));
    }

    /// <summary>
    /// Audit 2026-11: with the web and backend HTTP ports published on every interface, a connection Docker relays
    /// arrives from the network gateway, the address a reverse proxy on the host is trusted under, and can forge
    /// X-Client-Cert / X-Forwarded-*. They default to loopback; only the broker ports stay on every interface.
    /// </summary>
    [Theory]
    [InlineData("docker-compose.prod.yml", "frontend", 1)]
    [InlineData("docker-compose.prod.yml", "backend", 1)]
    [InlineData("docker-compose.staging.yml", "frontend", 1)]
    [InlineData("docker-compose.staging.yml", "backend", 2)]
    public void TheHttpPorts_ArePublishedOnLoopbackByDefault(string file, string service, int httpPorts)
    {
        var published = Regex.Matches(Service(Read(file), service), @"^      - ""([^""]+)""", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        var http = published.Where(p => !p.EndsWith(":1883", StringComparison.Ordinal) && !p.EndsWith(":8883", StringComparison.Ordinal)).ToList();
        Assert.Equal(httpPorts, http.Count);
        string bind = service == "frontend" ? "${WEB_BIND:-127.0.0.1}:" : "${BACKEND_HTTP_BIND:-127.0.0.1}:";
        Assert.All(http, p => Assert.StartsWith(bind, p, StringComparison.Ordinal));
    }

    /// <summary>The dev database (public default role passwords) and the dev web app are not published on the network.</summary>
    [Theory]
    [InlineData("docker-compose.yml", "postgres", "127.0.0.1:")]
    [InlineData("infra/database/docker-compose.yml", "postgres", "127.0.0.1:")]
    [InlineData("docker-compose.yml", "frontend", "${WEB_BIND:-127.0.0.1}:")]
    public void TheDevDatabaseAndWebApp_BindToLoopback(string file, string service, string prefix)
    {
        var published = Regex.Matches(Service(Read(file), service), @"^      - ""([^""]+)""", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(published);
        Assert.All(published, p => Assert.StartsWith(prefix, p, StringComparison.Ordinal));
    }

    /// <summary>
    /// Audit 2026-11: the production web server connected as the superuser, staging's as dotnet_backend. Both use
    /// nuxt_frontend now, whose grants cover the auth schema only, and production creates the role on a new volume.
    /// </summary>
    [Theory]
    [InlineData("docker-compose.prod.yml")]
    [InlineData("docker-compose.staging.yml")]
    public void TheWebServer_ConnectsAsNuxtFrontend(string file)
    {
        string compose = Read(file);
        var urls = Regex.Matches(Service(compose, "frontend"), @"^      - DATABASE_URL=(.*)$", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.Single(urls);
        Assert.StartsWith("postgresql://nuxt_frontend:${NUXT_FRONTEND_PASSWORD:?", urls[0], StringComparison.Ordinal);
        string postgres = Service(compose, "postgres");
        Assert.Contains("NUXT_FRONTEND_PASSWORD: ${NUXT_FRONTEND_PASSWORD:?", postgres, StringComparison.Ordinal);
        if (file == "docker-compose.prod.yml")
            Assert.Contains("- ./infra/database/frontend-role.sh:/docker-entrypoint-initdb.d/10-frontend-role.sh:ro", postgres, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRoleScripts_GrantNuxtFrontendTheAuthSchemaOnly()
    {
        foreach (string script in new[] { "infra/database/init/01-init-roles.sh", "infra/database/frontend-role.sh" })
        {
            var grants = Read(script).Split('\n').Where(l => Regex.IsMatch(l, @"^\s*(GRANT|ALTER DEFAULT PRIVILEGES)\b") && l.Contains("nuxt_frontend", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(grants);
            Assert.All(grants, g => Assert.Matches(@"SCHEMA auth\b|ON DATABASE", g));
        }
        // A fixed database name failed the init script (and the container) for any POSTGRES_DB but the dev one.
        Assert.DoesNotContain("ON DATABASE heimdall_dev_db", Read("infra/database/init/01-init-roles.sh"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheOptInOperationsPorts_BindToLoopbackOnly()
    {
        string compose = Read("docker-compose.staging.db-ports.yml");
        var published = Regex.Matches(compose, @"^\s*-\s*""([^""]+)""", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, published.Count);
        Assert.All(published, p => Assert.StartsWith("127.0.0.1:", p, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("docker-compose.staging.yml")]
    [InlineData("docker-compose.prod.yml")]
    public void EverySecret_ComesFromTheEnvironment_WithoutADefault(string file)
    {
        string compose = Read(file);
        foreach (string variable in SecretVariables)
        {
            Assert.DoesNotMatch(new Regex($@"\$\{{{variable}:?-"), compose);   // ${VAR:-default} / ${VAR-default}
            foreach (Match use in Regex.Matches(compose, $@"\$\{{{variable}(?=[:}}])[^}}]*\}}"))
                Assert.StartsWith("${" + variable + ":?", use.Value, StringComparison.Ordinal);
        }
        // Application role passwords that infra/database/init/01-init-roles.sh used to default to.
        Assert.DoesNotContain("Password=migrate", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("your_backend_pw", compose, StringComparison.Ordinal);
        // JWT_SIGNING_KEY is read by nothing; its committed defaults are gone.
        Assert.DoesNotContain("JWT_SIGNING_KEY", compose, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCommittedStagingEnvironmentFile_HoldsNoSecretValues()
    {
        var values = Read(".env.staging").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && l.Contains('='))
            .Select(l => (Name: l[..l.IndexOf('=')], Value: l[(l.IndexOf('=') + 1)..]))
            .ToList();
        foreach (string variable in SecretVariables.Append("JWT_SIGNING_KEY"))
        {
            foreach (var (_, value) in values.Where(v => v.Name == variable)) Assert.Equal(string.Empty, value);
        }
        Assert.DoesNotContain(values, v => v.Value.Contains("heimdall_redis_dev_secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("HEIMDALL_AGENT_KEY")]
    [InlineData("HEIMDALL_ENCRYPTION_KEY")]
    public void EveryCommittedValue_IsOnThePublishedList(string variable)
    {
        var files = new[] { ".env.dev", ".env.example", ".env.staging", "docker-compose.yml", "docker-compose.staging.yml", "docker-compose.prod.yml", "packaging/agent/agent.env.example" };
        var list = variable == "HEIMDALL_AGENT_KEY" ? PublishedSecrets.AgentKeys : PublishedSecrets.EncryptionKeys;
        int found = 0;
        foreach (string file in files.Where(f => File.Exists(TestRepository.PathOf(f))))
        {
            foreach (Match m in Regex.Matches(Read(file), $@"^\s*-?\s*{variable}=(.*)$", RegexOptions.Multiline))
            {
                string value = m.Groups[1].Value.Trim();
                var defaulted = Regex.Match(value, $@"^\$\{{{variable}:?-(.*)\}}$");
                if (defaulted.Success) value = defaulted.Groups[1].Value;
                if (value.Length == 0 || value.StartsWith("${", StringComparison.Ordinal)) continue;
                found++;
                Assert.True(PublishedSecrets.IsPublished(list, value), $"{file}: {variable}={value} is committed but not in PublishedSecrets");
            }
        }
        Assert.True(found > 0);
    }

    [Theory]
    [InlineData("Production", "HEIMDALL_AGENT_KEY", "heimdall-staging-agent-auth-key-secure", true)]
    [InlineData("Staging", "HEIMDALL_AGENT_KEY", "heimdall-dev-agent-key", true)]
    [InlineData("Staging", "HEIMDALL_ENCRYPTION_KEY", "Heimdall_AES256_GCM_Staging_Key_2026_Secure32B!", true)]
    [InlineData("Production", "HEIMDALL_ENCRYPTION_KEY", " Heimdall_AES256_GCM_DevSecretKey_32B ", true)]
    [InlineData("Production", "HEIMDALL_AGENT_KEY", "a-fresh-key-nobody-has-seen-0123456789", false)]
    [InlineData("Development", "HEIMDALL_AGENT_KEY", "heimdall-dev-agent-key", false)]
    [InlineData("Test", "HEIMDALL_ENCRYPTION_KEY", "Heimdall_AES256_GCM_DevSecretKey_32B", false)]
    public void TheBackend_RefusesToStartWithAPublishedKey_OutsideDevelopmentAndTest(string environment, string variable, string value, bool refused)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [variable] = value }).Build();
        var host = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = environment };
        var error = Record.Exception(() => StartupSecurityPosture.EnsureNoPublishedSecrets(configuration, host));
        if (refused)
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Contains(variable, error!.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error);
        }
    }

    /// <summary>The committed dev database and Redis passwords are refused outside Development and Test (review r10 B-7).</summary>
    [Theory]
    [InlineData("Production", "ConnectionStrings:DefaultConnection", "Host=postgres;Port=5432;Database=heimdall_db;Username=ef_admin;Password=migrate", true)]
    [InlineData("Staging", "DATABASE_URL", "postgres://dotnet_backend:your_backend_pw@postgres:5432/heimdall_db", true)]
    [InlineData("Production", "ConnectionStrings:DefaultConnection", "Host=postgres;Username=postgres;Password=postgres_dev_password", true)]
    [InlineData("Production", "REDIS_CONNECTION_STRING", "redis:6379,password=heimdall_redis_dev_secret,abortConnect=false", true)]
    [InlineData("Production", "ConnectionStrings:DefaultConnection", "Host=postgres;Username=ef_admin;Password=Xk3-a-real-one", false)]
    [InlineData("Production", "REDIS_CONNECTION_STRING", "redis:6379,password=Xk3-a-real-one", false)]
    [InlineData("Development", "REDIS_CONNECTION_STRING", "redis:6379,password=heimdall_redis_dev_secret", false)]
    [InlineData("Test", "ConnectionStrings:DefaultConnection", "Host=localhost;Username=ef_admin;Password=migrate", false)]
    public void TheBackend_RefusesPublishedDatabaseAndRedisPasswords_OutsideDevelopmentAndTest(string environment, string key, string value, bool refused)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        var host = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = environment };
        var error = Record.Exception(() => StartupSecurityPosture.EnsureNoPublishedSecrets(configuration, host));
        if (refused) Assert.Contains(key, Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        else Assert.Null(error);
    }

    [Fact]
    public void EveryCommittedDatabaseAndRedisPassword_IsOnThePublishedList()
    {
        foreach (var file in new[] { ".env.dev", ".env.example", "docker-compose.yml" })
        {
            var text = Read(file);
            foreach (Match m in Regex.Matches(text, @"^\s*-?\s*(?:POSTGRES_PASSWORD|REDIS_PASSWORD)=(\S+)$", RegexOptions.Multiline))
                Assert.Contains(m.Groups[1].Value, PublishedSecrets.DatabasePasswords.Concat(PublishedSecrets.RedisPasswords));
            foreach (Match m in Regex.Matches(text, @"^\s*-?\s*(?:DATABASE_URL|ConnectionStrings__DefaultConnection)=(\S+)$", RegexOptions.Multiline))
            {
                var password = StartupSecurityPosture.DatabasePassword(m.Groups[1].Value);
                if (password is not null && !password.StartsWith("${", StringComparison.Ordinal)) Assert.Contains(password, PublishedSecrets.DatabasePasswords);
            }
            foreach (Match m in Regex.Matches(text, @"^\s*-?\s*REDIS_CONNECTION_STRING=(\S+)$", RegexOptions.Multiline))
            {
                var password = StartupSecurityPosture.RedisPassword(m.Groups[1].Value);
                if (password is not null && !password.StartsWith("${", StringComparison.Ordinal)) Assert.Contains(password, PublishedSecrets.RedisPasswords);
            }
        }
    }

    /// <summary>
    /// A release build (no HEIMDALL_DEV) refuses the Development environment, which would turn the secret refusals off
    /// (review r10 B-3); a dev build keeps it, and the Test environment stays open for the Release test run in CI.
    /// </summary>
    [Theory]
    [InlineData("Development", false, true)]
    [InlineData("Development", true, false)]
    [InlineData("Production", false, false)]
    [InlineData("Staging", false, false)]
    [InlineData("Test", false, false)]
    public void ReleaseBuild_RefusesTheDevelopmentEnvironment(string environment, bool devBuild, bool refused)
    {
        var host = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = environment };
        var error = Record.Exception(() => StartupSecurityPosture.EnsureEnvironmentMatchesBuild(host, devBuild));
        if (refused) Assert.Contains("Development", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        else Assert.Null(error);
    }

    /// <summary>
    /// The release backend reads no .env from its working directory (DotNetEnv overrides the real environment with it),
    /// checks the environment against the build before anything else, and the template is production-safe (review r10 B-3).
    /// </summary>
    [Fact]
    public void ReleaseBackend_LoadsNoDotEnv_AndTheTemplateIsNotDevelopment()
    {
        var program = Read("src/backend/Heimdall.Backend.Api/Program.cs");
        var load = program.IndexOf("Env.Load()", StringComparison.Ordinal);
        Assert.True(load >= 0, "Program.cs no longer calls Env.Load(); adjust this guard");
        var guard = program.LastIndexOf("#if HEIMDALL_DEV", load, StringComparison.Ordinal);
        Assert.True(guard >= 0 && program.IndexOf("#endif", guard, StringComparison.Ordinal) > load, "Env.Load() must sit under #if HEIMDALL_DEV");
        Assert.Equal(1, program.Split("Env.Load()").Length - 1);
        Assert.Contains("EnsureEnvironmentMatchesBuild(app.Environment, HeimdallBuild.DevFeatures)", program, StringComparison.Ordinal);

        var template = Read(".env.example");
        Assert.Contains("\nASPNETCORE_ENVIRONMENT=Production\n", template, StringComparison.Ordinal);
        Assert.Contains("\nHEIMDALL_ENABLE_DEV=false\n", template, StringComparison.Ordinal);
    }
}
