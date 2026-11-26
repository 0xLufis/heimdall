using System.Reflection;
using System.Security.Claims;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// User-defined telemetry metrics are kept per organisation in a system setting (review ssr-bff 4.1: they lived in the
/// web app's process memory and were lost on every restart).
/// </summary>
public class TelemetryUserMetricsTests
{
    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppDbContext(options));
    }

    private static TelemetryUserMetricsController Controller(IDbContextFactory<AppDbContext> factory, string? orgId) => new(factory, NullLogger<TelemetryUserMetricsController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    orgId == null ? [new Claim(ClaimTypes.Name, "eng")] : [new Claim(ClaimTypes.Name, "eng"), new Claim(TenantScopeMiddleware.OrgClaimType, orgId)], "test"))
            }
        }
    };

    private static TelemetryUserMetricDto Metric(string key) => new() { Key = key, Name = $"Metric {key}", Unit = "bar" };

    [Fact]
    public async Task Metrics_AreStoredPerOrganisation_AndSurviveANewController()
    {
        var factory = new Factory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        Assert.IsType<OkObjectResult>((await Controller(factory, "org-a").Put([Metric("hydraulic_pressure")], CancellationToken.None)).Result);

        var a = (await Controller(factory, "org-a").Get(CancellationToken.None)).Result as OkObjectResult;
        Assert.Equal(["hydraulic_pressure"], Assert.IsType<List<TelemetryUserMetricDto>>(a?.Value).Select(m => m.Key));
        var b = (await Controller(factory, "org-b").Get(CancellationToken.None)).Result as OkObjectResult;
        Assert.Empty(Assert.IsType<List<TelemetryUserMetricDto>>(b?.Value));
        var none = (await Controller(factory, null).Get(CancellationToken.None)).Result as OkObjectResult;
        Assert.Empty(Assert.IsType<List<TelemetryUserMetricDto>>(none?.Value));
    }

    [Fact]
    public async Task Put_RefusesInvalidLists_AndCallersWithoutOrganisation()
    {
        var factory = new Factory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Assert.IsType<BadRequestObjectResult>((await Controller(factory, null).Put([Metric("x")], CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await Controller(factory, "org-a").Put([Metric("Bad Key")], CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await Controller(factory, "org-a").Put([Metric("dup"), Metric("dup")], CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await Controller(factory, "org-a").Put([new TelemetryUserMetricDto { Key = "k", Name = "", Unit = "u" }], CancellationToken.None)).Result);
        var tooMany = Enumerable.Range(0, TelemetryUserMetricsController.MaxMetrics + 1).Select(i => Metric($"m_{i}")).ToList();
        Assert.IsType<BadRequestObjectResult>((await Controller(factory, "org-a").Put(tooMany, CancellationToken.None)).Result);
    }

    /// <summary>Every stored string is bounded and the request body capped (review r8 L3: a ~30 MB row served to the whole organisation).</summary>
    [Fact]
    public void Validate_BoundsEveryField()
    {
        Assert.Null(TelemetryUserMetricsController.Validate([new TelemetryUserMetricDto
        {
            Id = "custom-met-1732611111111", Key = "spindle_temp", Name = "Spindle temperature", Unit = "°C", Category = "Identity & Network",
            DataType = "Float", SourceType = "BeckhoffAds", PathOrSymbol = "GVL.fSpindleTemp"
        }]));

        TelemetryUserMetricDto With(Action<TelemetryUserMetricDto> change)
        {
            var m = Metric("spindle_temp");
            change(m);
            return m;
        }
        foreach (var bad in new[]
        {
            With(m => m.Category = new string('c', 10_000)),
            With(m => m.Category = ""),
            With(m => m.Category = "line\nbreak"),
            With(m => m.Id = new string('i', 65)),
            With(m => m.Id = "has space"),
            With(m => m.DataType = "Decimal"),
            With(m => m.DataType = new string('d', 10_000)),
            With(m => m.SourceType = new string('s', 33)),
            With(m => m.SourceType = "Opc Ua"),
            With(m => m.SourceType = null!),
            With(m => m.Name = "bell\u0007"),
            // "$" would let a trailing line break through; the patterns end with \z.
            With(m => m.Key = "spindle_temp\n"),
            With(m => m.Id = "custom-met-1\n"),
            With(m => m.SourceType = "BeckhoffAds\n"),
        })
        {
            Assert.NotNull(TelemetryUserMetricsController.Validate([bad]));
        }

        var limit = typeof(TelemetryUserMetricsController).GetMethod(nameof(TelemetryUserMetricsController.Put))!.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(limit);
    }

    /// <summary>
    /// <c>If-Match</c> with the <c>ETag</c> of the <c>GET</c>: a list built from a stale read is refused (412) instead of
    /// silently dropping the other editor's metric (the BFF's read-change-replace).
    /// </summary>
    [Fact]
    public async Task Put_WithAStaleIfMatch_IsRefused_AndKeepsTheOtherEditorsChange()
    {
        var factory = new Factory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        static TelemetryUserMetricsController WithIfMatch(TelemetryUserMetricsController c, string? etag)
        {
            if (etag != null) c.HttpContext.Request.Headers.IfMatch = etag;
            return c;
        }

        var first = Controller(factory, "org-a");
        await first.Get(CancellationToken.None);
        var emptyTag = first.Response.Headers.ETag.ToString();
        Assert.Equal(TelemetryUserMetricsController.ETagOf(null), emptyTag);

        // Two editors read the empty list; the first saves, the second's save from the same read is refused.
        Assert.IsType<OkObjectResult>((await WithIfMatch(Controller(factory, "org-a"), emptyTag).Put([Metric("a")], CancellationToken.None)).Result);
        var stale = (await WithIfMatch(Controller(factory, "org-a"), emptyTag).Put([Metric("b")], CancellationToken.None)).Result;
        Assert.Equal(412, Assert.IsType<ObjectResult>(stale).StatusCode);
        Assert.Equal(ErrorCode.ConcurrencyConflict, Assert.IsType<ApiError>(((ObjectResult)stale!).Value).Code);

        // Reloaded: the current tag lets the second editor add theirs; nothing is lost.
        var reload = Controller(factory, "org-a");
        await reload.Get(CancellationToken.None);
        var tag = reload.Response.Headers.ETag.ToString();
        Assert.IsType<OkObjectResult>((await WithIfMatch(Controller(factory, "org-a"), tag).Put([Metric("a"), Metric("b")], CancellationToken.None)).Result);
        var all = (await Controller(factory, "org-a").Get(CancellationToken.None)).Result as OkObjectResult;
        Assert.Equal(["a", "b"], Assert.IsType<List<TelemetryUserMetricDto>>(all?.Value).Select(m => m.Key));
        // Without If-Match the replace stays unconditional (callers that do not send it yet).
        Assert.IsType<OkObjectResult>((await Controller(factory, "org-a").Put([Metric("c")], CancellationToken.None)).Result);
    }

    [Fact]
    public void Reads_NeedASession_WritesEndpointConfigManagement()
    {
        Assert.Null(typeof(TelemetryUserMetricsController).GetMethod(nameof(TelemetryUserMetricsController.Get))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(AuthorizationPolicies.EndpointConfigManagement,
            typeof(TelemetryUserMetricsController).GetMethod(nameof(TelemetryUserMetricsController.Put))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }
}
