using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Heimdall.Shared.Lua.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>A KPI / script test run is a dry run: reads see live data, writes are recorded and not applied.</summary>
public class LuaDryRunTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string KnownMachine = "11111111-1111-1111-1111-111111111111";
    private readonly CustomWebApplicationFactory _factory;

    public LuaDryRunTests(CustomWebApplicationFactory factory) => _factory = factory;

    private const string WritingScript = @"
local before = #tickets.list({})
local t = tickets.create({ title = 'dry', machine_id = '" + KnownMachine + @"', priority = 'High' })
local readBack = tickets.get(t.id)
local ok = machines.update_status('" + KnownMachine + @"', 'maintenance', 'kpi')
local missing = machines.update_status('00000000-0000-0000-0000-000000000000', 'maintenance', 'kpi')
machines.set_property('" + KnownMachine + @"', 'oee', 0.8)
telemetry.emit('" + KnownMachine + @"', 'oee', 0.8, {})
tickets.update_status(t.id, 'Resolved', 'done')
return { before = before, read_back = readBack ~= nil, ok = ok, missing = missing, dry = context_dry_run }";

    [Fact]
    public async Task Provider_RecordsWrites_LeavesTheInnerProviderUnchanged()
    {
        var inner = new InMemoryPlantDataProvider();
        var ticketsBefore = (await inner.ListTicketsAsync()).Count;
        var statusBefore = (await inner.GetMachineAsync(KnownMachine))!.Status;
        var dry = new DryRunLuaPlantDataProvider(inner);

        var result = await new LuaScriptEngine(dry).ExecuteAsync(WritingScript, new Dictionary<string, object?> { ["context_dry_run"] = true });

        Assert.True(result.Success, result.Error);
        var returned = Assert.IsType<Dictionary<string, object?>>(result.ReturnValue);
        Assert.Equal(true, returned["read_back"]);
        Assert.Equal(true, returned["ok"]);
        Assert.Equal(false, returned["missing"]);
        Assert.Equal(ticketsBefore, (await inner.ListTicketsAsync()).Count);
        Assert.Equal(statusBefore, (await inner.GetMachineAsync(KnownMachine))!.Status);
        Assert.Null(await inner.GetMachineCustomFieldAsync(KnownMachine, "oee"));
        Assert.Null(await inner.GetLatestTelemetryValueAsync(KnownMachine, "oee"));

        Assert.Equal(new[] { "tickets.create", "machines.update_status", "machines.update_status", "machines.set_property", "telemetry.emit", "tickets.update_status" },
            dry.RecordedWrites.Select(w => w.Operation));
        Assert.False(dry.RecordedWrites[2].WouldSucceed);
        Assert.True(dry.RecordedWrites[5].WouldSucceed);   // the ticket created in this run counts as existing
        Assert.Equal("maintenance", dry.RecordedWrites[1].Arguments["status"]);
    }

    [Fact]
    public async Task Provider_CapsTheRecordedWrites()
    {
        var dry = new DryRunLuaPlantDataProvider(new InMemoryPlantDataProvider());
        var result = await new LuaScriptEngine(dry).ExecuteAsync(
            $"for i = 1, {DryRunLuaPlantDataProvider.MaxRecordedWrites + 7} do telemetry.emit('{KnownMachine}', 'x', i, {{}}) end");
        Assert.True(result.Success, result.Error);
        Assert.Equal(DryRunLuaPlantDataProvider.MaxRecordedWrites, dry.RecordedWrites.Count);
        Assert.Equal(7, dry.DroppedWrites);
    }

    private async Task<Guid> SeedStationAsync()
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var station = new Machine { Id = Guid.NewGuid(), Name = "Dry press", CustomIdentifier = "DRY-" + Guid.NewGuid().ToString("N")[..6], Status = "active" };
        db.Machines.Add(station);
        await db.SaveChangesAsync();
        return station.Id;
    }

    private async Task<int> TicketCountAsync(Guid stationId)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.MaintenanceTickets.CountAsync(t => t.MachineId == stationId);
    }

    [Fact]
    public async Task ExecuteEndpoint_IsADryRunByDefault_AndRealOnlyWhenAskedFor()
    {
        var station = await SeedStationAsync();
        var client = _factory.CreateClient();
        var code = $"local t = tickets.create({{ title = 'from test run', machine_id = '{station}' }}) return t.id";

        var dry = await client.PostAsJsonAsync("/api/v1/lua/execute", new { code, context = new { context_test_mode = true } });
        Assert.Equal(HttpStatusCode.OK, dry.StatusCode);
        var body = await dry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("success").GetBoolean(), body.ToString());
        Assert.True(body.GetProperty("dryRun").GetBoolean());
        var write = body.GetProperty("recordedWrites")[0];
        Assert.Equal("tickets.create", write.GetProperty("operation").GetString());
        Assert.Equal(station.ToString(), write.GetProperty("target").GetString());
        Assert.Equal(0, await TicketCountAsync(station));

        var real = await client.PostAsJsonAsync("/api/v1/lua/execute", new { code, dryRun = false });
        var realBody = await real.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(realBody.GetProperty("success").GetBoolean(), realBody.ToString());
        Assert.False(realBody.GetProperty("dryRun").GetBoolean());
        Assert.Equal(0, realBody.GetProperty("recordedWrites").GetArrayLength());
        Assert.Equal(1, await TicketCountAsync(station));
    }

    [Fact]
    public async Task StoredScript_DryRun_DoesNotApplyWritesOrTouchTheRunStatus()
    {
        var station = await SeedStationAsync();
        var client = _factory.CreateClient();
        var created = await client.PostAsJsonAsync("/api/v1/lua/scripts", new
        {
            name = "kpi-" + Guid.NewGuid().ToString("N")[..6],
            code = $"machines.update_status('{station}', 'maintenance', 'kpi') return 1",
            isActive = false
        });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var run = await client.PostAsJsonAsync($"/api/v1/lua/scripts/{id}/run?dryRun=true", new Dictionary<string, object?>());
        var body = await run.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("dryRun").GetBoolean(), body.ToString());
        Assert.Equal("machines.update_status", body.GetProperty("recordedWrites")[0].GetProperty("operation").GetString());

        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.Equal("active", (await db.Machines.SingleAsync(m => m.Id == station)).Status);
        Assert.Null((await db.LuaScripts.SingleAsync(s => s.Id == id)).LastExecutedAt);
    }
}
