using System.Reflection;
using System.Security.Claims;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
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

    [Fact]
    public void Reads_NeedASession_WritesEndpointConfigManagement()
    {
        Assert.Null(typeof(TelemetryUserMetricsController).GetMethod(nameof(TelemetryUserMetricsController.Get))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(AuthorizationPolicies.EndpointConfigManagement,
            typeof(TelemetryUserMetricsController).GetMethod(nameof(TelemetryUserMetricsController.Put))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }
}
