using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Security.RateLimiting;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// CSRF / cross-site WebSocket hijacking protection (<see cref="CrossSiteRequestGuard"/>): unsafe requests the
/// browser authenticates by itself (session cookie, dev administrator) and hub requests must come from the backend's
/// own origin or an allowed one; explicit credentials are exempt.
/// </summary>
public class CrossSiteRequestGuardTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AllowedOrigin = "http://localhost:3000";
    private const string SessionToken = "tok-csrf-session";

    // A signed-in session's cookie (seeded below): the session cookie, not the dev administrator, authenticates it.
    private const string Cookie = BetterAuthHandler.SessionCookieName + "=" + SessionToken + ".c2lnbmF0dXJl";

    // A cookie no session matches: the handler falls back to the dev administrator (dev builds, the test host).
    private const string UnknownCookie = BetterAuthHandler.SessionCookieName + "=tok-unknown.c2lnbmF0dXJl";

    // An unsafe endpoint any caller of the test host reaches (unknown group: 404 once past the guard).
    private static string UnsafeUrl => $"/api/v1/MachineGroup/{Guid.NewGuid()}";

    private readonly WebApplicationFactory<Heimdall.Backend.Api.Program> _host;

    public CrossSiteRequestGuardTests(CustomWebApplicationFactory factory)
    {
        // The same allowed origin in dev and release builds (the Test environment's list differs between them).
        _host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<BrowserOrigins>();
            s.AddSingleton(new BrowserOrigins(new[] { AllowedOrigin }, isDevelopmentList: false));
        }));
    }

    private async Task EnsureSessionAsync()
    {
        var factory = _host.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        if (await db.AuthSessions.AnyAsync(s => s.Token == SessionToken)) return;
        db.AuthUsers.Add(new AuthUser { Id = "u-csrf", Name = "Csrf Admin", Email = "csrf@factory.test", Role = HeimdallRoles.SystemAdmin });
        db.AuthSessions.Add(new AuthSession { Id = "sess-csrf", Token = SessionToken, UserId = "u-csrf", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        await db.SaveChangesAsync();
    }

    private async Task<(HttpStatusCode Status, string? CodeName)> SendAsync(string method, string url, params (string Name, string Value)[] headers)
    {
        await EnsureSessionAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await _host.CreateClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        string? codeName = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("codeName", out var c)) codeName = c.GetString();
        }
        catch (JsonException)
        {
        }
        return (response.StatusCode, codeName);
    }

    private async Task AssertRefusedAsync(string method, string url, params (string, string)[] headers)
    {
        var (status, code) = await SendAsync(method, url, headers);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("CrossSiteRequestRejected", code);
    }

    private async Task AssertPassesAsync(string method, string url, params (string, string)[] headers)
    {
        var (status, code) = await SendAsync(method, url, headers);
        Assert.NotEqual("CrossSiteRequestRejected", code);
        Assert.NotEqual(HttpStatusCode.Forbidden, status);
    }

    // ------------------------------------------------------------------ session cookie

    [Fact]
    public async Task CookieRequest_FromTheSameOrigin_IsAccepted()
    {
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Sec-Fetch-Site", "same-origin"));
        // The test server's own origin (http://localhost), by Origin or by Referer.
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-site"));
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Referer", "http://localhost/dashboard/machine-groups"));
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", BetterAuthHandler.SecureSessionCookieName + "=" + SessionToken + ".s"), ("Origin", "HTTP://LOCALHOST:80"));
    }

    [Fact]
    public async Task CookieRequest_FromAnAllowedOrigin_IsAccepted()
    {
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Origin", AllowedOrigin), ("Sec-Fetch-Site", "same-site"));
        await AssertPassesAsync("POST", "/api/v1/MachineGroup", ("Cookie", Cookie), ("Referer", AllowedOrigin + "/dashboard"));
    }

    [Fact]
    public async Task CookieRequest_FromAnotherSite_IsRefused()
    {
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site"));
        // A sibling host of the same site: SameSite=Lax would send the cookie, the guard does not accept it.
        await AssertRefusedAsync("POST", "/api/v1/MachineGroup", ("Cookie", Cookie), ("Origin", "http://other.localhost"), ("Sec-Fetch-Site", "same-site"));
        await AssertRefusedAsync("PUT", UnsafeUrl, ("Cookie", Cookie), ("Referer", "https://evil.example/page"));
        await AssertRefusedAsync("PATCH", UnsafeUrl, ("Cookie", Cookie), ("Origin", "null"));
        // Another port of the same host is another origin.
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Origin", "http://localhost:4000"));
    }

    [Fact]
    public async Task CookieRequest_WithoutOriginHeaders_IsRefused()
    {
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie));
        // Sec-Fetch-Site: none (a request no page made) is not accepted by itself.
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Sec-Fetch-Site", "none"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Referer", "about:blank"));
    }

    [Fact]
    public async Task SafeMethods_AreNotGuarded()
    {
        foreach (var method in new[] { "GET", "HEAD", "OPTIONS" })
        {
            var (_, code) = await SendAsync(method, "/api/v1/MachineGroup", ("Cookie", Cookie), ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site"));
            Assert.NotEqual("CrossSiteRequestRejected", code);
        }
    }

    // ------------------------------------------------------------------ exempt credentials

    [Fact]
    public async Task ExplicitCredentials_AreExempt()
    {
        // The BFF's bearer token (a real session, no cookie): a page cannot send it cross-origin without a preflight.
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Authorization", "Bearer " + SessionToken), ("Origin", "https://evil.example"));
        // A database automation key is left to its own scheme on the endpoints that accept it.
        var (_, apiKey) = await SendAsync("POST", "/api/v1/automation/security-groups/sync", ("X-Api-Key", "hmd_auto_x"), ("Cookie", Cookie), ("Origin", "https://evil.example"));
        Assert.NotEqual("CrossSiteRequestRejected", apiKey);
    }

    [Fact]
    public async Task CredentialHeaders_DoNotExempt_ARequestTheCookieAuthenticated()
    {
        // The handler reads the cookie first: an added header does not change which credential the request runs on.
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Authorization", "x"), ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Authorization", "Bearer tok-unknown"), ("Origin", "https://evil.example"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("X-Api-Key", "garbage"), ("Origin", "https://evil.example"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("X-Extension-Key", "abc"));
        // The same request from the own origin still works.
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Authorization", "x"), ("Sec-Fetch-Site", "same-origin"));
    }

    [Fact]
    public async Task CredentialThatFallsBackToTheDevAdministrator_GetsTheDevAdministratorRule()
    {
        // DNS rebinding: a hostile page whose name now resolves to the backend is "same origin"; it adds a credential
        // that does not resolve, the handler runs the request as the dev administrator, so only an allowed origin counts.
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Authorization", "Bearer tok-unknown"), ("Origin", "https://evil.example"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Authorization", "x"), ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("X-Api-Key", "x"), ("Sec-Fetch-Site", "same-origin"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("X-Extension-Key", "x"), ("Sec-Fetch-Site", "same-origin"));
        // Its own forged cookie: same-origin is not enough either.
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", UnknownCookie), ("Sec-Fetch-Site", "same-origin"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Cookie", UnknownCookie), ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin"));
        // From an allowed origin (the dev web server) it still works, as without any credential.
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Authorization", "Bearer tok-unknown"), ("Origin", AllowedOrigin));
    }

    [Fact]
    public async Task MachineCallers_WithoutBrowserHeaders_AreExempt()
    {
        // Agent / BFF service key calls carry no cookie and no browser headers (here they also meet the test host's
        // anonymous administrator, which is guarded only for browser requests).
        var (_, agent) = await SendAsync("POST", "/api/v1/DiagnosticSnapshot/recipe-changed", ("X-Heimdall-Agent-Key", "k"));
        Assert.NotEqual("CrossSiteRequestRejected", agent);
        var (_, kiosk) = await SendAsync("POST", "/api/v1/terminal/tickets", ("X-Heimdall-Service-Key", "k"));
        Assert.NotEqual("CrossSiteRequestRejected", kiosk);
    }

    // ------------------------------------------------------------------ dev administrator (no credentials)

    [Fact]
    public async Task DevAdministrator_IsGuardedForBrowserRequests_AndOpenToTools()
    {
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Sec-Fetch-Site", "cross-site"));
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Origin", AllowedOrigin));
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Referer", AllowedOrigin + "/dashboard"));
        // DNS rebinding: the hostile page's name resolves to the backend, so the browser calls it "same origin" and
        // Origin equals Host. Without a credential that is not enough.
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Sec-Fetch-Site", "same-origin"));
        await AssertRefusedAsync("DELETE", UnsafeUrl, ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin"));
        // A real session cookie is bound to its host name, so the cookie rule keeps same-origin.
        await AssertPassesAsync("DELETE", UnsafeUrl, ("Cookie", Cookie), ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin"));
        // curl, tests, scripts: no browser headers at all.
        await AssertPassesAsync("DELETE", UnsafeUrl);
    }

    // ------------------------------------------------------------------ SignalR

    [Fact]
    public async Task HubNegotiate_FromTheWebApp_Works_AndFromAnotherSite_IsRefused()
    {
        const string negotiate = "/hubs/maintenance/negotiate?negotiateVersion=1";
        // Dev: the Nuxt page (allowed origin) calls the backend on another port.
        var (status, _) = await SendAsync("POST", negotiate, ("Cookie", Cookie), ("Origin", AllowedOrigin), ("Sec-Fetch-Site", "same-site"));
        Assert.Equal(HttpStatusCode.OK, status);
        // Production: same origin through the reverse proxy.
        (status, _) = await SendAsync("POST", negotiate, ("Cookie", Cookie), ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, status);
        await AssertRefusedAsync("POST", negotiate, ("Cookie", Cookie), ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site"));
        await AssertRefusedAsync("POST", negotiate, ("Cookie", Cookie));
    }

    [Fact]
    public async Task HubGet_FromAnotherSite_IsRefused_LikeAWebSocketHijack()
    {
        // The WebSocket upgrade, SSE and long polling are GETs that carry the cookie.
        await AssertRefusedAsync("GET", "/hubs/maintenance?id=abc", ("Cookie", Cookie), ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site"));
        await AssertRefusedAsync("GET", "/hubs/maintenance?id=abc", ("Origin", "https://evil.example"));
        await AssertRefusedAsync("GET", "/hubs/maintenance?id=abc", ("Cookie", Cookie), ("Sec-Fetch-Site", "cross-site"));
        // Same origin, an allowed origin, or a non-browser client (no browser headers): past the guard.
        await AssertPassesAsync("GET", "/hubs/maintenance?id=abc", ("Cookie", Cookie), ("Sec-Fetch-Site", "same-origin"));
        await AssertPassesAsync("GET", "/hubs/maintenance?id=abc", ("Cookie", Cookie), ("Origin", AllowedOrigin));
        var (_, code) = await SendAsync("GET", "/hubs/maintenance?id=abc", ("Cookie", Cookie));
        Assert.NotEqual("CrossSiteRequestRejected", code);
    }

    // ------------------------------------------------------------------ own origin behind a reverse proxy

    private static CrossSiteRequestGuard Guard(params string[] trustedProxies) =>
        new(_ => Task.CompletedTask, new BrowserOrigins(Array.Empty<string>(), false),
            new StaticOptions(new HeimdallRateLimitOptions { TrustedProxies = trustedProxies.ToList() }),
            NullLogger<CrossSiteRequestGuard>.Instance);

    private static HttpContext ProxiedPost(string peer, string origin)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Method = "POST";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("backend:5001");
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "heimdall.plant.corp";
        context.Request.Headers.Origin = origin;
        context.Request.Headers.Cookie = Cookie;
        return context;
    }

    [Fact]
    public void ForwardedProtoAndHost_AreBelieved_OnlyFromATrustedProxy()
    {
        var guard = Guard("172.30.241.1");
        var trusted = ProxiedPost("172.30.241.1", "https://heimdall.plant.corp");
        Assert.Equal("https://heimdall.plant.corp", guard.OwnOrigin(trusted));
        Assert.Null(guard.Decide(trusted, CrossSiteRequestGuard.AmbientCredential.SessionCookie, unsafeMethod: true));

        // Anyone else: the socket's view (scheme, Host); a forged X-Forwarded-Host does not make an origin "own".
        var untrusted = ProxiedPost("10.0.0.9", "https://heimdall.plant.corp");
        Assert.Equal("http://backend:5001", guard.OwnOrigin(untrusted));
        Assert.NotNull(guard.Decide(untrusted, CrossSiteRequestGuard.AmbientCredential.SessionCookie, unsafeMethod: true));
        Assert.NotNull(Guard().Decide(ProxiedPost("172.30.241.1", "https://heimdall.plant.corp"), CrossSiteRequestGuard.AmbientCredential.SessionCookie, unsafeMethod: true));

        // A chain: the right-most value is the one the nearest (trusted) proxy set.
        var chained = ProxiedPost("172.30.241.1", "https://heimdall.plant.corp");
        chained.Request.Headers["X-Forwarded-Host"] = "evil.example, heimdall.plant.corp";
        Assert.Equal("https://heimdall.plant.corp", guard.OwnOrigin(chained));
    }

    [Fact]
    public void Classify_FollowsTheCredentialTheRequestCarries()
    {
        static HttpRequest Request(Action<HttpRequest> setup)
        {
            var context = new DefaultHttpContext();
            setup(context.Request);
            return context.Request;
        }
        var devAdmin = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, RateLimitCaller.AnonymousDevelopmentAdministratorId) }, "BetterAuth"));
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, "BetterAuth"));

        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.SessionCookie, CrossSiteRequestGuard.Classify(Request(r => r.Headers.Cookie = Cookie), user));
        // The cookie authenticated the session (the handler reads it first); the added bearer does not exempt it.
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.SessionCookie, CrossSiteRequestGuard.Classify(Request(r => { r.Headers.Cookie = Cookie; r.Headers.Authorization = "Bearer t"; }), user));
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.None, CrossSiteRequestGuard.Classify(Request(r => r.Headers.Authorization = "Bearer t"), user));
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.DevAdministrator, CrossSiteRequestGuard.Classify(Request(_ => { }), devAdmin));
        // The dev administrator wins over whatever credential headers or cookies the request carries.
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.DevAdministrator, CrossSiteRequestGuard.Classify(Request(r => { r.Headers.Cookie = Cookie; r.Headers.Authorization = "x"; r.Headers["X-Api-Key"] = "k"; }), devAdmin));
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.None, CrossSiteRequestGuard.Classify(Request(_ => { }), new ClaimsPrincipal()));
        // Not authenticated by the default scheme: an explicit key is the endpoint scheme's business, a cookie stays guarded.
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.None, CrossSiteRequestGuard.Classify(Request(r => { r.Headers.Cookie = Cookie; r.Headers["X-Api-Key"] = "hmd_auto_x"; }), new ClaimsPrincipal()));
        Assert.Equal(CrossSiteRequestGuard.AmbientCredential.SessionCookie, CrossSiteRequestGuard.Classify(Request(r => r.Headers.Cookie = Cookie), new ClaimsPrincipal()));
        Assert.True(CrossSiteRequestGuard.IsUnsafe("POST") && CrossSiteRequestGuard.IsUnsafe("DELETE") && !CrossSiteRequestGuard.IsUnsafe("GET") && !CrossSiteRequestGuard.IsUnsafe("TRACE"));
    }

    private sealed class StaticOptions : IOptionsMonitor<HeimdallRateLimitOptions>
    {
        public StaticOptions(HeimdallRateLimitOptions value) => CurrentValue = value;
        public HeimdallRateLimitOptions CurrentValue { get; }
        public HeimdallRateLimitOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<HeimdallRateLimitOptions, string?> listener) => null;
    }
}
