using System.Net;
using System.Net.Http.Json;
using Heimdall.Backend.Api.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Heimdall.Backend.Api.Dtos;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Kiosk terminals raise tickets through the BFF (service key), only for stations bound to the
/// workstation; the workstation-identity lookup is restricted to the BFF as well.
/// </summary>
public class TerminalTicketTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string ServiceKey = "bff-service-key-0123456789abcdef0123456789";
    private readonly CustomWebApplicationFactory _factory;

    public TerminalTicketTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData(null, null, true, 200)]
    [InlineData(null, null, false, 503)]
    [InlineData("short", "short", false, 503)]
    [InlineData(ServiceKey, ServiceKey, false, 200)]
    [InlineData(ServiceKey, "wrong", true, 401)]
    [InlineData(ServiceKey, null, false, 401)]
    public void Decide_FailsClosedOutsideDevelopment(string? configured, string? presented, bool development, int expected) =>
        Assert.Equal(expected, BffServiceKey.Decide(configured, presented, development));

    private async Task<(Guid PcId, Guid Bound, Guid Foreign)> SeedAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "KIOSK-" + Guid.NewGuid().ToString("N")[..6], MacAddress = "02:00:00:00:00:" + Random.Shared.Next(10, 99), MachineIdentifier = Guid.NewGuid().ToString() };
        var bound = new Machine { Id = Guid.NewGuid(), Name = "Press", CustomIdentifier = "OP-" + Guid.NewGuid().ToString("N")[..4], OrganizationId = "org-k" };
        var foreign = new Machine { Id = Guid.NewGuid(), Name = "Other", OrganizationId = "org-k" };
        db.ClientPcs.Add(pc);
        db.Machines.AddRange(bound, foreign);
        db.StationControllers.Add(new StationController { MachineId = bound.Id, ClientPcId = pc.Id, Role = "Primary" });
        await db.SaveChangesAsync();
        return (pc.Id, bound.Id, foreign.Id);
    }

    [Fact]
    public async Task Terminal_RaisesATicket_ForItsBoundStationOnly()
    {
        var (pcId, bound, foreign) = await SeedAsync(_factory.Services);
        var client = _factory.CreateClient();

        var created = await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = bound.ToString(), errorCode = "E-42", isLineStop = true, priority = "bogus" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticket = await created.Content.ReadFromJsonAsync<MaintenanceTicket>();
        Assert.Equal("Critical", ticket!.Priority);
        Assert.Equal("TerminalKiosk", ticket.OriginatorType);
        Assert.Equal("org-k", ticket.OrganizationId);
        Assert.NotNull(ticket.SlaDueAt);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = foreign.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = Guid.NewGuid(), stationId = bound.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { stationId = bound.ToString() })).StatusCode);
    }

    [Fact]
    public async Task WithAConfiguredKey_TerminalAndWorkstationEndpointsRequireIt()
    {
        await using var keyed = _factory.WithWebHostBuilder(b => b.UseSetting(BffServiceKey.EnvironmentVariable, ServiceKey));
        var (pcId, bound, _) = await SeedAsync(keyed.Services);
        var client = keyed.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = bound.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/pki/workstation-identity", new { certificatePem = "x" })).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/terminal/tickets") { Content = JsonContent.Create(new { clientPcId = pcId, stationId = bound.ToString() }) };
        request.Headers.Add(BffServiceKey.HeaderName, ServiceKey);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task WorkstationIdentity_AcceptsAClientPcId_AndListsItsStations()
    {
        var (pcId, bound, _) = await SeedAsync(_factory.Services);
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/pki/workstation-identity", new { clientPcId = pcId });
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.True(body.GetProperty("valid").GetBoolean());
        Assert.Equal("clientPcId", body.GetProperty("mappedBy").GetString());
        Assert.Contains(bound.ToString(), body.GetProperty("stationKeys").EnumerateArray().Select(k => k.GetString()));

        var unknown = await (await client.PostAsJsonAsync("/api/v1/pki/workstation-identity", new { clientPcId = Guid.NewGuid() })).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.False(unknown.GetProperty("valid").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/pki/workstation-identity", new { })).StatusCode);
    }

    [Fact]
    public async Task TerminalStation_AtASharedStation_ListsOnlyTheTicketsTheWorkstationsOrganizationMaySee()
    {
        Guid shared, tenantKiosk, orglessKiosk;
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            // A station without an organisation, used by organisations A and B; kiosks of A and without an organisation.
            var station = new Machine { Id = Guid.NewGuid(), Name = "Shared press", OrganizationId = null };
            var kioskA = new ClientPc { Id = Guid.NewGuid(), Hostname = "KIOSK-A-" + Guid.NewGuid().ToString("N")[..6], MacAddress = "02:00:00:00:A0:" + Random.Shared.Next(10, 99), MachineIdentifier = Guid.NewGuid().ToString(), OrganizationId = "org-a" };
            var kioskNone = new ClientPc { Id = Guid.NewGuid(), Hostname = "KIOSK-N-" + Guid.NewGuid().ToString("N")[..6], MacAddress = "02:00:00:00:B0:" + Random.Shared.Next(10, 99), MachineIdentifier = Guid.NewGuid().ToString() };
            db.Machines.Add(station);
            db.ClientPcs.AddRange(kioskA, kioskNone);
            db.StationControllers.AddRange(
                new StationController { MachineId = station.Id, ClientPcId = kioskA.Id, Role = "Primary" },
                new StationController { MachineId = station.Id, ClientPcId = kioskNone.Id, Role = "Secondary" });
            db.MaintenanceTickets.AddRange(
                new MaintenanceTicket { Title = "A's ticket", MachineId = station.Id, OrganizationId = "org-a", CreatedAt = DateTimeOffset.UtcNow },
                new MaintenanceTicket { Title = "B's ticket", MachineId = station.Id, OrganizationId = "org-b", CreatedAt = DateTimeOffset.UtcNow },
                new MaintenanceTicket { Title = "Shared ticket", MachineId = station.Id, OrganizationId = null, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            (shared, tenantKiosk, orglessKiosk) = (station.Id, kioskA.Id, kioskNone.Id);
        }
        var client = _factory.CreateClient();
        async Task<string[]> Titles(Guid kiosk) =>
            (await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/terminal/stations/{shared}?clientPcId={kiosk}"))
                .GetProperty("recentTickets").EnumerateArray().Select(t => t.GetProperty("title").GetString()!).OrderBy(t => t).ToArray();

        Assert.Equal(new[] { "A's ticket", "Shared ticket" }, await Titles(tenantKiosk));
        Assert.Equal(new[] { "Shared ticket" }, await Titles(orglessKiosk));
    }

    private async Task<(Guid Pc, Guid Station)> SeedStationAsync(Action<Machine>? edit = null, params MaintenanceTicket[] tickets)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "KIOSK-" + Guid.NewGuid().ToString("N")[..6], MacAddress = "02:00:00:00:C0:" + Random.Shared.Next(10, 99), MachineIdentifier = Guid.NewGuid().ToString(), OrganizationId = "org-k" };
        var station = new Machine { Id = Guid.NewGuid(), Name = "Press " + Guid.NewGuid().ToString("N")[..4], OrganizationId = "org-k" };
        edit?.Invoke(station);
        db.ClientPcs.Add(pc);
        db.Machines.Add(station);
        db.StationControllers.Add(new StationController { MachineId = station.Id, ClientPcId = pc.Id, Role = "Primary" });
        foreach (var ticket in tickets)
        {
            ticket.MachineId = station.Id;
            ticket.OrganizationId ??= "org-k";
            db.MaintenanceTickets.Add(ticket);
        }
        await db.SaveChangesAsync();
        return (pc.Id, station.Id);
    }

    [Fact]
    public async Task TerminalStation_CarriesItsLineAndItsRealTelemetry_OrNull()
    {
        var lineGroup = new MachineGroup { Id = Guid.NewGuid(), Name = "Body shop line 2", OrganizationId = "org-k" };
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.MachineGroups.Add(lineGroup);
            await db.SaveChangesAsync();
        }
        var (pc, station) = await SeedStationAsync(m => { m.MachineType = "CNC Mill"; m.GroupId = "Line 2"; m.LineGroupId = lineGroup.Id; });
        var client = _factory.CreateClient();
        async Task<System.Text.Json.JsonElement> View() =>
            await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/terminal/stations/{station}?clientPcId={pc}");

        var view = await View();
        Assert.Equal("CNC Mill", view.GetProperty("machineType").GetString());
        Assert.Equal("Line 2", view.GetProperty("groupId").GetString());
        Assert.Equal(lineGroup.Id, view.GetProperty("lineGroupId").GetGuid());
        Assert.Equal("Body shop line 2", view.GetProperty("lineName").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, view.GetProperty("telemetry").ValueKind); // no snapshot: no data

        // The station's real snapshot, as PLC ingestion stores it.
        var cache = _factory.Services.GetRequiredService<Heimdall.Backend.Api.Services.ICacheService>();
        var now = DateTimeOffset.UtcNow;
        await cache.SetAsync(Heimdall.Backend.Api.Services.StationTelemetryStore.Key(station), new Heimdall.Backend.Api.Services.StationTelemetrySnapshot
        {
            MachineId = station,
            OrganizationId = "org-k",
            SpindleRpm = 1450,
            CycleTimeMs = 4200,
            TotalPartsProduced = 1000,
            ScrapParts = 20,
            Availability = 90,
            Performance = 80,
            OperationalStatus = "RUNNING",
            LastTelemetryAt = now
        });
        var telemetry = (await View()).GetProperty("telemetry");
        Assert.Equal("RUNNING", telemetry.GetProperty("state").GetString());
        Assert.Equal(1450, telemetry.GetProperty("spindleRpm").GetDouble());
        Assert.Equal(4200, telemetry.GetProperty("cycleTimeMs").GetDouble());
        Assert.Equal(1000, telemetry.GetProperty("totalPartsProduced").GetInt64());
        Assert.Equal(20, telemetry.GetProperty("scrapParts").GetInt64());
        Assert.Equal(Math.Round(90 * 80 * 98.0 / 10000.0, 2), telemetry.GetProperty("oee").GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, telemetry.GetProperty("temperatureC").ValueKind); // never reported
        Assert.Equal(now, telemetry.GetProperty("lastDataAt").GetDateTimeOffset());

        // Data an hour old: the same verdict the analytics endpoints give, not the last PLC state.
        await cache.SetAsync(Heimdall.Backend.Api.Services.StationTelemetryStore.Key(station), new Heimdall.Backend.Api.Services.StationTelemetrySnapshot
        {
            MachineId = station,
            SpindleRpm = 1450,
            OperationalStatus = "RUNNING",
            LastTelemetryAt = now.AddHours(-1)
        });
        Assert.Equal("STALE", (await View()).GetProperty("telemetry").GetProperty("state").GetString());

        // A station without type or line says so (null), it gets no "General Industrial" or "Line 1".
        var (barePc, bare) = await SeedStationAsync();
        var bareView = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/terminal/stations/{bare}?clientPcId={barePc}");
        foreach (var field in new[] { "machineType", "groupId", "lineGroupId", "lineName", "telemetry" })
        {
            Assert.Equal(System.Text.Json.JsonValueKind.Null, bareView.GetProperty(field).ValueKind);
        }
    }

    [Fact]
    public async Task TerminalStation_ListsOpenTicketsFirst_AndTheirDetails_ThenTheNewestClosedOnes()
    {
        var now = DateTimeOffset.UtcNow;
        var oldLineStop = new MaintenanceTicket
        {
            Title = "Hydraulic leak",
            Status = "InProgress",
            IsLineStop = true,
            CreatedAt = now.AddHours(-5),
            Description = "Oil under the press",
            IssueType = "Maintenance",
            CreatedBy = "terminal:KIOSK-1",
            ExternalOperatorName = "J. Doe",
            QrScannedAt = now.AddHours(-4),
            StartedAt = now.AddHours(-4),
            Comments =
            {
                new TicketComment { Author = "tech-1", Content = "on my way", CreatedAt = now.AddHours(-4.5) },
                new TicketComment { Author = "tech-1", Content = "seal replaced", CreatedAt = now.AddHours(-3) },
                new TicketComment { Author = "tech-2", Content = "waiting for oil", CreatedAt = now.AddHours(-2) },
                new TicketComment { Author = "tech-1", Content = "refilled", CreatedAt = now.AddHours(-1) }
            }
        };
        var oldOpen = new MaintenanceTicket { Title = "Squeaking door", Status = "Open", CreatedAt = now.AddHours(-4) };
        var newOpen = new MaintenanceTicket { Title = "Light curtain fault", Status = "Pending", CreatedAt = now.AddMinutes(-10) };
        var closed = Enumerable.Range(1, 25)
            .Select(i => new MaintenanceTicket { Title = $"Closed {i}", Status = i % 2 == 0 ? "Closed" : "Resolved", CreatedAt = now.AddMinutes(-15 - i), ResolvedAt = now.AddMinutes(-14 - i) })
            .ToArray();
        var (pc, station) = await SeedStationAsync(null, new[] { oldLineStop, oldOpen, newOpen }.Concat(closed).ToArray());

        var tickets = (await _factory.CreateClient().GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/terminal/stations/{station}?clientPcId={pc}"))
            .GetProperty("recentTickets").EnumerateArray().ToList();

        Assert.Equal(20, tickets.Count);
        Assert.Equal(new[] { "Hydraulic leak", "Light curtain fault", "Squeaking door" }, tickets.Take(3).Select(t => t.GetProperty("title").GetString()));
        Assert.All(tickets.Take(3), t => Assert.True(t.GetProperty("isOpen").GetBoolean()));
        Assert.Equal(Enumerable.Range(1, 17).Select(i => $"Closed {i}"), tickets.Skip(3).Select(t => t.GetProperty("title").GetString()));
        Assert.All(tickets.Skip(3), t => Assert.False(t.GetProperty("isOpen").GetBoolean()));

        var detail = tickets[0];
        Assert.Equal("Oil under the press", detail.GetProperty("description").GetString());
        Assert.Equal("Maintenance", detail.GetProperty("issueType").GetString());
        Assert.Equal("terminal:KIOSK-1", detail.GetProperty("createdBy").GetString());
        Assert.Equal("J. Doe", detail.GetProperty("externalOperatorName").GetString());
        Assert.Equal(now.AddHours(-4), detail.GetProperty("qrScannedAt").GetDateTimeOffset());
        Assert.Equal(now.AddHours(-4), detail.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, detail.GetProperty("resolvedAt").ValueKind);
        Assert.Equal(new[] { "refilled", "waiting for oil", "seal replaced" },
            detail.GetProperty("latestComments").EnumerateArray().Select(c => c.GetProperty("content").GetString()));
        Assert.Equal("tech-1", detail.GetProperty("latestComments")[0].GetProperty("author").GetString());
        Assert.Equal(now.AddHours(-1), detail.GetProperty("latestComments")[0].GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, tickets[1].GetProperty("qrScannedAt").ValueKind); // nobody checked in
        Assert.Empty(tickets[1].GetProperty("latestComments").EnumerateArray());
    }

    private static HttpRequestMessage Dispatch(Guid pc, Guid station, string? idempotencyKey, string errorCode = "E-STOP")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/terminal/tickets")
        {
            Content = JsonContent.Create(new { clientPcId = pc, stationId = station.ToString(), errorCode, isLineStop = true })
        };
        if (idempotencyKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        return request;
    }

    private async Task<int> TicketCountAsync(Guid station)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.MaintenanceTickets.IgnoreQueryFilters().CountAsync(t => t.MachineId == station);
    }

    [Fact]
    public async Task KioskDispatch_WithAnIdempotencyKey_CreatesOneTicket_AndAnswersARetryWithIt()
    {
        var (pc, station) = await SeedStationAsync();
        var client = _factory.CreateClient();
        var key = Guid.NewGuid().ToString();

        var first = await client.SendAsync(Dispatch(pc, station, key));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<MaintenanceTicket>();

        // The operator retries after the BFF timed out: the same ticket, no line stop raised twice.
        var retry = await client.SendAsync(Dispatch(pc, station, key));
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(created!.Id, (await retry.Content.ReadFromJsonAsync<MaintenanceTicket>())!.Id);
        Assert.Equal(1, await TicketCountAsync(station));

        // Two attempts at the same time still make one ticket.
        var concurrentKey = Guid.NewGuid().ToString();
        var both = await Task.WhenAll(client.SendAsync(Dispatch(pc, station, concurrentKey)), client.SendAsync(Dispatch(pc, station, concurrentKey)));
        Assert.All(both, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(2, await TicketCountAsync(station));

        // Another key, or no key at all, creates as before.
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Dispatch(pc, station, Guid.NewGuid().ToString()))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Dispatch(pc, station, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Dispatch(pc, station, null))).StatusCode);
        Assert.Equal(5, await TicketCountAsync(station));

        // The same key from another workstation is that workstation's own.
        var (otherPc, otherStation) = await SeedStationAsync();
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Dispatch(otherPc, otherStation, key))).StatusCode);
        Assert.Equal(1, await TicketCountAsync(otherStation));
    }

    [Fact]
    public void IdempotencyKey_IsOneTo128PrintableAsciiCharacters()
    {
        static bool Reads(params string[] values)
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            http.Request.Headers["Idempotency-Key"] = new Microsoft.Extensions.Primitives.StringValues(values);
            return Heimdall.Backend.Api.Services.IdempotentCreation.TryRead(http.Request, out _);
        }
        Assert.True(Reads("3f2b6c1e-7a1d-4c55-9a0b-2b7f3c9d1e00"));
        Assert.True(Reads("dispatch 7 / retry ~ok!"));
        Assert.True(Reads(new string('k', 128)));
        Assert.False(Reads(""));
        Assert.False(Reads(new string('k', 129)));
        Assert.False(Reads("caf\u00e9"));
        Assert.False(Reads("line\nbreak"));
        Assert.False(Reads("a", "b")); // sent twice
        Assert.True(Heimdall.Backend.Api.Services.IdempotentCreation.TryRead(new Microsoft.AspNetCore.Http.DefaultHttpContext().Request, out var none));
        Assert.Null(none); // absent: no idempotency, as before
    }

    [Theory]
    [InlineData("caf\u00e9")]
    [InlineData("tab\tkey")]
    public async Task KioskDispatch_WithAnUnusableIdempotencyKey_IsRefused(string key)
    {
        var (pc, station) = await SeedStationAsync();
        var response = await _factory.CreateClient().SendAsync(Dispatch(pc, station, System.Text.RegularExpressions.Regex.Unescape(key)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await TicketCountAsync(station));

        var tooLong = await _factory.CreateClient().SendAsync(Dispatch(pc, station, new string('k', 129)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _factory.CreateClient().SendAsync(Dispatch(pc, station, new string('k', 128)))).StatusCode);
    }

    [Fact]
    public async Task SessionTicket_WithAnIdempotencyKey_IsCreatedOncePerUserAndOrganisation()
    {
        var factory = TestSupport.NewFactory("ticket-idempotency");
        var cache = new FakeMemoryCacheService();
        async Task<Microsoft.AspNetCore.Mvc.ActionResult> Create(string user, string? key)
        {
            await using var db = factory.CreateDbContext();
            db.CurrentOrganizationId = "org-a";
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = TestSupport.Caller("org-a", user, Heimdall.Contracts.Security.HeimdallRoles.Engineer) };
            http.Items[TenantScopeMiddleware.ScopeItemKey] = "org-a";
            if (key != null) http.Request.Headers["Idempotency-Key"] = key;
            var controller = new Heimdall.Backend.Api.Controllers.V1.MaintenanceTicketController(new Heimdall.Infrastructure.Repositories.MaintenanceTicketRepository(db), new TestHubContext(), cache, factory)
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
            };
            return (await controller.CreateTicket(new CreateTicketRequest { Title = "Light curtain fault", IsLineStop = true })).Result!;
        }
        static Guid Id(Microsoft.AspNetCore.Mvc.ActionResult result) =>
            Assert.IsType<MaintenanceTicket>(Assert.IsType<Microsoft.AspNetCore.Mvc.CreatedAtActionResult>(result).Value).Id;

        var first = Id(await Create("u-operator", "dispatch-1"));
        Assert.Equal(first, Id(await Create("u-operator", "dispatch-1")));
        Assert.NotEqual(first, Id(await Create("u-other", "dispatch-1")));   // another user's key is their own
        Assert.NotEqual(first, Id(await Create("u-operator", null)));
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await Create("u-operator", new string('x', 129)));
        await using var check = factory.CreateDbContext();
        Assert.Equal(3, await check.MaintenanceTickets.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task TerminalStation_ShowsBoundStationsWithRecentTickets_Only()
    {
        var (pcId, bound, foreign) = await SeedAsync(_factory.Services);
        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = bound.ToString(), errorCode = "E-7" })).StatusCode);

        var station = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/terminal/stations/{bound}?clientPcId={pcId}");
        Assert.Equal(bound, station.GetProperty("id").GetGuid());
        var ticket = Assert.Single(station.GetProperty("recentTickets").EnumerateArray());
        Assert.Equal("E-7", ticket.GetProperty("alarmCode").GetString());
        Assert.StartsWith("TKT-", ticket.GetProperty("ticketNumber").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/terminal/stations/{foreign}?clientPcId={pcId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/v1/terminal/stations/{bound}?clientPcId={Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/terminal/stations/{bound}")).StatusCode);

        await using var keyed = _factory.WithWebHostBuilder(b => b.UseSetting(BffServiceKey.EnvironmentVariable, ServiceKey));
        Assert.Equal(HttpStatusCode.Unauthorized, (await keyed.CreateClient().GetAsync($"/api/v1/terminal/stations/{bound}?clientPcId={pcId}")).StatusCode);
    }
}
