using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Station metrics bound to components (CAD nodes) and served as per-component live values.</summary>
public class ComponentTelemetryTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public ComponentTelemetryTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task Bindings_ServeLiveOrPersistedValuesPerComponent()
    {
        var stationId = Guid.NewGuid();
        var otherStationId = Guid.NewGuid();
        var spindle = new MachineComponent
        {
            Id = Guid.NewGuid(),
            MachineId = stationId,
            Name = "Spindle",
            FunctionalSlotIdentifier = "SPINDLE-01",
            EplanCadRefJson = "{\"CadHandle\":\"node-42\",\"DeviceTag\":\"=A1+M1\"}"
        };
        var foreign = new MachineComponent { Id = Guid.NewGuid(), MachineId = otherStationId, Name = "Other", FunctionalSlotIdentifier = "X" };
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.Machines.AddRange(new Machine { Id = stationId, Name = "Bound" }, new Machine { Id = otherStationId, Name = "Other" });
            db.MachineComponents.AddRange(spindle, foreign);
            db.StationTelemetryMinutes.Add(new StationTelemetryMinute
            {
                MachineId = stationId,
                Metric = "power_kw",
                BucketStart = DateTimeOffset.UtcNow.AddMinutes(-3),
                SampleCount = 1,
                Sum = 7.5,
                Min = 7.5,
                Max = 7.5,
                Last = 7.5,
                LastAt = DateTimeOffset.UtcNow.AddMinutes(-3)
            });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();
        var root = $"/api/v1/machine/{stationId}/component-telemetry";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(root + "/bindings",
            new { bindings = new[] { new { componentId = foreign.Id, metric = "power_kw" } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(root + "/bindings",
            new { bindings = new[] { new { componentId = spindle.Id, metric = "bad metric!" } } })).StatusCode);

        var put = await client.PutAsJsonAsync(root + "/bindings", new
        {
            bindings = new[]
            {
                new { componentId = spindle.Id, metric = "dp.main.spindle.fbearingtemp", label = "Bearing", unit = "C" },
                new { componentId = spindle.Id, metric = "power_kw", label = "Power", unit = "kW" }
            }
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(2, (await put.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());

        // A live sample arrives through the Lua telemetry buffer (as ingestion feeds it).
        await _factory.Services.GetRequiredService<ILuaAutomationService>().EvaluateTelemetryChangeAsync(stationId.ToString(), "dp.main.spindle.fbearingtemp", 58.25);

        var body = await client.GetFromJsonAsync<JsonElement>(root);
        var component = body.GetProperty("components").EnumerateArray().Single();
        Assert.Equal("node-42", component.GetProperty("cadHandle").GetString());
        Assert.Equal("=A1+M1", component.GetProperty("deviceTag").GetString());
        var values = component.GetProperty("values").EnumerateArray().ToDictionary(v => v.GetProperty("metric").GetString()!);
        Assert.Equal(58.25, values["dp.main.spindle.fbearingtemp"].GetProperty("value").GetDouble());
        Assert.Equal("live", values["dp.main.spindle.fbearingtemp"].GetProperty("source").GetString());
        Assert.Equal(7.5, values["power_kw"].GetProperty("value").GetDouble());
        Assert.Equal("history", values["power_kw"].GetProperty("source").GetString());

        // Replacing with an empty list clears them.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(root + "/bindings", new { bindings = Array.Empty<object>() })).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(root + "/bindings")).GetArrayLength());
    }

    [PostgresFact]
    public async Task HistoryFallback_TranslatesOnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_component_telemetry");
        var stationId = Guid.NewGuid();
        var componentId = Guid.NewGuid();
        await using (var db = ScratchPostgresDatabase.Context(database.ConnectionString))
        {
            db.Machines.Add(new Machine { Id = stationId, Name = "PG station" });
            db.MachineComponents.Add(new MachineComponent { Id = componentId, MachineId = stationId, Name = "Axis", FunctionalSlotIdentifier = "AX1" });
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            db.StationTelemetryMinutes.AddRange(Enumerable.Range(0, 3).Select(i => new StationTelemetryMinute
            {
                MachineId = stationId,
                Metric = "temperature_c",
                BucketStart = start.AddMinutes(i),
                SampleCount = 1,
                Sum = 20 + i,
                Min = 20 + i,
                Max = 20 + i,
                Last = 20 + i,
                LastAt = start.AddMinutes(i)
            }));
            db.ComponentTelemetryBindings.Add(new ComponentTelemetryBinding { MachineId = stationId, ComponentId = componentId, Metric = "temperature_c" });
            await db.SaveChangesAsync();
        }

        await using var context = ScratchPostgresDatabase.Context(database.ConnectionString);
        var result = await new Heimdall.Backend.Api.Controllers.V1.ComponentTelemetryController(context).Get(stationId, default);
        var dto = (Heimdall.Backend.Api.Dtos.StationComponentTelemetryDto)((Microsoft.AspNetCore.Mvc.OkObjectResult)result.Result!).Value!;
        var value = dto.Components.Single().Values.Single();
        Assert.Equal((22.0, "history"), (value.Value!.Value, value.Source));
    }
}
