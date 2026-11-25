using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Security.RateLimiting;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Owner decision 2026-11-16: per-caller limits on the anonymous, credential and report endpoints, and per-reporter
/// limits on ingestion (HTTP reports and MQTT), configurable under <c>RateLimiting</c>. The shared test host has them
/// switched off; these tests switch them on with their own limits.
/// </summary>
public class RateLimitingTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AgentKey = "an-agent-key-of-the-test-fleet-0123456789";
    private const string ServiceKey = "a-bff-service-key-of-the-tests-0123456789";

    private readonly CustomWebApplicationFactory _factory;

    public RateLimitingTests(CustomWebApplicationFactory factory) => _factory = factory;

    /// <summary>A host with the limits on; every window is long, so a test never straddles one.</summary>
    private WebApplicationFactory<Heimdall.Backend.Api.Program> Host(Action<HeimdallRateLimitOptions> configure) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.Configure<HeimdallRateLimitOptions>(o =>
        {
            o.Enabled = true;
            o.Anonymous = new RateLimitWindow(1000, 600);
            o.Auth = new RateLimitWindow(1000, 600);
            o.Reports = new RateLimitWindow(1000, 600);
            configure(o);
        })));

    private static HttpRequestMessage CrashReport(string bodyMachine, string? agentKey = AgentKey, string? headerMachine = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/DiagnosticSnapshot/crash-telemetry")
        {
            Content = JsonContent.Create(new { hostname = "ipc", machineIdentifier = bodyMachine, exitCode = 1, reason = "test" })
        };
        if (agentKey != null) request.Headers.Add(AgentCredentials.HttpHeaderName, agentKey);
        if (headerMachine != null) request.Headers.Add(AgentCredentials.MachineIdentifierHeaderName, headerMachine);
        return request;
    }

    private static async Task AssertTooManyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var retryAfter = Assert.Single(response.Headers.GetValues("Retry-After"));
        Assert.InRange(int.Parse(retryAfter, System.Globalization.CultureInfo.InvariantCulture), 1, 600);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("RateLimited", body.RootElement.GetProperty("codeName").GetString());
    }

    // ------------------------------------------------------------------ HTTP policies

    [Fact]
    public async Task AnAnonymousEndpoint_Answers429WithRetryAfter_OnceTheCallerIsOverItsLimit()
    {
        using var host = Host(o => o.Anonymous = new RateLimitWindow(3, 600));
        using var client = host.CreateClient();
        for (var i = 0; i < 3; i++)
        {
            using var ok = await client.GetAsync("/api/v1/CertificateManagement/trust-bundle");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, ok.StatusCode);
        }
        using var limited = await client.GetAsync("/api/v1/CertificateManagement/trust-bundle");
        await AssertTooManyAsync(limited);

        // Endpoints without a policy are not limited, whatever the caller did elsewhere.
        using var unlimited = await client.GetAsync("/api/v1/alert-rules");
        Assert.NotEqual(HttpStatusCode.TooManyRequests, unlimited.StatusCode);
    }

    [Fact]
    public async Task TwoAgents_DoNotShareABucket_AndTheThrottledOneIsListedForOperators()
    {
        using var host = Host(o => o.Reports = new RateLimitWindow(3, 600));
        using var client = host.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            using var ok = await client.SendAsync(CrashReport($"body-{i}", headerMachine: "HW-A"));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, ok.StatusCode);
        }
        using (var limited = await client.SendAsync(CrashReport("body-x", headerMachine: "HW-A"))) await AssertTooManyAsync(limited);
        using (var other = await client.SendAsync(CrashReport("body-y", headerMachine: "HW-B"))) Assert.NotEqual(HttpStatusCode.TooManyRequests, other.StatusCode);
        using (var again = await client.SendAsync(CrashReport("body-z", headerMachine: "HW-A"))) await AssertTooManyAsync(again);

        using var listing = JsonDocument.Parse(await client.GetStringAsync("/api/v1/admin/rate-limits"));
        Assert.True(listing.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(3, listing.RootElement.GetProperty("limits").GetProperty("reports").GetProperty("permitLimit").GetInt32());
        var throttled = Assert.Single(listing.RootElement.GetProperty("throttled").EnumerateArray());
        Assert.Equal(("reports", "agent:HW-A", 2L),
            (throttled.GetProperty("scope").GetString(), throttled.GetProperty("reporter").GetString(), throttled.GetProperty("rejected").GetInt64()));
    }

    [Fact]
    public async Task AReporter_IsThrottledByTheIdentityInItsReport_WithoutAffectingOthers()
    {
        using var host = Host(o => o.Reporters.CrashReport = new RateLimitWindow(2, 600));
        using var client = host.CreateClient();
        // Crash reports are stored only for registered client PCs (review crash-report-attribution).
        await using (var seed = host.Services.CreateAsyncScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<Heimdall.Shared.Data.AppDbContext>();
            seedDb.ClientPcs.AddRange(
                new Heimdall.Shared.Entities.ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-loop", MacAddress = "00:00:00:00:10:01", MachineIdentifier = "HW-LOOP" },
                new Heimdall.Shared.Entities.ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-fine", MacAddress = "00:00:00:00:10:02", MachineIdentifier = "HW-FINE" });
            await seedDb.SaveChangesAsync();
        }

        // The same crash-looping machine, reported through changing connections (header identities).
        for (var i = 0; i < 2; i++)
        {
            using var ok = await client.SendAsync(CrashReport("HW-LOOP", headerMachine: $"conn-{i}"));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        using (var limited = await client.SendAsync(CrashReport("HW-LOOP", headerMachine: "conn-9"))) await AssertTooManyAsync(limited);
        using (var healthy = await client.SendAsync(CrashReport("HW-FINE", headerMachine: "conn-9"))) Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Heimdall.Shared.Data.AppDbContext>();
        Assert.Equal(2, db.AgentCrashReports.Count(r => r.MachineIdentifier == "HW-LOOP"));
        var monitor = host.Services.GetRequiredService<RateLimitMonitor>();
        Assert.Contains(monitor.Snapshot(), r => r is { Scope: ReporterCategories.CrashReport, Reporter: "HW-LOOP", Rejected: 1 });
    }

    [Fact]
    public async Task Configuration_OverridesTheDefaults_AndTheSharedTestHostIsNotLimited()
    {
        // The section binds over the documented defaults.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeimdallRateLimiting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Anonymous:PermitLimit"] = "7",
            ["RateLimiting:Anonymous:WindowSeconds"] = "30",
            ["RateLimiting:Reporters:Mqtt:PermitLimit"] = "5",
            ["RateLimiting:LogIntervalSeconds"] = "5",
            ["RateLimiting:TrustedProxies:0"] = "10.0.0.0/24"
        }).Build());
        await using (var provider = services.BuildServiceProvider())
        {
            var bound = provider.GetRequiredService<IOptions<HeimdallRateLimitOptions>>().Value;
            Assert.True(bound.Enabled);
            Assert.Equal((7, 30), (bound.Anonymous.PermitLimit, bound.Anonymous.WindowSeconds));
            Assert.Equal((60, 60), (bound.Auth.PermitLimit, bound.Auth.WindowSeconds));
            Assert.Equal((600, 60), (bound.Reports.PermitLimit, bound.Reports.WindowSeconds));
            Assert.Equal((5, 10), (bound.Reporters.Mqtt.PermitLimit, bound.Reporters.Mqtt.WindowSeconds));
            Assert.Equal((30, 60), (bound.Reporters.CrashReport.PermitLimit, bound.Reporters.CrashReport.WindowSeconds));
            Assert.Equal((120, 60), (bound.Reporters.RecipeChange.PermitLimit, bound.Reporters.RecipeChange.WindowSeconds));
            Assert.Equal((30, 60), (bound.Reporters.KioskTicket.PermitLimit, bound.Reporters.KioskTicket.WindowSeconds));
            Assert.Equal((60, 60), (bound.Reporters.MachineTicket.PermitLimit, bound.Reporters.MachineTicket.WindowSeconds));
            Assert.Equal(5, bound.LogIntervalSeconds);
            Assert.Equal(new[] { "10.0.0.0/24" }, bound.TrustedProxies);
        }

        // Through the host: a configured limit is the one enforced.
        using (var host = _factory.WithWebHostBuilder(builder =>
               {
                   builder.UseSetting("RateLimiting:Anonymous:PermitLimit", "1");
                   builder.UseSetting("RateLimiting:Anonymous:WindowSeconds", "600");
                   builder.ConfigureTestServices(s => s.Configure<HeimdallRateLimitOptions>(o => o.Enabled = true));
               }))
        using (var client = host.CreateClient())
        {
            using var first = await client.GetAsync("/api/v1/CertificateManagement/trust-bundle");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, first.StatusCode);
            using var second = await client.GetAsync("/api/v1/CertificateManagement/trust-bundle");
            await AssertTooManyAsync(second);
        }

        // The shared test host has the limits off (RateLimiting:Enabled = false): nothing is ever rejected.
        Assert.False(_factory.Services.GetRequiredService<IOptions<HeimdallRateLimitOptions>>().Value.Enabled);
        using var plain = _factory.CreateClient();
        for (var i = 0; i < 400; i++)
        {
            using var response = await plain.GetAsync("/api/v1/CertificateManagement/trust-bundle");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
    }

    // ------------------------------------------------------------------ who a request is counted against

    private static DefaultHttpContext Request(string environment, string? remote, Action<DefaultHttpContext>? shape = null, ClaimsPrincipal? user = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AgentCredentials.KeyEnvironmentVariable] = AgentKey,
            [BffServiceKey.EnvironmentVariable] = ServiceKey
        }).Build());
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = environment });
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        if (remote != null) http.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (user != null) http.User = user;
        shape?.Invoke(http);
        return http;
    }

    private static RateLimitCaller Caller(DefaultHttpContext http, HeimdallRateLimitOptions? options = null) =>
        RateLimitCaller.Identify(http, options ?? new HeimdallRateLimitOptions());

    [Fact]
    public void Callers_AreTheUser_ElseTheAgentOrKiosk_ElseTheAddress()
    {
        // Signed-in users: one bucket each, whatever address the BFF calls from.
        var alice = Caller(Request("Production", "10.0.0.5", user: TestSupport.Caller("org-a", "u-alice", HeimdallRoles.Engineer)));
        var bob = Caller(Request("Production", "10.0.0.5", user: TestSupport.Caller("org-a", "u-bob", HeimdallRoles.Engineer)));
        Assert.Equal((RateLimitCallerKind.User, "user:u-alice"), (alice.Kind, alice.Key));
        Assert.Equal("user:u-bob", bob.Key);
        // The anonymous development administrator is everybody without a session: counted by address.
        var dev = Caller(Request("Development", "10.0.0.7", user: TestSupport.Caller(null, RateLimitCaller.AnonymousDevelopmentAdministratorId, HeimdallRoles.SystemAdmin)));
        Assert.Equal((RateLimitCallerKind.Address, "ip:10.0.0.7"), (dev.Kind, dev.Key));

        // Agents: the device they name, believed only with the agent key; else their own address.
        var agentA = Caller(Request("Production", "192.168.1.20", h =>
        {
            h.Request.Headers[AgentCredentials.HttpHeaderName] = AgentKey;
            h.Request.Headers[AgentCredentials.MachineIdentifierHeaderName] = " HW-A ";
        }));
        Assert.Equal((RateLimitCallerKind.Agent, "agent:HW-A"), (agentA.Kind, agentA.Key));
        var agentNoName = Caller(Request("Production", "192.168.1.21", h => h.Request.Headers[AgentCredentials.HttpHeaderName] = AgentKey));
        Assert.Equal("agent-ip:192.168.1.21", agentNoName.Key);
        var forged = Caller(Request("Production", "203.0.113.9", h =>
        {
            h.Request.Headers[AgentCredentials.HttpHeaderName] = "not-the-key";
            h.Request.Headers[AgentCredentials.MachineIdentifierHeaderName] = "HW-A";
        }));
        Assert.Equal((RateLimitCallerKind.Address, "ip:203.0.113.9", true), (forged.Kind, forged.Key, forged.Anonymous));

        // The BFF with its service key: the kiosk it forwards; not limited when the request names none.
        var kioskByPc = Caller(Request("Production", "10.0.0.5", h =>
        {
            h.Request.Headers[BffServiceKey.HeaderName] = ServiceKey;
            h.Request.QueryString = new QueryString("?clientPcId=7b0c1c1e-4d0a-4a53-9a55-0d0c8f6f1a11");
        }));
        Assert.Equal((RateLimitCallerKind.Kiosk, "kiosk:pc:7b0c1c1e-4d0a-4a53-9a55-0d0c8f6f1a11"), (kioskByPc.Kind, kioskByPc.Key));
        RateLimitCaller KioskWithCertificate(string pem) => Caller(Request("Production", "10.0.0.5", h =>
        {
            h.Request.Headers[BffServiceKey.HeaderName] = ServiceKey;
            h.Request.Headers[RateLimitCaller.WorkstationCertificateHeader] = pem;
        }));
        Assert.StartsWith("kiosk:cert:", KioskWithCertificate("PEM-ONE").Key);
        Assert.Equal(KioskWithCertificate("PEM-ONE").Key, KioskWithCertificate("PEM-ONE").Key);
        Assert.NotEqual(KioskWithCertificate("PEM-ONE").Key, KioskWithCertificate("PEM-TWO").Key);
        var bff = Caller(Request("Production", "10.0.0.5", h => h.Request.Headers[BffServiceKey.HeaderName] = ServiceKey));
        Assert.Equal((RateLimitCallerKind.BffUnattributed, null), (bff.Kind, bff.Key));
        var wrongServiceKey = Caller(Request("Production", "10.0.0.5", h =>
        {
            h.Request.Headers[BffServiceKey.HeaderName] = "wrong";
            h.Request.QueryString = new QueryString("?clientPcId=7b0c1c1e-4d0a-4a53-9a55-0d0c8f6f1a11");
        }));
        Assert.Equal("ip:10.0.0.5", wrongServiceKey.Key);
    }

    [Fact]
    public void TheClientAddress_ComesFromForwardedHeadersOnlyBehindATrustedProxy()
    {
        static Action<DefaultHttpContext> Forwarded(string value) => h => h.Request.Headers["X-Forwarded-For"] = value;
        var trusting = new HeimdallRateLimitOptions { TrustedProxies = { "10.0.0.5", "10.0.1.0/24" } };

        // Not behind a trusted proxy: the header is the client's own claim and is ignored.
        Assert.Equal("ip:203.0.113.9", Caller(Request("Production", "203.0.113.9", Forwarded("1.2.3.4"))).Key);
        Assert.Equal("ip:203.0.113.9", Caller(Request("Production", "203.0.113.9", Forwarded("1.2.3.4")), trusting).Key);
        // Behind the BFF: its address is not everybody's bucket.
        Assert.Equal("ip:1.2.3.4", Caller(Request("Production", "10.0.0.5", Forwarded("1.2.3.4")), trusting).Key);
        Assert.Equal("ip:5.6.7.8", Caller(Request("Production", "10.0.0.5", Forwarded("5.6.7.8")), trusting).Key);
        // The right-most hop that is not a proxy counts; what a client prepends does not.
        Assert.Equal("ip:1.2.3.4", Caller(Request("Production", "10.0.0.5", Forwarded("9.9.9.9, 1.2.3.4, 10.0.1.7")), trusting).Key);
        // Nothing usable forwarded: the proxy's own address.
        Assert.Equal("ip:10.0.0.5", Caller(Request("Production", "10.0.0.5"), trusting).Key);
        Assert.Equal("ip:10.0.0.5", Caller(Request("Production", "10.0.0.5", Forwarded("garbage")), trusting).Key);
        // IPv4-mapped and IPv6 addresses.
        Assert.Equal("ip:1.2.3.4", Caller(Request("Production", "::ffff:10.0.0.5", Forwarded("1.2.3.4")), trusting).Key);
        Assert.Equal("ip:2001:db8:1:2::/64", Caller(Request("Production", "2001:db8:1:2:aaaa:bbbb:cccc:dddd")).Key);
        Assert.Equal("ip:unknown", Caller(Request("Production", null)).Key);
    }

    [Fact]
    public void BffRequestsThatNameNoKiosk_AreCountedByTheForwardedClientAddress_OnlyThroughATrustedProxy()
    {
        static Action<DefaultHttpContext> Bff(string? forwarded = null, Action<DefaultHttpContext>? more = null) => h =>
        {
            h.Request.Headers[BffServiceKey.HeaderName] = ServiceKey;
            if (forwarded != null) h.Request.Headers["X-Forwarded-For"] = forwarded;
            more?.Invoke(h);
        };
        var trusting = new HeimdallRateLimitOptions { TrustedProxies = { "10.0.0.5", "10.0.1.0/24" } };

        // 1. A kiosk the request names wins over the forwarded address (certificate, then clientPcId, then device).
        var certificate = Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10", h =>
        {
            h.Request.Headers[RateLimitCaller.WorkstationCertificateHeader] = "PEM-ONE";
            h.Request.QueryString = new QueryString("?clientPcId=7b0c1c1e-4d0a-4a53-9a55-0d0c8f6f1a11");
            h.Request.Headers[AgentCredentials.MachineIdentifierHeaderName] = "HW-K";
        })), trusting);
        Assert.Equal(RateLimitCallerKind.Kiosk, certificate.Kind);
        Assert.StartsWith("kiosk:cert:", certificate.Key);
        var byPc = Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10", h =>
        {
            h.Request.QueryString = new QueryString("?clientPcId=7b0c1c1e-4d0a-4a53-9a55-0d0c8f6f1a11");
            h.Request.Headers[AgentCredentials.MachineIdentifierHeaderName] = "HW-K";
        })), trusting);
        Assert.Equal("kiosk:pc:7b0c1c1e-4d0a-4a53-9a55-0d0c8f6f1a11", byPc.Key);
        var byDevice = Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10", h => h.Request.Headers[AgentCredentials.MachineIdentifierHeaderName] = "HW-K")), trusting);
        Assert.Equal("kiosk:device:HW-K", byDevice.Key);

        // 2. No kiosk named (pki/workstation-identity, kiosk tickets): the client address the BFF forwarded, the
        //    bucket that address has without the BFF, with the limits of an unidentified caller.
        var unnamed = Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10")), trusting);
        Assert.Equal((RateLimitCallerKind.Address, "ip:192.0.2.10", true), (unnamed.Kind, unnamed.Key, unnamed.Anonymous));
        Assert.Equal(unnamed.Key, Caller(Request("Production", "192.0.2.10")).Key);
        Assert.Equal("ip:192.0.2.11", Caller(Request("Production", "10.0.0.5", Bff("192.0.2.11")), trusting).Key);
        // What the client put in front and trusted hops behind it do not count.
        Assert.Equal("ip:192.0.2.10", Caller(Request("Production", "10.0.0.5", Bff("9.9.9.9, 192.0.2.10, 10.0.1.7")), trusting).Key);
        Assert.Equal("ip:2001:db8:1:2::/64", Caller(Request("Production", "10.0.0.5", Bff("2001:db8:1:2:aaaa:bbbb:cccc:dddd")), trusting).Key);

        // 3. No trusted forwarded address: not limited here, as before (never the BFF's own address as one bucket).
        static void Exempt(RateLimitCaller caller) => Assert.Equal((RateLimitCallerKind.BffUnattributed, null), (caller.Kind, caller.Key));
        Exempt(Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10"))));                              // no proxy trusted
        Exempt(Caller(Request("Production", "10.0.0.9", Bff("192.0.2.10")), trusting));                    // the BFF is not listed
        Exempt(Caller(Request("Production", "10.0.0.5", Bff()), trusting));                                // nothing forwarded
        Exempt(Caller(Request("Production", "10.0.0.5", Bff("10.0.1.7")), trusting));                      // only proxies forwarded
        Exempt(Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10, garbage")), trusting));           // malformed right-most entry
        Exempt(Caller(Request("Production", null, Bff("192.0.2.10")), trusting));                          // no socket address
        // An empty entry (an unset compose variable) trusts nobody.
        Exempt(Caller(Request("Production", "10.0.0.5", Bff("192.0.2.10")), new HeimdallRateLimitOptions { TrustedProxies = { "" } }));

        // The forwarded address is believed only with the service key: a wrong key is the socket address (a proxy's, if it is one).
        var wrongKey = Caller(Request("Production", "203.0.113.9", h =>
        {
            h.Request.Headers[BffServiceKey.HeaderName] = "wrong";
            h.Request.Headers["X-Forwarded-For"] = "192.0.2.10";
        }), trusting);
        Assert.Equal("ip:203.0.113.9", wrongKey.Key);

        // The partition of the policies: one window per forwarded address; exempt without one.
        var options = Options.Create(trusting);
        static string? PartitionKey(DefaultHttpContext http, IOptions<HeimdallRateLimitOptions> options)
        {
            var services = new ServiceCollection();
            services.AddSingleton(http.RequestServices.GetRequiredService<IConfiguration>());
            services.AddSingleton(http.RequestServices.GetRequiredService<IHostEnvironment>());
            services.AddSingleton(options);
            http.RequestServices = services.BuildServiceProvider();
            return RateLimitingSetup.Partition(http, RateLimitPolicies.Auth).PartitionKey;
        }
        Assert.Equal("ip:192.0.2.10", PartitionKey(Request("Production", "10.0.0.5", Bff("192.0.2.10")), options));
        Assert.Equal("bff", PartitionKey(Request("Production", "10.0.0.5", Bff()), options));
    }

    [Fact]
    public async Task KioskStationLookups_ThatAreRefused_AreCountedPerForwardedAddress_WhateverWorkstationIsClaimed()
    {
        var factory = TestSupport.NewFactory("kiosk-station-miss");
        var pc = new Heimdall.Shared.Entities.ClientPc { Id = Guid.NewGuid(), Name = "kiosk", Hostname = "kiosk-1", MacAddress = "02:00:00:00:00:41", MachineIdentifier = "HMD-K-1" };
        var station = new Heimdall.Shared.Entities.Machine { Id = Guid.NewGuid(), Name = "ST-1", CustomIdentifier = "st-1" };
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(pc);
            seed.Machines.Add(station);
            seed.StationControllers.Add(new Heimdall.Shared.Entities.StationController { MachineId = station.Id, ClientPcId = pc.Id });
            await seed.SaveChangesAsync();
        }
        var options = Options.Create(new HeimdallRateLimitOptions
        {
            TrustedProxies = { "10.0.0.5" },
            Reporters = { KioskStationMiss = new RateLimitWindow(3, 600) }
        });
        using var monitor = new RateLimitMonitor(NullLogger<RateLimitMonitor>.Instance, options);
        using var throttle = new ReporterThrottle(options, monitor);
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton(throttle);
        await using var provider = services.BuildServiceProvider();
        var pki = new Heimdall.Backend.Api.Services.Pki.PkiService(factory, NullLogger<Heimdall.Backend.Api.Services.Pki.PkiService>.Instance);

        async Task<int> LookupAsync(string? forwardedClient, string key, Guid workstation)
        {
            await using var db = factory.CreateDbContext();
            var http = new DefaultHttpContext { RequestServices = provider };
            http.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
            if (forwardedClient != null) http.Request.Headers["X-Forwarded-For"] = forwardedClient;
            var controller = new Heimdall.Backend.Api.Controllers.V1.TerminalStationController(db, pki)
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
            };
            var answer = await controller.Get(key, workstation, null, default);
            return answer.Result is Microsoft.AspNetCore.Mvc.ObjectResult refused ? refused.StatusCode ?? 200 : 200;
        }

        // Three refusals from one address: a station that is not bound, then unknown workstations (a new claimed id each time).
        Assert.Equal(403, await LookupAsync("192.0.2.10", "st-other", pc.Id));
        Assert.Equal(401, await LookupAsync("192.0.2.10", "st-1", Guid.NewGuid()));
        Assert.Equal(401, await LookupAsync("192.0.2.10", "st-2", Guid.NewGuid()));
        // Over the limit: the address learns nothing more, whatever it claims or asks for.
        Assert.Equal(429, await LookupAsync("192.0.2.10", "st-3", Guid.NewGuid()));
        Assert.Equal(429, await LookupAsync("192.0.2.10", "st-other", pc.Id));
        // A lookup that is answered is not a miss and still works; another address has its own count.
        Assert.Equal(200, await LookupAsync("192.0.2.10", "st-1", pc.Id));
        Assert.Equal(403, await LookupAsync("192.0.2.11", "st-other", pc.Id));
        // Without a forwarded client address misses are not pooled on the BFF: the refusal itself, however many.
        for (var i = 0; i < 6; i++) Assert.Equal(403, await LookupAsync(null, "st-other", pc.Id));

        var listed = Assert.Single(monitor.Snapshot());
        Assert.Equal((ReporterCategories.KioskStationMiss, "192.0.2.10", 2L), (listed.Scope, listed.Reporter, listed.Rejected));
    }

    [Fact]
    public async Task WorkstationIdentity_IsLimitedPerKiosk_NotPerSharedAddress_AndRefusalsPerAddress()
    {
        var factory = TestSupport.NewFactory("kiosk-identity");
        var kiosks = Enumerable.Range(1, 4).Select(i => new Heimdall.Shared.Entities.ClientPc
        {
            Id = Guid.NewGuid(),
            Name = $"kiosk-{i}",
            Hostname = $"kiosk-{i}",
            MacAddress = $"02:00:00:00:00:5{i}",
            MachineIdentifier = $"HMD-KI-{i}"
        }).ToList();
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.AddRange(kiosks);
            await seed.SaveChangesAsync();
        }
        var options = Options.Create(new HeimdallRateLimitOptions
        {
            TrustedProxies = { "10.0.0.5" },
            Auth = new RateLimitWindow(2, 600),
            WorkstationIdentity = new RateLimitWindow(1000, 600),
            Reporters = { KioskIdentity = new RateLimitWindow(2, 600), KioskStationMiss = new RateLimitWindow(2, 600) }
        });
        using var monitor = new RateLimitMonitor(NullLogger<RateLimitMonitor>.Instance, options);
        using var throttle = new ReporterThrottle(options, monitor);
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton(throttle);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [BffServiceKey.EnvironmentVariable] = ServiceKey }).Build());
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = "Production" });
        await using var provider = services.BuildServiceProvider();
        var pki = new Heimdall.Backend.Api.Services.Pki.PkiService(factory, NullLogger<Heimdall.Backend.Api.Services.Pki.PkiService>.Instance);

        DefaultHttpContext Http(string forwardedClient, bool serviceKey = true)
        {
            var http = new DefaultHttpContext { RequestServices = provider };
            http.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
            http.Request.Headers["X-Forwarded-For"] = forwardedClient;
            if (serviceKey) http.Request.Headers[BffServiceKey.HeaderName] = ServiceKey;
            return http;
        }
        async Task<int> IdentifyAsync(Guid clientPcId, string forwardedClient = "192.0.2.10")
        {
            var controller = new Heimdall.Backend.Api.Controllers.V1.PkiWorkstationController(pki)
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = Http(forwardedClient) }
            };
            var answer = await controller.ResolveWorkstation(new Heimdall.Backend.Api.Dtos.WorkstationIdentityRequest { ClientPcId = clientPcId });
            return answer is Microsoft.AspNetCore.Mvc.ObjectResult result ? result.StatusCode ?? 200 : 200;
        }

        // Kiosks behind one NAT address each have their own budget: the shared address is not one bucket of the Auth size.
        foreach (var kiosk in kiosks)
        {
            Assert.Equal(200, await IdentifyAsync(kiosk.Id));
            Assert.Equal(200, await IdentifyAsync(kiosk.Id));
        }
        // One kiosk past its own budget is limited, the others are not.
        Assert.Equal(429, await IdentifyAsync(kiosks[0].Id));
        // Unknown workstations from one address: refusals are counted per address, whatever id is claimed.
        Assert.Equal(200, await IdentifyAsync(Guid.NewGuid()));
        Assert.Equal(200, await IdentifyAsync(Guid.NewGuid()));
        Assert.Equal(429, await IdentifyAsync(Guid.NewGuid()));
        Assert.Equal(200, await IdentifyAsync(Guid.NewGuid(), "192.0.2.11"));

        // The HTTP policy: the BFF's relayed calls per forwarded address get the workstation-identity window, anyone else Auth.
        static int Permits(DefaultHttpContext http)
        {
            var partition = RateLimitingSetup.Partition(http, RateLimitPolicies.WorkstationIdentity);
            using var limiter = partition.Factory(partition.PartitionKey);
            var granted = 0;
            for (var i = 0; i < 10; i++)
            {
                using var lease = limiter.AttemptAcquire();
                if (lease.IsAcquired) granted++;
            }
            return granted;
        }
        Assert.Equal(10, Permits(Http("192.0.2.10")));
        Assert.Equal(2, Permits(Http("192.0.2.10", serviceKey: false)));
    }

    // ------------------------------------------------------------------ reporters

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
        }
    }

    [Fact]
    public void AFloodingReporter_IsCutOff_CountedAndLoggedOncePerInterval_OthersAreNot()
    {
        var options = Options.Create(new HeimdallRateLimitOptions { LogIntervalSeconds = 60, Reporters = { Mqtt = new RateLimitWindow(5, 600) } });
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var logger = new RecordingLogger<RateLimitMonitor>();
        using var monitor = new RateLimitMonitor(logger, options, clock);
        using var throttle = new ReporterThrottle(options, monitor);

        var admitted = Enumerable.Range(0, 105).Count(n => throttle.TryAcquire(ReporterCategories.Mqtt, "HW-FLOOD", out TimeSpan _));
        Assert.Equal(5, admitted);
        Assert.False(throttle.TryAcquire(ReporterCategories.Mqtt, "HW-FLOOD", out var retryAfter));
        Assert.InRange(retryAfter, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(600));
        // Another device, and the same name in another category, have their own budget.
        Assert.True(throttle.TryAcquire(ReporterCategories.Mqtt, "HW-QUIET", out _));
        Assert.True(throttle.TryAcquire(ReporterCategories.CrashReport, "HW-FLOOD", out _));

        Assert.Equal(101, monitor.Total(ReporterCategories.Mqtt));
        var listed = Assert.Single(monitor.Snapshot());
        Assert.Equal((ReporterCategories.Mqtt, "HW-FLOOD", 101L), (listed.Scope, listed.Reporter, listed.Rejected));

        // 101 rejections, one log line; after the interval one summary, not one line per message.
        Assert.Single(logger.Lines);
        Assert.Contains("HW-FLOOD", logger.Lines[0]);
        clock.Advance(TimeSpan.FromSeconds(61));
        for (var i = 0; i < 50; i++) throttle.TryAcquire(ReporterCategories.Mqtt, "HW-FLOOD", out _);
        Assert.Equal(2, logger.Lines.Count);
        Assert.Contains("still throttled", logger.Lines[1]);

        // Quiet for longer than the retention: no longer listed.
        clock.Advance(RateLimitMonitor.Retention + TimeSpan.FromSeconds(1));
        Assert.Empty(monitor.Snapshot());

        // Switched off: nothing is limited.
        var off = Options.Create(new HeimdallRateLimitOptions { Enabled = false, Reporters = { Mqtt = new RateLimitWindow(1, 600) } });
        using var offThrottle = new ReporterThrottle(off, monitor);
        Assert.All(Enumerable.Range(0, 50), n => Assert.True(offThrottle.TryAcquire(ReporterCategories.Mqtt, "HW-FLOOD", out TimeSpan _)));
    }

    [Fact]
    public void MqttIngestion_DropsMessagesOfADeviceOverItsLimit_AndKeepsTheSimulatorsRate()
    {
        MqttIngestionHostedService Service(ReporterThrottle? throttle)
        {
            var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance, Options.Create(new MqttOptions { EmbeddedBrokerEnabled = false }),
                new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Test" });
            return new MqttIngestionHostedService(NullLogger<MqttIngestionHostedService>.Instance, broker,
                new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), Options.Create(new MqttOptions()),
                new ConfigurationBuilder().Build(), throttle);
        }

        var tight = Options.Create(new HeimdallRateLimitOptions { Reporters = { Mqtt = new RateLimitWindow(10, 600) } });
        using var monitor = new RateLimitMonitor(NullLogger<RateLimitMonitor>.Instance, tight);
        using var throttle = new ReporterThrottle(tight, monitor);
        using var limited = Service(throttle);
        Assert.Equal(10, Enumerable.Range(0, 500).Count(_ => limited.AdmitMessage("HW-FLOOD")));
        Assert.True(limited.AdmitMessage("HW-OTHER"));
        Assert.Equal(490, monitor.Total(ReporterCategories.Mqtt));

        // The defaults: the fleet simulator publishes about 29 messages a second for the whole enterprise dataset.
        // Even if one device sent all of them for a full window, nothing is dropped.
        var defaults = Options.Create(new HeimdallRateLimitOptions());
        using var defaultMonitor = new RateLimitMonitor(NullLogger<RateLimitMonitor>.Instance, defaults);
        using var defaultThrottle = new ReporterThrottle(defaults, defaultMonitor);
        using var unhindered = Service(defaultThrottle);
        var window = defaults.Value.Reporters.Mqtt.WindowSeconds;
        Assert.All(Enumerable.Range(0, 29 * window), _ => Assert.True(unhindered.AdmitMessage("SIM-ALL-IN-ONE")));
        Assert.Equal(0, defaultMonitor.Total(ReporterCategories.Mqtt));

        // Without a throttle (hosts built by hand) nothing is limited.
        using var bare = Service(null);
        Assert.True(bare.AdmitMessage("anything"));
    }
}
