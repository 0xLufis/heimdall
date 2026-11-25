using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Contracts.Telemetry;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Infrastructure.Services.ErrorCatalog;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Versioned error catalog: automatic version bumps on renumbering / renaming / content changes (none on a no-op
/// import), resolution of reported codes (number, name, legacy alarm code, stated catalog revision, unknown code) and
/// the ticket-open paths that attach the resolved definition version.
/// </summary>
public class ErrorCatalogVersioningTests
{
    private const string Org = "org-a";

    private static TicketTemplateController Templates(TestDbContextFactory factory, string? scope) => Templates(factory.CreateDbContext(), scope);

    private static TicketTemplateController Templates(AppDbContext db, string? scope)
    {
        db.CurrentOrganizationId = scope;
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-" + (scope ?? "platform"), HeimdallRoles.SystemAdmin) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return new TicketTemplateController(db) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static TicketErrorTemplateDto Def(string name, int? number, string shortDescription = "Gripper did not close in time") => new()
    {
        ErrorCode = name,
        NumericCode = number,
        Category = "Error",
        ErrorGroup = "Handling",
        ShortDescription = shortDescription,
        DefaultTags = new() { "#Gripper" },
        SampleFbState = new SampleFbStateDto { BlockName = "FB_Gripper", State = "ERROR" }
    };

    private static async Task<TicketErrorTemplateImportResultDto> ImportAsync(TestDbContextFactory factory, params TicketErrorTemplateDto[] defs)
    {
        var result = await Templates(factory, Org).Import(defs.ToList(), null, default);
        return (TicketErrorTemplateImportResultDto)Assert.IsType<OkObjectResult>(result.Result).Value!;
    }

    private static async Task<List<TicketErrorTemplateVersion>> VersionsAsync(TestDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.TicketErrorTemplateVersions.IgnoreQueryFilters().OrderBy(v => v.CatalogRevision).ThenBy(v => v.Version).ToListAsync();
    }

    private static async Task<ErrorResolution> ResolveAsync(TestDbContextFactory factory, ErrorReference reference, string? org = Org)
    {
        await using var db = factory.CreateDbContext();
        return await ErrorCodeResolver.ResolveAsync(db, org, reference);
    }

    [Fact]
    public async Task Import_AutoBumps_OnRenumberAndRename_AndNotOnNoOp()
    {
        var factory = TestSupport.NewFactory("errcat-bump");
        var first = await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 4012), Def("E_DOOR_OPEN", 1001));
        Assert.Equal((2, 0, 0, 1), (first.Created, first.Updated, first.Unchanged, first.CatalogRevision));

        // Same content again: no new version, no new catalog revision.
        var noop = await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 4012), Def("E_DOOR_OPEN", 1001));
        Assert.Equal((0, 0, 2, 1), (noop.Created, noop.Updated, noop.Unchanged, noop.CatalogRevision));
        Assert.Equal(2, (await VersionsAsync(factory)).Count);

        // Renumbering (same name): version 2, kind Renumbered, revision 2.
        var renumber = await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 4013));
        Assert.Equal((0, 1, 0, 2), (renumber.Created, renumber.Updated, renumber.Unchanged, renumber.CatalogRevision));

        // Renaming (same number identifies the definition): version 3, kind Renamed, revision 3.
        var rename = await ImportAsync(factory, Def("E_GRIPPER_CLOSE_TIMEOUT", 4013));
        Assert.Equal((0, 1, 0, 3), (rename.Created, rename.Updated, rename.Unchanged, rename.CatalogRevision));

        var versions = (await VersionsAsync(factory)).Where(v => v.ErrorCode.StartsWith("E_GRIPPER")).ToList();
        Assert.Equal(new[] { 1, 2, 3 }, versions.Select(v => v.Version));
        Assert.Equal(new[] { 1, 2, 3 }, versions.Select(v => v.CatalogRevision));
        Assert.Equal(new[] { "Created", "Renumbered", "Renamed" }, versions.Select(v => v.ChangeKind));
        Assert.Equal(new int?[] { 4012, 4013, 4013 }, versions.Select(v => v.NumericCode));
        Assert.Single(versions.Select(v => v.TemplateId).Distinct());   // one stable identity

        // A pure content edit through PUT bumps too; an identical PUT does not.
        var templateId = versions[0].TemplateId;
        var edited = Def("E_GRIPPER_CLOSE_TIMEOUT", 4013, "Gripper close timeout (jaw sensor)");
        var put = (TicketErrorTemplateDto)Assert.IsType<OkObjectResult>((await Templates(factory, Org).Update(templateId, edited, default)).Result).Value!;
        Assert.Equal(4, put.CurrentVersion);
        put = (TicketErrorTemplateDto)Assert.IsType<OkObjectResult>((await Templates(factory, Org).Update(templateId, edited, default)).Result).Value!;
        Assert.Equal(4, put.CurrentVersion);
        Assert.Equal("Content", (await VersionsAsync(factory)).Last().ChangeKind);

        var catalog = (ErrorCatalogDto)Assert.IsType<OkObjectResult>((await Templates(factory, Org).Catalog(null, 50, default)).Result).Value!;
        Assert.Equal(4, catalog.Revision);
        Assert.Equal(new[] { 4, 3, 2, 1 }, catalog.Revisions.Select(r => r.Revision));
    }

    [Fact]
    public async Task Import_SwapsNumbers_AndRefusesAmbiguousNumbers()
    {
        var factory = TestSupport.NewFactory("errcat-swap");
        await ImportAsync(factory, Def("E_A", 1), Def("E_B", 2));

        // Swapping two numbers in one import is a renumbering of both, not a conflict.
        var swap = await ImportAsync(factory, Def("E_A", 2), Def("E_B", 1));
        Assert.Equal((0, 2, 2), (swap.Created, swap.Updated, swap.CatalogRevision));

        // Two definitions with one number are refused, nothing is recorded.
        var clash = await Templates(factory, Org).Import(new List<TicketErrorTemplateDto> { Def("E_C", 5), Def("E_D", 5) }, null, default);
        Assert.IsType<ConflictObjectResult>(clash.Result);
        var created = await Templates(factory, Org).Create(Def("E_D", 2), default);
        Assert.IsType<ConflictObjectResult>(created.Result);
        Assert.Equal(4, (await VersionsAsync(factory)).Count);

        // An unknown name with a known number is a rename of that definition (the number is its identity in a PLC).
        var rename = await ImportAsync(factory, Def("E_B_RENAMED", 1));
        Assert.Equal((0, 1), (rename.Created, rename.Updated));
        Assert.Equal("Renamed", (await VersionsAsync(factory)).Last().ChangeKind);
    }

    [Fact]
    public async Task Delete_KeepsVersions_WithRetiredTombstone()
    {
        var factory = TestSupport.NewFactory("errcat-delete");
        await ImportAsync(factory, Def("E_OLD", 77));
        var id = (await VersionsAsync(factory)).Single().TemplateId;
        Assert.IsType<NoContentResult>(await Templates(factory, Org).Delete(id, default));

        var versions = await VersionsAsync(factory);
        Assert.Equal(new[] { false, true }, versions.Select(v => v.IsRetired));
        // Gone from the current catalog, still known from history.
        var resolved = await ResolveAsync(factory, ErrorReference.From("77"));
        Assert.Equal((ErrorResolutionKinds.History, id, 1), (resolved.Kind, resolved.DefinitionId, resolved.Version));
    }

    [Fact]
    public async Task Resolve_ByNumber_ByName_ByLegacyString_AndUnknown()
    {
        var factory = TestSupport.NewFactory("errcat-resolve");
        await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 4012), Def("E-MOT-01", 2001));
        var gripper = (await VersionsAsync(factory)).Single(v => v.ErrorCode == "E_GRIPPER_TIMEOUT").TemplateId;

        var byNumber = await ResolveAsync(factory, ErrorReference.From(null, number: 4012));
        Assert.Equal((ErrorResolutionKinds.Current, gripper, 1, 1), (byNumber.Kind, byNumber.DefinitionId, byNumber.Version, byNumber.CatalogRevision));
        Assert.Equal(gripper, (await ResolveAsync(factory, ErrorReference.From(null, name: "e_gripper_timeout"))).DefinitionId);
        Assert.Equal(gripper, (await ResolveAsync(factory, ErrorReference.From("4012"))).DefinitionId);              // legacy alarmCode, numeric
        Assert.Equal(gripper, (await ResolveAsync(factory, ErrorReference.From("0x0FAC"))).DefinitionId);            // hex 4012
        Assert.Equal(gripper, (await ResolveAsync(factory, ErrorReference.From(" E_GRIPPER_TIMEOUT "))).DefinitionId);  // legacy alarmCode, name
        Assert.Equal("E-MOT-01", (await ResolveAsync(factory, ErrorReference.From("E_MOT_01"))).Snapshot!.ErrorCode);   // PLC enums have no dashes

        var unknown = await ResolveAsync(factory, ErrorReference.From("ALM-NOT-IN-CATALOG"));
        Assert.Equal((ErrorResolutionKinds.Unresolved, (Guid?)null, 1), (unknown.Kind, unknown.DefinitionId, unknown.CatalogRevision));

        // Shared catalog is the fallback for an organization's tickets; another organization's catalog is never used.
        Assert.Equal(ErrorResolutionKinds.Unresolved, (await ResolveAsync(factory, ErrorReference.From("4012"), "org-b")).Kind);
    }

    [Fact]
    public async Task Resolve_StatedCatalogRevision_AfterRenumbering_GetsTheOldDefinition()
    {
        var factory = TestSupport.NewFactory("errcat-revision");
        await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 4012), Def("E_VACUUM_LOST", 4013));          // revision 1
        // Renumbering: the gripper moves to 5012, the vacuum error takes over 4012.
        await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 5012), Def("E_VACUUM_LOST", 4012));           // revision 2
        var versions = await VersionsAsync(factory);
        var gripper = versions.First(v => v.ErrorCode == "E_GRIPPER_TIMEOUT").TemplateId;
        var vacuum = versions.First(v => v.ErrorCode == "E_VACUUM_LOST").TemplateId;

        // Old firmware compiled against revision 1 sends 4012: the gripper, at version 1.
        var old = await ResolveAsync(factory, ErrorReference.From("4012", catalogRevision: 1));
        Assert.Equal((ErrorResolutionKinds.CatalogRevision, gripper, 1, 1), (old.Kind, old.DefinitionId, old.Version, old.CatalogRevision));
        Assert.Equal(4012, old.Snapshot!.NumericCode);

        // New firmware (revision 2) and clients that state nothing: the current owner of 4012.
        var current = await ResolveAsync(factory, ErrorReference.From("4012", catalogRevision: 2));
        Assert.Equal((vacuum, 2), (current.DefinitionId, current.Version));
        var unstated = await ResolveAsync(factory, ErrorReference.From("4012"));
        Assert.Equal((ErrorResolutionKinds.Current, vacuum), (unstated.Kind, unstated.DefinitionId));

        // A name renamed since is still found through history.
        await ImportAsync(factory, Def("E_GRIPPER_CLOSE_TIMEOUT", 5012));                                 // revision 3, rename
        var renamed = await ResolveAsync(factory, ErrorReference.From("E_GRIPPER_TIMEOUT"));
        Assert.Equal((ErrorResolutionKinds.History, gripper, 2), (renamed.Kind, renamed.DefinitionId, renamed.Version));

        // A stated error version of the same definition is honoured when it carries the reported code.
        var pinned = await ResolveAsync(factory, ErrorReference.From(null, name: "E_GRIPPER_TIMEOUT", errorVersion: 1));
        Assert.Equal((gripper, 1), (pinned.DefinitionId, pinned.Version));
    }

    [Fact]
    public async Task Migration_StyleRows_WithoutHash_AreNotReversioned()
    {
        var factory = TestSupport.NewFactory("errcat-migrated");
        await using (var db = factory.CreateDbContext())
        {
            // What the migration writes: version 1, empty hash, jsonb-ordered content.
            var t = new TicketErrorTemplate { OrganizationId = Org, ErrorCode = "E-LEG-01", ShortDescription = "Legacy", ErrorGroup = "Handling", CurrentVersion = 1 };
            db.TicketErrorTemplates.Add(t);
            db.TicketErrorTemplateVersions.Add(new TicketErrorTemplateVersion
            {
                TemplateId = t.Id,
                OrganizationId = Org,
                Version = 1,
                CatalogRevision = 1,
                ErrorCode = t.ErrorCode,
                ShortDescription = "Legacy",
                ChangeKind = ErrorDefinitionChangeKinds.Migrated,
                ContentHash = string.Empty,
                ContentJson = "{\"category\": \"Error\", \"errorCode\": \"E-LEG-01\", \"errorGroup\": \"Handling\", \"numericCode\": null, \"defaultTags\": [], " +
                              "\"sampleFbState\": null, \"shortDescription\": \"Legacy\", \"targetKanbanState\": \"Open\", \"detailedDescription\": \"\", " +
                              "\"assignedMachineIds\": [], \"sampleTelemetryKeys\": [], \"affectedMachineTypes\": [], \"assignedTechnologies\": [], " +
                              "\"assignedMachineGroups\": [], \"externalEscalationTarget\": null}"
            });
            db.ErrorCatalogRevisions.Add(new ErrorCatalogRevision { OrganizationKey = Org, Revision = 1, Source = "migration", ChangedDefinitions = 1 });
            await db.SaveChangesAsync();
        }
        var noop = await ImportAsync(factory, new TicketErrorTemplateDto { ErrorCode = "E-LEG-01", ShortDescription = "Legacy", ErrorGroup = "Handling", Category = "Error" });
        Assert.Equal((0, 1, 1), (noop.Updated, noop.Unchanged, noop.CatalogRevision));
        Assert.Single(await VersionsAsync(factory));
    }

    private static async Task<(Machine Machine, Guid Gripper)> SeedStationAsync(TestDbContextFactory factory)
    {
        await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 4012), Def("E_VACUUM_LOST", 4013));
        await ImportAsync(factory, Def("E_GRIPPER_TIMEOUT", 5012), Def("E_VACUUM_LOST", 4012));
        await using var db = factory.CreateDbContext();
        var machine = new Machine { Id = Guid.NewGuid(), Name = "Cell 4", OrganizationId = Org };
        db.Machines.Add(machine);
        await db.SaveChangesAsync();
        var gripper = (await db.TicketErrorTemplates.IgnoreQueryFilters().SingleAsync(t => t.ErrorCode == "E_GRIPPER_TIMEOUT")).Id;
        return (machine, gripper);
    }

    [Fact]
    public async Task MachineRaisedTicket_LegacyAlarmCode_AndStatedCatalogRevision_AttachTheDefinition()
    {
        var factory = TestSupport.NewFactory("errcat-machine");
        var (machine, gripper) = await SeedStationAsync(factory);
        await using var db = factory.CreateDbContext();
        var service = new MachineRaisedTicketService(db, new DelegationRecipeService(db));

        // Legacy PLC: only the alarm code string, unchanged.
        var legacy = await service.CreateMachineRaisedTicketAsync(new MachineRaisedTicketRequestDto { MachineId = machine.Id, AlarmCode = "E_GRIPPER_TIMEOUT", Title = "x" });
        Assert.Equal((ErrorResolutionKinds.Current, gripper, 2), (legacy.ErrorResolution, legacy.ErrorDefinitionId, legacy.ErrorDefinitionVersion));

        // Old firmware: number only, built against revision 1 -> the gripper as it was then.
        var old = await service.CreateMachineRaisedTicketAsync(new MachineRaisedTicketRequestDto { MachineId = machine.Id, ErrorNumber = 4012, CatalogVersion = 1 });
        var ticket = await db.MaintenanceTickets.SingleAsync(t => t.Id == old.TicketId);
        Assert.Equal((gripper, 1, 1, ErrorResolutionKinds.CatalogRevision), (ticket.ErrorDefinitionId, ticket.ErrorDefinitionVersion, ticket.ErrorCatalogRevision, ticket.ErrorResolution));
        Assert.Equal((4012, 1, "E_GRIPPER_TIMEOUT"), (ticket.ReportedErrorNumber, ticket.ReportedCatalogRevision, ticket.AlarmCode));
        Assert.StartsWith("[AUTO-ALARM] E_GRIPPER_TIMEOUT", ticket.Title);

        // Unknown code: the ticket is still opened, marked unresolved, raw code kept.
        var unknown = await service.CreateMachineRaisedTicketAsync(new MachineRaisedTicketRequestDto { MachineId = machine.Id, AlarmCode = "ALM-XYZ-999", Title = "x" });
        var unknownTicket = await db.MaintenanceTickets.SingleAsync(t => t.Id == unknown.TicketId);
        Assert.Equal((ErrorResolutionKinds.Unresolved, (Guid?)null, "ALM-XYZ-999"), (unknownTicket.ErrorResolution, unknownTicket.ErrorDefinitionId, unknownTicket.AlarmCode));
    }

    [Fact]
    public async Task RepositoryCreate_ResolvesServerSide_AndIgnoresClientChosenDefinition()
    {
        var factory = TestSupport.NewFactory("errcat-repo");
        var (machine, gripper) = await SeedStationAsync(factory);
        await using var db = factory.CreateDbContext();
        var repository = new MaintenanceTicketRepository(db);

        var created = await repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Kiosk report",
            Status = "Open",
            Priority = "High",
            MachineId = machine.Id,
            OrganizationId = Org,
            AlarmCode = "4012",
            ReportedCatalogRevision = 1,
            ErrorDefinitionId = Guid.NewGuid(),
            ErrorDefinitionVersion = 99,
            ErrorResolution = "Current"   // a body cannot choose these
        });
        Assert.Equal((gripper, 1, ErrorResolutionKinds.CatalogRevision), (created.ErrorDefinitionId, created.ErrorDefinitionVersion, created.ErrorResolution));
        Assert.Equal("4012", created.AlarmCode);   // the raw code as sent

        var read = await new MaintenanceTicketRepository(factory.CreateDbContext()).GetByIdAsync(created.Id);
        Assert.Equal((4012, 1), (read!.ErrorDefinition!.NumericCode, read.ErrorDefinition.Version));

        // No code at all: no resolution.
        var plain = await repository.CreateAsync(new MaintenanceTicket { Title = "No code", Status = "Open", Priority = "Low", OrganizationId = Org });
        Assert.Null(plain.ErrorResolution);
    }

    /// <summary>The same flow on PostgreSQL: query translation (dash-insensitive names, jsonb snapshots) and a number swap.</summary>
    [PostgresFact]
    public async Task Postgres_ImportRenumberAndResolve()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("error_catalog");
        async Task<TicketErrorTemplateImportResultDto> Import(params TicketErrorTemplateDto[] defs)
        {
            await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
            return (TicketErrorTemplateImportResultDto)Assert.IsType<OkObjectResult>((await Templates(db, Org).Import(defs.ToList(), null, default)).Result).Value!;
        }
        Assert.Equal(1, (await Import(Def("E-GRIP-01", 4012), Def("E-VAC-01", 4013))).CatalogRevision);
        Assert.Equal(1, (await Import(Def("E-GRIP-01", 4012), Def("E-VAC-01", 4013))).CatalogRevision);   // no-op
        Assert.Equal(2, (await Import(Def("E-GRIP-01", 4013), Def("E-VAC-01", 4012))).CatalogRevision);   // swap

        await using var check = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        var gripper = (await check.TicketErrorTemplates.IgnoreQueryFilters().SingleAsync(t => t.ErrorCode == "E-GRIP-01")).Id;
        var old = await ErrorCodeResolver.ResolveAsync(check, Org, ErrorReference.From("4012", catalogRevision: 1));
        Assert.Equal((ErrorResolutionKinds.CatalogRevision, gripper, 1), (old.Kind, old.DefinitionId, old.Version));
        var byEnum = await ErrorCodeResolver.ResolveAsync(check, Org, ErrorReference.From("E_GRIP_01"));
        Assert.Equal((ErrorResolutionKinds.Current, gripper, 2), (byEnum.Kind, byEnum.DefinitionId, byEnum.Version));
    }

    [PostgresFact]
    public async Task Postgres_ConcurrentCatalogWrites_AllSucceed_WithConsecutiveRevisions()
    {
        // Every write allocated the next revision as max + 1 before saving: writers at the same moment read the same
        // max and all but one failed on the unique (organization, revision) index. They now queue on the catalog's
        // advisory lock. Creates, updates, deletes and imports of the same catalog, all at once.
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("error_catalog_race");
        Guid edited, deleted;
        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            var seeded = (TicketErrorTemplateImportResultDto)Assert.IsType<OkObjectResult>((await Templates(db, Org)
                .Import(new List<TicketErrorTemplateDto> { Def("E-EDIT-01", 100), Def("E-GONE-01", 101) }, null, default)).Result).Value!;
            Assert.Equal(1, seeded.CatalogRevision);
            edited = (await db.TicketErrorTemplates.IgnoreQueryFilters().SingleAsync(t => t.ErrorCode == "E-EDIT-01")).Id;
            deleted = (await db.TicketErrorTemplates.IgnoreQueryFilters().SingleAsync(t => t.ErrorCode == "E-GONE-01")).Id;
        }

        using var start = new SemaphoreSlim(0);
        async Task<object?> Writer(int i)
        {
            await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
            var templates = Templates(db, Org);
            await db.Database.OpenConnectionAsync();
            await start.WaitAsync();
            return i switch
            {
                0 => (await templates.Update(edited, Def("E-EDIT-01", 100, "Changed at the same moment"), default)).Result,
                1 => await templates.Delete(deleted, default),
                2 => (await templates.Import(new List<TicketErrorTemplateDto> { Def("E-IMP-01", 300), Def("E-IMP-02", 301) }, null, default)).Result,
                _ => (await templates.Create(Def($"E-NEW-{i:D2}", 200 + i), default)).Result
            };
        }
        var writers = Enumerable.Range(0, 10).Select(i => Task.Run(() => Writer(i))).ToList();
        start.Release(writers.Count);
        var results = await Task.WhenAll(writers);

        Assert.All(results, r => Assert.True(r is OkObjectResult or CreatedAtActionResult or NoContentResult, $"refused: {r}"));
        await using var check = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        var revisions = await check.ErrorCatalogRevisions.IgnoreQueryFilters().Where(r => r.OrganizationKey == Org)
            .OrderBy(r => r.Revision).Select(r => r.Revision).ToListAsync();
        Assert.Equal(Enumerable.Range(1, 11), revisions);
        // Every version points at one of those revisions, each definition's versions are consecutive.
        var versions = await check.TicketErrorTemplateVersions.IgnoreQueryFilters().ToListAsync();
        Assert.All(versions, v => Assert.Contains(v.CatalogRevision, revisions));
        Assert.All(versions.GroupBy(v => v.TemplateId), g => Assert.Equal(Enumerable.Range(1, g.Count()), g.Select(v => v.Version).OrderBy(v => v)));
    }
}
