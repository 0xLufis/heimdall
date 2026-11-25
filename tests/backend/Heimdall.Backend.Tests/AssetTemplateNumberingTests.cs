using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Tests;

/// <summary>
/// POST parts-catalogue/asset-templates/{id}/next-identifier: formatted identifiers from the template's
/// counter, tenant visibility, and no duplicate numbers under concurrent callers (PostgreSQL, gated).
/// </summary>
public sealed class AssetTemplateNumberingTests
{
    private static PartsCatalogueController Controller(AppDbContext db, string? scope)
    {
        db.CurrentOrganizationId = scope;
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-eng", HeimdallRoles.Engineer) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return new PartsCatalogueController(db) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static AssetTemplateNextIdentifierDto Value(ActionResult<AssetTemplateNextIdentifierDto> result) =>
        result.Value ?? (AssetTemplateNextIdentifierDto)((ObjectResult)result.Result!).Value!;

    private static InventoryAssetTemplate Template(string key, string? organization, string pattern = "IPC-{number}", int counter = 41) => new()
    {
        Key = key,
        Name = key,
        OrganizationId = organization,
        IdentifierPattern = pattern,
        SequentialCounter = counter
    };

    [Fact]
    public async Task NextIdentifier_IncrementsTheCounter_AndFormatsThePattern()
    {
        var factory = TestSupport.NewFactory("asset-numbering");
        await using (var seed = factory.CreateDbContext())
        {
            seed.InventoryAssetTemplates.AddRange(Template("tmpl-ipc", "org-a"), Template("tmpl-b", "org-b"), Template("tmpl-uuid", "org-a", "SW-{uuid}"));
            await seed.SaveChangesAsync();
        }

        var first = Value(await Controller(factory.CreateDbContext(), "org-a").NextAssetIdentifier("tmpl-ipc", default));
        var second = Value(await Controller(factory.CreateDbContext(), "org-a").NextAssetIdentifier("tmpl-ipc", default));
        Assert.Equal(("IPC-0042", 42), (first.Identifier, first.Counter));
        Assert.Equal(("IPC-0043", 43), (second.Identifier, second.Counter));

        var uuid = Value(await Controller(factory.CreateDbContext(), "org-a").NextAssetIdentifier("tmpl-uuid", default));
        Assert.True(Guid.TryParse(uuid.Identifier["SW-".Length..], out _));

        // Another tenant's template is invisible.
        Assert.IsType<NotFoundResult>((await Controller(factory.CreateDbContext(), "org-a").NextAssetIdentifier("tmpl-b", default)).Result);
        await using var check = factory.CreateDbContext();
        Assert.Equal(41, (await check.InventoryAssetTemplates.SingleAsync(t => t.Key == "tmpl-b")).SequentialCounter);
    }

    [Fact]
    public void NextIdentifier_RequiresComponentManagement()
    {
        var method = typeof(PartsCatalogueController).GetMethod(nameof(PartsCatalogueController.NextAssetIdentifier))!;
        Assert.Contains(method.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>(), a => a.Policy == AuthorizationPolicies.ComponentManagement);
    }

    [PostgresFact]
    public async Task NextIdentifier_HandsOutEveryNumberOnce_UnderConcurrentCallers()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("asset_numbering");
        await using (var seed = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            seed.InventoryAssetTemplates.Add(Template("tmpl-ipc", "org-a", counter: 0));
            await seed.SaveChangesAsync();
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(async _ =>
        {
            await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
            return Value(await Controller(db, "org-a").NextAssetIdentifier("tmpl-ipc", default)).Counter;
        }));

        Assert.Equal(Enumerable.Range(1, 40), results.OrderBy(n => n));
        await using var check = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        Assert.Equal(40, (await check.InventoryAssetTemplates.SingleAsync()).SequentialCounter);
    }
}
