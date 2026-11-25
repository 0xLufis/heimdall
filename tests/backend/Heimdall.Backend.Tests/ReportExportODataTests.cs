using System.Text.Json.Nodes;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>The OData telemetry feed (Excel / Power BI) shows stored values only, never invented ones.</summary>
public class ReportExportODataTests
{
    [Fact]
    public async Task TelemetryFeed_HasTheStoredValues_AndNullWhereThereIsNoData()
    {
        var factory = TestSupport.NewFactory("odata-telemetry");
        var reportedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await using (var db = factory.CreateDbContext())
        {
            db.ClientPcs.Add(new ClientPc
            {
                Id = Guid.NewGuid(),
                Name = "PC-REPORTING",
                Hostname = "ipc-l1-01",
                IpAddress = "10.20.5.17",
                MacAddress = "02:00:00:00:27:01",
                LastOnline = reportedAt,
                ResourceAverages = new ResourceAverages { CpuUsageAverage = 12.34, RamUsageAverage = 56.78 }
            });
            db.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "PC-NEVER", MacAddress = "02:00:00:00:27:02" });
            await db.SaveChangesAsync();
        }

        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = TestSupport.PlatformAdmin() };
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
        var service = new ReportExportService(NullLogger<ReportExportService>.Instance, factory, new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });

        var feed = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(await service.GetODataTelemetryAsync()))!["value"]!.AsArray();
        var reporting = feed.Single(n => n!["ControllerName"]!.GetValue<string>() == "PC-REPORTING")!;
        Assert.Equal(12.3, reporting["CpuLoadPercent"]!.GetValue<double>());
        Assert.Equal(56.8, reporting["RamUsagePercent"]!.GetValue<double>());
        Assert.Null(reporting["CycleLatencyMs"]); // nothing measures it; it used to be derived from the id
        Assert.Equal("ONLINE", reporting["Status"]!.GetValue<string>());
        Assert.Equal(reportedAt.UtcDateTime, reporting["LastReportedUtc"]!.GetValue<DateTime>());

        var never = feed.Single(n => n!["ControllerName"]!.GetValue<string>() == "PC-NEVER")!;
        Assert.Null(never["CpuLoadPercent"]);
        Assert.Null(never["RamUsagePercent"]);
        Assert.Null(never["LastReportedUtc"]); // was "now"
        Assert.Null(never["Hostname"]);        // was "N/A"
        Assert.Null(never["IpAddress"]);
        Assert.Equal("OFFLINE", never["Status"]!.GetValue<string>());
    }
}
