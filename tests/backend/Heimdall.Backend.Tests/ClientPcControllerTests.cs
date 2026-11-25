using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

public class FakeControllerRepository : IControllerRepository
{
    public List<ClientPc> Items { get; set; } = new();

    public Task<List<ClientPc>> GetAllAsync() => Task.FromResult(Items.ToList());

    public Task<ClientPc?> GetByIdAsync(Guid id) => Task.FromResult(Items.FirstOrDefault(p => p.Id == id));

    public Task<ClientPc> CreateAsync(ClientPc pc)
    {
        Items.Add(pc);
        return Task.FromResult(pc);
    }

    /// <summary>The scope of the last report (what it carried in full).</summary>
    public ReportedInventoryScope? LastScope { get; private set; }

    public Task<ClientPcUpsertResult> UpsertReportedDeviceAsync(ClientPc pc, Func<Task<bool>>? admitNewDevice = null, ReportedInventoryScope? scope = null)
    {
        LastScope = scope;
        var existing = Items.FirstOrDefault(p => p.MacAddress == pc.MacAddress);
        if (existing != null)
        {
            Items.Remove(existing);
        }
        Items.Add(pc);
        return Task.FromResult(new ClientPcUpsertResult(pc, InventoryChanged: true));
    }

    public Task<ClientPc?> UpdateAsync(Guid id, string? name, string? hostname, string? macAddress, string? pinnedObjectHandle, List<Guid>? controlledMachineIds)
    {
        var item = Items.FirstOrDefault(p => p.Id == id);
        if (item == null) return Task.FromResult<ClientPc?>(null);
        // The database's unique MAC address index (non-empty values).
        if (!string.IsNullOrEmpty(macAddress) && Items.Any(p => p.Id != id && p.MacAddress == macAddress))
        {
            throw new DbUpdateException("duplicate key value violates unique constraint \"ix_client_pcs_mac_address\"");
        }
        if (name != null) item.Name = name;
        if (hostname != null) item.Hostname = hostname;
        if (macAddress != null) item.MacAddress = macAddress;
        if (pinnedObjectHandle != null) item.PinnedObjectHandle = pinnedObjectHandle;
        return Task.FromResult<ClientPc?>(item);
    }

    public Task<ClientPc?> SetVncEndpointAsync(Guid id, Heimdall.Contracts.Inventory.RemoteAccessEndpointDto? vnc)
    {
        var item = Items.FirstOrDefault(p => p.Id == id);
        if (item == null) return Task.FromResult<ClientPc?>(null);
        item.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithVnc(item.SystemMetadata, vnc);
        return Task.FromResult<ClientPc?>(item);
    }

    public Task<bool> DeleteAsync(Guid id)
    {
        var item = Items.FirstOrDefault(p => p.Id == id);
        if (item != null)
        {
            Items.Remove(item);
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<bool> MachineIdentifierInUseAsync(string machineIdentifier) => Task.FromResult(Items.Any(p => p.MachineIdentifier == machineIdentifier));
    public Task<int> GetCountAsync() => Task.FromResult(Items.Count);
    public Task<int> GetActiveCountAsync(TimeSpan activeThreshold) => Task.FromResult(Items.Count);
    public Task<List<ClientPc>> GetRecentClientsAsync(int count) => Task.FromResult(Items.Take(count).ToList());

    public List<DiagnosticSnapshot> Snapshots { get; set; } = new();

    public Task<DiagnosticSnapshot> CreateDiagnosticSnapshotAsync(Guid clientPcId, string userId, string? userName, string? orgId)
    {
        var pc = Items.FirstOrDefault(p => p.Id == clientPcId);
        var snapshot = new DiagnosticSnapshot
        {
            Id = Guid.NewGuid(),
            ClientPcId = clientPcId,
            Hostname = pc?.Hostname ?? "FAKE-HOST",
            CapturedByUserId = userId,
            CapturedByUserName = userName,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            SnapshotPayloadJson = "{}",
            PayloadHashSha256 = new string('a', 64),
            OrganizationId = orgId
        };
        Snapshots.Add(snapshot);
        return Task.FromResult(snapshot);
    }

    public Task<List<DiagnosticSnapshot>> GetSnapshotsByClientPcIdAsync(Guid clientPcId, int limit = 20)
    {
        return Task.FromResult(Snapshots.Where(s => s.ClientPcId == clientPcId).Take(limit).ToList());
    }

    public Task<AgentCrashReport?> AddCrashReportAsync(AgentCrashReport report) => Task.FromResult<AgentCrashReport?>(report);
    public Task<List<AgentCrashReport>> GetCrashReportsAsync(Guid? clientPcId, string? machineIdentifier, int limit) => Task.FromResult(new List<AgentCrashReport>());

    public Task<DiagnosticSnapshot?> GetSnapshotByIdAsync(Guid snapshotId)
    {
        return Task.FromResult(Snapshots.FirstOrDefault(s => s.Id == snapshotId));
    }
}

public class ClientPcControllerTests
{
    private readonly FakeControllerRepository _fakeRepo;
    private readonly ClientPcController _controller;

    public ClientPcControllerTests()
    {
        _fakeRepo = new FakeControllerRepository();
        _controller = new ClientPcController(_fakeRepo, NullLogger<ClientPcController>.Instance);
    }

    [Fact]
    public async Task GetClientPcs_ReturnsOkResult_WithClientPcList()
    {
        // Arrange
        var testPc = new ClientPc
        {
            Id = Guid.NewGuid(),
            Name = "IPC-TEST-01",
            Hostname = "ipc-test-01.factory.corp",
            MacAddress = "00:11:22:33:44:55",
            OrganizationId = "Plant-A"
        };
        _fakeRepo.Items.Add(testPc);

        // Act
        var result = await _controller.GetClientPcs();

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var dtos = Assert.IsAssignableFrom<IEnumerable<Heimdall.Backend.Api.Dtos.ClientPcDto>>(okResult.Value);
        var item = Assert.Single(dtos);
        Assert.Equal(testPc.Id, item.Id);
        Assert.Equal("Plant-A", item.OrganizationId);
    }

    [Fact]
    public async Task GetClientPcs_UnassignedPc_HasNoOrganisation_NotAnInventedOne()
    {
        _fakeRepo.Items.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-unassigned", MacAddress = "00:11:22:33:44:66", OrganizationId = null });

        var dtos = Assert.IsAssignableFrom<IEnumerable<Heimdall.Backend.Api.Dtos.ClientPcDto>>(Assert.IsType<OkObjectResult>((await _controller.GetClientPcs()).Result).Value);

        Assert.Null(Assert.Single(dtos).OrganizationId); // was "Heimdall Root", an organisation that does not exist
    }

    [Fact]
    public async Task GetClientPcs_IsOrderedByHostName_ThenById()
    {
        // Two records share a host name (a re-imaged IPC came back with a new identity); the repository returns
        // them in whatever order the database has.
        var low = new Guid("00000000-0000-0000-0000-000000000001");
        var high = new Guid("ffffffff-0000-0000-0000-000000000001");
        _fakeRepo.Items.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = null, Name = "no-hostname", MacAddress = "00:11:22:33:44:01" });
        _fakeRepo.Items.Add(new ClientPc { Id = high, Hostname = "IPC-L1-03", MacAddress = "00:11:22:33:44:02" });
        _fakeRepo.Items.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-l1-01", MacAddress = "00:11:22:33:44:03" });
        _fakeRepo.Items.Add(new ClientPc { Id = low, Hostname = "ipc-l1-03", MacAddress = "00:11:22:33:44:04" });

        var dtos = Assert.IsAssignableFrom<IEnumerable<Heimdall.Backend.Api.Dtos.ClientPcDto>>(Assert.IsType<OkObjectResult>((await _controller.GetClientPcs()).Result).Value).ToList();

        Assert.Equal(new[] { "ipc-l1-01", "ipc-l1-03", "IPC-L1-03", null }, dtos.Select(d => d.Hostname).ToArray());
        Assert.Equal(low, dtos[1].Id);
        Assert.Equal(high, dtos[2].Id);
    }

    [Fact]
    public async Task HostNameOfAnAgentsPc_IsTheAgents_OnlySystemAdministratorsChangeIt()
    {
        // The remote-desktop gateway relays to the controller's own host name: an engineer must not point it elsewhere.
        var agentPc = new ClientPc
        {
            Id = Guid.NewGuid(),
            Hostname = "ipc-l1-03",
            MacAddress = "00:11:22:33:44:07",
            MachineIdentifier = "HMD-AGENT-7",
            LastOnline = DateTimeOffset.UtcNow,
            OrganizationId = "org-a"
        };
        _fakeRepo.Items.Add(agentPc);
        var authorization = MachineGroupWriteScopeTests.BuildAuthorization();
        var engineer = _controller.As(TestSupport.Caller("org-a", "u-eng", Heimdall.Contracts.Security.HeimdallRoles.Engineer));

        var refused = Assert.IsType<ObjectResult>(await engineer.UpdateClientPc(agentPc.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Hostname = "10.20.5.17" }, authorization));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal("ipc-l1-03", agentPc.Hostname);
        // Renaming the PC or sending its current host name is fine.
        Assert.IsType<NoContentResult>(await engineer.UpdateClientPc(agentPc.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Name = "Line 1 OP30", Hostname = "IPC-L1-03" }, authorization));

        var admin = new ClientPcController(_fakeRepo, NullLogger<ClientPcController>.Instance).As(TestSupport.PlatformAdmin());
        Assert.IsType<NoContentResult>(await admin.UpdateClientPc(agentPc.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Hostname = "ipc-l1-03.plant.local" }, authorization));
        Assert.Equal("ipc-l1-03.plant.local", agentPc.Hostname);
    }

    [Fact]
    public async Task MacAddressOfAnAgentsPc_IsTheAgents_OnlySystemAdministratorsChangeIt()
    {
        // Follow-up mac-address-edit: reports are matched by the MAC address (a device reporting one an identified PC holds
        // is refused) and the agent sets it again with its next report, so an engineer's value could only turn a device's
        // reports away. An agentless PC's MAC address stays the operator's: registering by MAC precedes the first report.
        var agentPc = new ClientPc
        {
            Id = Guid.NewGuid(),
            Hostname = "ipc-l1-05",
            MacAddress = "00:1a:2b:33:44:15",
            MachineIdentifier = "HMD-AGENT-15",
            LastOnline = DateTimeOffset.UtcNow,
            OrganizationId = "org-a"
        };
        var agentless = new ClientPc { Id = Guid.NewGuid(), Hostname = "hmi-15", MacAddress = "00:1a:2b:33:44:16", OrganizationId = "org-a" };
        _fakeRepo.Items.Add(agentPc);
        _fakeRepo.Items.Add(agentless);
        var authorization = MachineGroupWriteScopeTests.BuildAuthorization();
        var engineer = _controller.As(TestSupport.Caller("org-a", "u-eng", Heimdall.Contracts.Security.HeimdallRoles.Engineer));

        var refused = Assert.IsType<ObjectResult>(await engineer.UpdateClientPc(agentPc.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { MacAddress = "00:1a:2b:33:44:99" }, authorization));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal("00:1a:2b:33:44:15", agentPc.MacAddress);
        // Its current value (in another case) is no change: the dashboard's edit form still saves.
        Assert.IsType<NoContentResult>(await engineer.UpdateClientPc(agentPc.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Name = "Line 1 OP50", MacAddress = "00:1A:2B:33:44:15" }, authorization));
        Assert.Equal("00:1a:2b:33:44:15", agentPc.MacAddress); // kept as stored: reports match it exactly
        Assert.Equal("Line 1 OP50", agentPc.Name);

        Assert.IsType<NoContentResult>(await engineer.UpdateClientPc(agentless.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { MacAddress = "00:1a:2b:33:44:17" }, authorization));
        Assert.Equal("00:1a:2b:33:44:17", agentless.MacAddress);
        // Another PC's MAC address: 409 as on registration, not an unhandled database error.
        Assert.IsType<ConflictObjectResult>(await engineer.UpdateClientPc(agentless.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { MacAddress = "00:1a:2b:33:44:15" }, authorization));
        Assert.Equal("00:1a:2b:33:44:17", agentless.MacAddress);

        var admin = new ClientPcController(_fakeRepo, NullLogger<ClientPcController>.Instance).As(TestSupport.PlatformAdmin());
        Assert.IsType<NoContentResult>(await admin.UpdateClientPc(agentPc.Id,
            new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { MacAddress = "00:1a:2b:33:44:18" }, authorization));
        Assert.Equal("00:1a:2b:33:44:18", agentPc.MacAddress);
    }

    [Theory]
    [InlineData("ipc-l1-04", true)]
    [InlineData("ipc-l1-04.plant.local", true)]
    [InlineData("10.20.5.18", true)]
    [InlineData("fe80::1", true)]
    [InlineData("ipc l1", false)]
    [InlineData("evil.example/../x", false)]
    [InlineData("host:6379", false)]
    [InlineData("-bad-.local", false)]
    public async Task AgentlessPc_TakesOnlyAHostNameOrAnIpAddress(string hostname, bool accepted)
    {
        var agentless = new ClientPc { Id = Guid.NewGuid(), Hostname = "hmi-old", MacAddress = "00:11:22:33:44:08", OrganizationId = "org-a" };
        _fakeRepo.Items.Add(agentless);
        var engineer = _controller.As(TestSupport.Caller("org-a", "u-eng", Heimdall.Contracts.Security.HeimdallRoles.Engineer));

        var result = await engineer.UpdateClientPc(agentless.Id, new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Hostname = hostname },
            MachineGroupWriteScopeTests.BuildAuthorization());

        if (accepted) Assert.IsType<NoContentResult>(result);
        else Assert.IsType<BadRequestObjectResult>(result);

        // Registering one checks the same, and the IP address must be an address.
        var created = await engineer.CreateClientPc(new ClientPc { Name = "hmi-new", Hostname = hostname, MacAddress = "00:11:22:33:44:" + (accepted ? "09" : "10") });
        if (accepted) Assert.IsType<CreatedAtActionResult>(created.Result);
        else Assert.IsType<BadRequestObjectResult>(created.Result);
        Assert.IsType<BadRequestObjectResult>((await engineer.CreateClientPc(new ClientPc { Name = "hmi-ip", IpAddress = "localhost", MacAddress = "00:11:22:33:44:11" })).Result);
    }

    [Fact]
    public async Task GetClientPc_WhenNotFound_ReturnsNotFound()
    {
        // Arrange
        var missingId = Guid.NewGuid();

        // Act
        var result = await _controller.GetClientPc(missingId);

        // Assert
        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task GetClientPc_WhenFound_ReturnsOkResult()
    {
        // Arrange
        var testId = Guid.NewGuid();
        var testPc = new ClientPc
        {
            Id = testId,
            Name = "IPC-TEST-02",
            Hostname = "ipc-02",
            MacAddress = "AA:BB:CC:DD:EE:FF",
            OrganizationId = "Plant-B"
        };
        _fakeRepo.Items.Add(testPc);

        // Act
        var result = await _controller.GetClientPc(testId);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var pc = Assert.IsType<ClientPc>(okResult.Value);
        Assert.Equal(testId, pc.Id);
        Assert.Equal("Plant-B", pc.OrganizationId);
    }

    [Fact]
    public async Task DeleteClientPc_WhenNotFound_ReturnsNotFound()
    {
        // Arrange
        var missingId = Guid.NewGuid();

        // Act
        var result = await _controller.DeleteClientPc(missingId);

        // Assert
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task DeleteClientPc_WhenDeleted_ReturnsNoContent()
    {
        // Arrange
        var testId = Guid.NewGuid();
        _fakeRepo.Items.Add(new ClientPc { Id = testId, Name = "PC-To-Delete", MacAddress = "11:22:33:44:55:66" });

        // Act
        var result = await _controller.DeleteClientPc(testId);

        // Assert
        Assert.IsType<NoContentResult>(result);
    }
}
