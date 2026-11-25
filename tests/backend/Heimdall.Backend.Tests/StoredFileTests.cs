using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Heimdall.Backend.Api.Services.Files;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Ticket attachments and station 3D models (<see cref="FileStorageService"/>).</summary>
public class StoredFileTests : IClassFixture<CustomWebApplicationFactory>
{
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
    private static readonly byte[] Glb = Encoding.ASCII.GetBytes("glTF").Concat(new byte[] { 2, 0, 0, 0, 20, 0, 0, 0 }).ToArray();
    private readonly CustomWebApplicationFactory _factory;

    public StoredFileTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static MultipartFormDataContent Form(byte[] bytes, string fileName)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        return form;
    }

    [Theory]
    [InlineData("photo.png", true)]
    [InlineData("photo.jpg", false)]          // PNG bytes with a JPEG name
    [InlineData("evil.exe", false)]
    [InlineData("../../etc/passwd.png", true)]
    public void Signature_AndExtension_AreBothChecked(string name, bool accepted)
    {
        var extension = Path.GetExtension(FileStorageService.SanitizeFileName(name));
        var ok = StoredFilePolicy.TicketAttachments.AllowedTypes.ContainsKey(extension) && FileStorageService.MatchesSignature(extension, Png);
        Assert.Equal(accepted, ok);
    }

    [Fact]
    public void FileNames_AreSanitised()
    {
        Assert.Equal("passwd.png", FileStorageService.SanitizeFileName("../../etc/passwd.png"));
        Assert.Equal("a.txt", FileStorageService.SanitizeFileName("C:\\temp\\a.txt"));
        Assert.Equal("file.png", FileStorageService.SanitizeFileName(".png"));
        Assert.Equal("bad name.txt", FileStorageService.SanitizeFileName("bad\"<name>.txt".Replace("<", " ").Replace(">", "")));
    }

    [Fact]
    public async Task TicketAttachments_UploadListDownloadDelete()
    {
        var ticketId = Guid.NewGuid();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.MaintenanceTickets.Add(new MaintenanceTicket { Id = ticketId, Title = "With photo", OrganizationId = "org-files" });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();
        var root = $"/api/v1/tickets/{ticketId}/attachments";

        var created = await client.PostAsync(root, Form(Png, "../leak.png"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var dto = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("leak.png", dto.GetProperty("fileName").GetString());
        Assert.Equal("image/png", dto.GetProperty("contentType").GetString());
        var url = dto.GetProperty("url").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(root, Form(Png, "x.exe"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(root, Form(Encoding.UTF8.GetBytes("not a pdf"), "x.pdf"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/tickets/{Guid.NewGuid()}/attachments", Form(Png, "x.png"))).StatusCode);

        var list = await client.GetFromJsonAsync<JsonElement>(root);
        Assert.Equal(1, list.GetArrayLength());

        var download = await client.GetAsync(url);
        Assert.Equal(Png, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", download.Headers.GetValues("X-Content-Type-Options").Single());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);

        // Deleting the ticket removes its remaining attachments.
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync(root, Form(Png, "second.png"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/tickets/{ticketId}")).StatusCode);
        await using var check = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.False(await check.StoredFiles.AnyAsync(f => f.OwnerId == ticketId));
    }

    [Fact]
    public async Task OversizedAttachments_AreRefused()
    {
        await using var db = TestSupport.NewFactory("files-size").CreateDbContext();
        var service = new FileStorageService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileStorageService>.Instance);
        var big = new MemoryStream(new byte[StoredFilePolicy.TicketAttachments.MaxBytes + 1]);
        var ex = await Assert.ThrowsAsync<StoredFileRejectedException>(() => service.SaveAsync(StoredFileKinds.TicketAttachment, Guid.NewGuid(), null, "big.txt", big, "t"));
        Assert.Equal(413, ex.StatusCode);
    }

    [Fact]
    public async Task StationModel_UploadSetsModel3dUrl_AndReplaces()
    {
        var stationId = Guid.NewGuid();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.Machines.Add(new Machine { Id = stationId, Name = "Model station", Metadata = JsonDocument.Parse("{\"line\":\"L01\"}") });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();
        var url = $"/api/v1/machine/{stationId}/model";

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(url, Form(Glb, "cell.glb"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(url, Form(Glb.Concat(new byte[] { 9 }).ToArray(), "cell-v2.glb"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync(url, Form(Png, "cell.glb"))).StatusCode);

        var infoResponse = await client.GetAsync(url + "/info");
        Assert.True(infoResponse.IsSuccessStatusCode, $"{infoResponse.StatusCode} {await infoResponse.Content.ReadAsStringAsync()}");
        var info = await infoResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("cell-v2.glb", info.GetProperty("fileName").GetString());
        Assert.Equal("model/gltf-binary", info.GetProperty("contentType").GetString());
        Assert.Equal(Glb.Length + 1, (await client.GetByteArrayAsync(url)).Length);

        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var station = await db.Machines.SingleAsync(m => m.Id == stationId);
            Assert.Equal(url, station.Metadata!.RootElement.GetProperty("model3dUrl").GetString());
            Assert.Equal("L01", station.Metadata.RootElement.GetProperty("line").GetString());
            Assert.Equal(1, await db.StoredFiles.CountAsync(f => f.OwnerId == stationId));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(url)).StatusCode);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var station = await db.Machines.SingleAsync(m => m.Id == stationId);
            Assert.False(station.Metadata!.RootElement.TryGetProperty("model3dUrl", out _));
        }
    }

    [Theory]
    [InlineData("/api/v1/machine/x/model", true)]
    [InlineData("/models/cell.glb?v=2", true)]
    [InlineData("https://evil.example/cell.glb", false)]
    [InlineData("//evil.example/cell.glb", false)]
    [InlineData("/\\evil.example/cell.glb", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("models/cell.glb", false)]
    [InlineData("/a b.glb", false)]
    public void ModelUrl_MustBeASameOriginPath(string url, bool accepted) =>
        Assert.Equal(accepted, Heimdall.Backend.Api.Controllers.V1.StationModelController.IsSameOriginPath(url));

    [Fact]
    public async Task Model3dUrl_IsSetAndCleared()
    {
        var stationId = Guid.NewGuid();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.Machines.Add(new Machine { Id = stationId, Name = "Url station" });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();
        var url = $"/api/v1/Machine/{stationId}/model-3d";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, new { model3dUrl = "https://cdn.example/x.glb" })).StatusCode);
        var set = await client.PutAsJsonAsync(url, new { model3dUrl = "/models/cell.glb" });
        Assert.Equal("/models/cell.glb", (await set.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("model3dUrl").GetString());
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal("/models/cell.glb", (await db.Machines.SingleAsync(m => m.Id == stationId)).Metadata!.RootElement.GetProperty("model3dUrl").GetString());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(url, new { model3dUrl = (string?)null })).StatusCode);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            Assert.False((await db.Machines.SingleAsync(m => m.Id == stationId)).Metadata!.RootElement.TryGetProperty("model3dUrl", out _));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/v1/Machine/{Guid.NewGuid()}/model-3d", new { model3dUrl = "/x" })).StatusCode);
    }

    [Fact]
    public async Task DeletingAStation_DeletesItsStoredModel()
    {
        var stationId = Guid.NewGuid();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.Machines.Add(new Machine { Id = stationId, Name = "Doomed station" });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"/api/v1/machine/{stationId}/model", Form(Glb, "cell.glb"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/inventory/{stationId}")).StatusCode);
        await using var check = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.False(await check.StoredFiles.AnyAsync(f => f.OwnerId == stationId));
    }

    [Fact]
    public async Task OrphanSweep_DeletesFilesOfMissingOwnersOnly_AfterTheGracePeriod()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var liveTicket = Guid.NewGuid();
        var liveStation = Guid.NewGuid();
        StoredFile File(string kind, Guid owner, TimeSpan age) => new()
        {
            Kind = kind,
            OwnerId = owner,
            OrganizationId = "org-sweep",
            FileName = "f.bin",
            Content = new byte[] { 1 },
            CreatedAt = clock.GetUtcNow() - age
        };
        var old = TimeSpan.FromDays(1);
        var keepTicketFile = File(StoredFileKinds.TicketAttachment, liveTicket, old);
        var keepStationFile = File(StoredFileKinds.StationModel, liveStation, old);
        var orphanTicketFile = File(StoredFileKinds.TicketAttachment, Guid.NewGuid(), old);
        var orphanStationFile = File(StoredFileKinds.StationModel, Guid.NewGuid(), old);
        var freshOrphan = File(StoredFileKinds.StationModel, Guid.NewGuid(), TimeSpan.FromMinutes(5));
        var unknownKind = File("other-kind", Guid.NewGuid(), old);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.MaintenanceTickets.Add(new MaintenanceTicket { Id = liveTicket, Title = "Live", OrganizationId = "org-sweep" });
            db.Machines.Add(new Machine { Id = liveStation, Name = "Live station", OrganizationId = "org-sweep" });
            db.StoredFiles.AddRange(keepTicketFile, keepStationFile, orphanTicketFile, orphanStationFile, freshOrphan, unknownKind);
            await db.SaveChangesAsync();
        }

        var sweeper = new StoredFileOrphanSweeper(_factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<StoredFileOrphanSweeper>.Instance, clock);
        await sweeper.SweepAsync();

        await using var check = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var ours = new[] { keepTicketFile.Id, keepStationFile.Id, orphanTicketFile.Id, orphanStationFile.Id, freshOrphan.Id, unknownKind.Id };
        var left = await check.StoredFiles.Where(f => ours.Contains(f.Id)).Select(f => f.Id).ToListAsync();
        Assert.Equal(new[] { keepTicketFile.Id, keepStationFile.Id, freshOrphan.Id, unknownKind.Id }.OrderBy(i => i), left.OrderBy(i => i));

        clock.Advance(StoredFileOrphanSweeper.GracePeriod);
        await sweeper.SweepAsync();
        Assert.False(await check.StoredFiles.AnyAsync(f => f.Id == freshOrphan.Id));
    }

    [PostgresFact]
    public async Task OrphanSweep_TranslatesOnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_file_sweep");
        var services = new ServiceCollection()
            .AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention())
            .BuildServiceProvider();
        var liveStation = Guid.NewGuid();
        await using (var db = ScratchPostgresDatabase.Context(database.ConnectionString))
        {
            db.Machines.Add(new Machine { Id = liveStation, Name = "Live" });
            db.StoredFiles.AddRange(
                new StoredFile { Kind = StoredFileKinds.StationModel, OwnerId = liveStation, FileName = "a.glb", Content = new byte[] { 1 }, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1) },
                new StoredFile { Kind = StoredFileKinds.StationModel, OwnerId = Guid.NewGuid(), FileName = "b.glb", Content = new byte[] { 1 }, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1) },
                new StoredFile { Kind = StoredFileKinds.TicketAttachment, OwnerId = Guid.NewGuid(), FileName = "c.png", Content = new byte[] { 1 }, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync();
        }

        var sweeper = new StoredFileOrphanSweeper(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<StoredFileOrphanSweeper>.Instance);
        Assert.Equal(2, await sweeper.SweepAsync());
        await using var check = ScratchPostgresDatabase.Context(database.ConnectionString);
        Assert.Equal(liveStation, (await check.StoredFiles.SingleAsync()).OwnerId);
    }
}
