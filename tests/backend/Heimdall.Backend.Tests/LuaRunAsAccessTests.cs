using System.Security.Claims;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.LuaAccess;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Infrastructure.Services.LuaAccess;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Owner decision 2026-11-16: Lua runs under a user identity (the script's last editor, with that user's rights as
/// they are when the run starts), and a script can be granted a right its run-as user lacks through an access request
/// that a manager of the organisation or a platform administrator approves. Evaluated against the policies Program.cs
/// registers.
/// </summary>
public class LuaRunAsAccessTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly IAuthorizationService _authorization;

    public LuaRunAsAccessTests(CustomWebApplicationFactory factory) =>
        _authorization = factory.Services.GetRequiredService<IAuthorizationService>();

    private static readonly Guid LineA = Guid.NewGuid();
    private static readonly Guid LineB = Guid.NewGuid();
    private static readonly Guid Fleet = Guid.NewGuid();
    private static readonly Guid PressA = Guid.NewGuid();
    private static readonly Guid PressA2 = Guid.NewGuid();
    private static readonly Guid TeamA = Guid.NewGuid();

    private sealed class World : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required string DbName { get; init; }
        public required LuaAutomationService Lua { get; init; }
        public required ILuaRunAccessResolver Resolver { get; init; }
        public TestHubContext Hub { get; } = new();

        public AppDbContext Db(string? tenant = null) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName).Options) { CurrentOrganizationId = tenant };

        public LuaAccessRequestService Requests(AppDbContext db) => new(db, Resolver, NullLogger<LuaAccessRequestService>.Instance, Hub, automation: Lua);

        public async Task<LuaScriptRecord> AddScriptAsync(string code, string? runAs = "u-eng", string? org = "org-a")
        {
            var script = new LuaScriptRecord { Name = "job", Code = code, OrganizationId = org, RunAsUserId = runAs, RunAsUserName = runAs == null ? null : "Run As" };
            await using var db = Db();
            db.LuaScripts.Add(script);
            await db.SaveChangesAsync();
            return script;
        }

        public async Task<LuaOwnerRunResult> RunAsync(Guid scriptId, LuaRunOptions? options = null) =>
            (await Lua.RunInOwnerScopeAsync(scriptId, null, TimeSpan.FromSeconds(20), default, options))!;

        public async Task<bool> IsMemberAsync(Guid group, Guid machine)
        {
            await using var db = Db();
            return await db.MachineGroupMemberships.AnyAsync(m => m.GroupId == group && m.MachineId == machine);
        }

        public async Task<bool> InTeamAsync(string userId)
        {
            await using var db = Db();
            return await db.PersonnelGroupMembers.AnyAsync(m => m.PersonnelGroupId == TeamA && m.UserId == userId);
        }

        public async Task ChangeUserAsync(string id, Action<AuthUser> change)
        {
            await using var db = Db();
            change(await db.AuthUsers.SingleAsync(u => u.Id == id));
            await db.SaveChangesAsync();
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static ClaimsPrincipal User(string id, string role, string? org = null) => TestSupport.Caller(org, id, role);

    private async Task<World> CreateAsync()
    {
        var dbName = $"lua-run-as-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IMachineGroupRepository>(sp => new MachineGroupRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<LuaRunAccess>();
        // The task board, so tasks.overview sees the run-as user (as Program.cs wires it).
        services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.TicketTaskLinkService>(sp => new(sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<IMaintenanceTicketRepository>(), new Heimdall.Backend.Api.Services.TaskTracking.ITaskTrackerProvider[] { new Heimdall.Backend.Api.Services.TaskTracking.HeimdallTaskBoardProvider(sp.GetRequiredService<AppDbContext>()) }));
        services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.TaskBoardService>(sp => new(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<Heimdall.Backend.Api.Services.TaskTracking.TicketTaskLinkService>()));
        services.AddScoped<ILuaTaskBoard>(sp => new Heimdall.Backend.Api.Services.TaskTracking.LuaTaskBoardBridge(sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<Heimdall.Backend.Api.Services.TaskTracking.TaskBoardService>(), sp.GetRequiredService<Heimdall.Backend.Api.Services.TaskTracking.TicketTaskLinkService>(),
            access: sp.GetRequiredService<LuaRunAccess>()));
        services.AddScoped<ILuaPlantDataProvider>(sp => new DbPlantDataProvider(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IMachineGroupRepository>(),
            sp.GetRequiredService<IMaintenanceTicketRepository>(), NullLogger<DbPlantDataProvider>.Instance, sp.GetRequiredService<ILuaTaskBoard>(), sp.GetRequiredService<LuaRunAccess>()));
        var resolver = new LuaRunAccessResolver(_authorization);
        services.AddSingleton<ILuaRunAccessResolver>(resolver);
        var provider = services.BuildServiceProvider();
        var world = new World
        {
            Provider = provider,
            DbName = dbName,
            Resolver = resolver,
            Lua = new LuaAutomationService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance)
        };

        await using var db = world.Db();
        db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "Line A" }, new AuthOrganization { Id = "org-b", Name = "Line B" });
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-eng", Name = "Erin Engineer", Email = "erin@factory.test", Role = HeimdallRoles.Engineer },
            new AuthUser { Id = "u-lead-a", Name = "Greta Group Leader", Email = "greta@factory.test", Role = HeimdallRoles.GroupLeader },
            new AuthUser { Id = "u-lead-b", Name = "Bo Group Leader", Email = "bo@factory.test", Role = HeimdallRoles.GroupLeader },
            new AuthUser { Id = "u-mgr-a", Name = "Mona Manager", Email = "mona@factory.test", Role = HeimdallRoles.Manager },
            new AuthUser { Id = "u-root", Name = "Root", Email = "root@factory.test", Role = HeimdallRoles.SystemAdmin });
        db.AuthMembers.AddRange(
            new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-eng" },
            new AuthMember { Id = "m2", OrganizationId = "org-a", UserId = "u-lead-a" },
            new AuthMember { Id = "m3", OrganizationId = "org-b", UserId = "u-lead-b" },
            new AuthMember { Id = "m4", OrganizationId = "org-a", UserId = "u-mgr-a" });
        db.MachineGroups.AddRange(
            new MachineGroup { Id = LineA, Name = "Line A", GroupType = MachineGroupType.Line, OrganizationId = "org-a", MachineIdsJson = "[]" },
            new MachineGroup { Id = LineB, Name = "Line B", GroupType = MachineGroupType.Line, OrganizationId = "org-b", MachineIdsJson = "[]" },
            new MachineGroup { Id = Fleet, Name = "Fleet", GroupType = MachineGroupType.Technological, OrganizationId = null, MachineIdsJson = "[]" });
        db.Machines.AddRange(
            new Machine { Id = PressA, Name = "Press A", OrganizationId = "org-a", Status = "running" },
            new Machine { Id = PressA2, Name = "Press A2", OrganizationId = "org-a", Status = "running" });
        db.PersonnelGroups.Add(new PersonnelGroup { Id = TeamA, Name = "Team A", OrganizationId = "org-a" });
        await db.SaveChangesAsync();
        return world;
    }

    private static string AddToLine => $"return tostring(groupings.add_member('{LineA}', '{PressA}', 'machine'))";
    private static string AddToTeam => $"return tostring(groupings.add_member('{TeamA}', 'u-new', 'user'))";

    // ------------------------------------------------------------------ own rights

    [Fact]
    public async Task ARun_UsesTheRunAsUsersOwnRights_InItsOrganisation()
    {
        await using var w = await CreateAsync();
        // An engineer of org-a may change org-a's machine groups through the API, so the script may too.
        var script = await w.AddScriptAsync(AddToLine);
        var run = await w.RunAsync(script.Id);
        Assert.True(run.Result.Success, run.Result.Error);
        Assert.Equal("true", run.Result.ReturnValue);
        Assert.Equal("Erin Engineer", run.RunAs);
        Assert.True(await w.IsMemberAsync(LineA, PressA));
    }

    [Fact]
    public async Task Tickets_FollowTheRestRules_AssigneeOfTheOrganisation_CanonicalStatus_AndAHistoryEntry()
    {
        // Security review r10 A3-6: tickets.create{assigned_to=} skipped the r9 A-7 assignee check, and tickets.update_status
        // stored any string without a history entry.
        await using var w = await CreateAsync();
        var foreign = await w.RunAsync((await w.AddScriptAsync("local t = tickets.create({ title = 'x', assigned_to = 'u-lead-b' }) return tostring(t ~= nil)")).Id);
        Assert.False(foreign.Result.Success);
        Assert.Contains("assign", foreign.Result.Error, StringComparison.OrdinalIgnoreCase);
        await using (var db = w.Db())
        {
            Assert.Empty(await db.MaintenanceTickets.ToListAsync());
        }
        var own = await w.RunAsync((await w.AddScriptAsync("local t = tickets.create({ title = 'y', assigned_to = 'Greta Group Leader' }) return t.id")).Id);
        Assert.True(own.Result.Success, own.Result.Error);
        var ticketId = own.Result.ReturnValue;

        var bogus = await w.RunAsync((await w.AddScriptAsync($"return tostring(tickets.update_status('{ticketId}', 'bogus', 'n'))")).Id);
        Assert.Equal("false", bogus.Result.ReturnValue);
        var started = await w.RunAsync((await w.AddScriptAsync($"return tostring(tickets.update_status('{ticketId}', 'inprogress', 'on it'))")).Id);
        Assert.Equal("true", started.Result.ReturnValue);
        await using (var db = w.Db())
        {
            var ticket = await db.MaintenanceTickets.SingleAsync();
            Assert.Equal("InProgress", ticket.Status);
            Assert.Contains("\"status\"", ticket.ChangeHistory ?? string.Empty);
            Assert.Contains("Erin Engineer", ticket.ChangeHistory ?? string.Empty);
        }
    }

    [Fact]
    public async Task AScriptWithoutARunAsUser_KeepsTheRestrictedBehaviour()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToLine, runAs: null);
        var run = await w.RunAsync(script.Id);
        Assert.True(run.Result.Success, run.Result.Error);
        Assert.Equal("false", run.Result.ReturnValue);            // organisation-owned groups stay refused
        Assert.Null(run.RunAs);
        Assert.False(await w.IsMemberAsync(LineA, PressA));
    }

    [Fact]
    public async Task AMissingRight_RefusesTheWrite_AndTheRunSaysWhy()
    {
        await using var w = await CreateAsync();
        // Personnel groups need DelegationManagement, which an engineer does not hold.
        var script = await w.AddScriptAsync(AddToTeam);
        var run = await w.RunAsync(script.Id);
        Assert.True(run.Result.Success, run.Result.Error);
        Assert.Equal("false", run.Result.ReturnValue);
        Assert.False(await w.InTeamAsync("u-new"));
        Assert.Contains("[access] personnel_groups.write refused for organisation 'org-a'", run.Result.Output);
        Assert.Contains("File an access request", run.Result.Output);
    }

    // ------------------------------------------------------------------ fail closed

    [Fact]
    public async Task ASuspendedDeletedOrDemotedRunAsUser_FailsTheRunClosed()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToLine);

        await w.ChangeUserAsync("u-eng", u => u.Banned = true);
        var suspended = await w.RunAsync(script.Id);
        Assert.False(suspended.Result.Success);
        Assert.StartsWith(LuaAutomationService.RunRefusedPrefix, suspended.Result.Error);
        Assert.Contains("'Erin Engineer' is suspended", suspended.Result.Error);
        Assert.False(await w.IsMemberAsync(LineA, PressA));
        await using (var db = w.Db())
        {
            var stored = await db.LuaScripts.AsNoTracking().SingleAsync(s => s.Id == script.Id);
            Assert.False(stored.LastExecutionSuccess);
            Assert.Contains("suspended", stored.LastExecutionError);
        }

        // Rights are read when the run starts: a role that lost RemoteExecution no longer runs scripts.
        await w.ChangeUserAsync("u-eng", u => { u.Banned = false; u.Role = HeimdallRoles.Operator; });
        Assert.Contains("no longer holds the RemoteExecution right", (await w.RunAsync(script.Id)).Result.Error);

        // Left the organisation.
        await w.ChangeUserAsync("u-eng", u => u.Role = HeimdallRoles.Engineer);
        await using (var db = w.Db())
        {
            db.AuthMembers.RemoveRange(db.AuthMembers.Where(m => m.UserId == "u-eng"));
            await db.SaveChangesAsync();
        }
        Assert.Contains("is not a member of the script's organisation 'org-a'", (await w.RunAsync(script.Id)).Result.Error);

        // Deleted.
        await using (var db = w.Db())
        {
            db.AuthUsers.Remove(await db.AuthUsers.SingleAsync(u => u.Id == "u-eng"));
            await db.SaveChangesAsync();
        }
        var deleted = await w.RunAsync(script.Id);
        Assert.Contains("no longer exists", deleted.Result.Error);
        Assert.False(await w.IsMemberAsync(LineA, PressA));
    }

    [Fact]
    public async Task AGlobalScript_NeedsAPlantWideRunAsUser()
    {
        await using var w = await CreateAsync();
        var asEngineer = await w.AddScriptAsync($"return tostring(groupings.add_member('{Fleet}', '{PressA}', 'machine'))", runAs: "u-eng", org: null);
        Assert.Contains("has no plant-wide access", (await w.RunAsync(asEngineer.Id)).Result.Error);
        var asRoot = await w.AddScriptAsync($"return tostring(groupings.add_member('{Fleet}', '{PressA}', 'machine'))", runAs: "u-root", org: null);
        Assert.True((await w.RunAsync(asRoot.Id)).Result.Success);
    }

    // ------------------------------------------------------------------ access requests

    private static FileLuaAccessRequest Ask(string right = LuaAccessRights.PersonnelGroupsWrite) =>
        new() { Right = right, Reason = "The rota script adds stand-ins to Team A." };

    [Fact]
    public async Task AGrant_IsUsedAtRunTime_UntilItExpires_IsRevoked_OrTheSourceChanges()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);
        await using var db = w.Db();
        var requests = w.Requests(db);

        var filed = await requests.FileAsync(script.Id, Ask(), User("u-eng", HeimdallRoles.Engineer, "org-a"));
        Assert.Equal(LuaAccessRequestStatus.Pending, filed.Status);
        Assert.False(filed.InForce);
        Assert.Equal("false", (await w.RunAsync(script.Id)).Result.ReturnValue);         // pending is not granted

        var approved = await requests.ApproveAsync(filed.Id, new DecideLuaAccessRequest { Note = "ok for the rota" }, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a"));
        Assert.Equal((LuaAccessRequestStatus.Approved, "u-lead-a", true), (approved.Status, approved.DecidedByUserId, approved.InForce));
        Assert.NotNull(approved.DecidedAt);
        var granted = await w.RunAsync(script.Id);
        Assert.Equal("true", granted.Result.ReturnValue);
        Assert.True(await w.InTeamAsync("u-new"));
        Assert.DoesNotContain("[access]", granted.Result.Output);

        // Revoked.
        await using (var clean = w.Db()) { clean.PersonnelGroupMembers.RemoveRange(clean.PersonnelGroupMembers); await clean.SaveChangesAsync(); }
        var revoked = await requests.RevokeAsync(filed.Id, new DecideLuaAccessRequest { Note = "rota changed" }, User("u-root", HeimdallRoles.SystemAdmin));
        Assert.Equal((LuaAccessRequestStatus.Revoked, false), (revoked.Status, revoked.InForce));
        Assert.Equal("false", (await w.RunAsync(script.Id)).Result.ReturnValue);
        Assert.False(await w.InTeamAsync("u-new"));

        // Granted again with an expiry in the past of the next run.
        var second = await requests.FileAsync(script.Id, Ask(), User("u-eng", HeimdallRoles.Engineer, "org-a"));
        await requests.ApproveAsync(second.Id, new DecideLuaAccessRequest { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a"));
        Assert.Equal("true", (await w.RunAsync(script.Id)).Result.ReturnValue);
        await using (var edit = w.Db())
        {
            (await edit.LuaAccessRequests.SingleAsync(r => r.Id == second.Id)).ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            edit.PersonnelGroupMembers.RemoveRange(edit.PersonnelGroupMembers);
            await edit.SaveChangesAsync();
        }
        Assert.Equal("false", (await w.RunAsync(script.Id)).Result.ReturnValue);         // expired
        db.ChangeTracker.Clear(); // the expiry was edited behind this context's back
        await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.ApproveAsync(second.Id, new DecideLuaAccessRequest { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5) }, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a")));

        // A third grant, then the script is edited into something else: the grant does not follow the new source.
        var third = await requests.FileAsync(script.Id, Ask(), User("u-eng", HeimdallRoles.Engineer, "org-a"));
        await requests.ApproveAsync(third.Id, null, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a"));
        Assert.Equal("true", (await w.RunAsync(script.Id)).Result.ReturnValue);
        await using (var edit = w.Db())
        {
            (await edit.LuaScripts.SingleAsync(s => s.Id == script.Id)).Code = $"return tostring(groupings.add_member('{TeamA}', 'u-someone-else', 'user'))";
            await edit.SaveChangesAsync();
        }
        Assert.Equal("false", (await w.RunAsync(script.Id)).Result.ReturnValue);
        Assert.False(await w.InTeamAsync("u-someone-else"));

        // Every step is in the audit log.
        var actions = await db.AuditLogs.AsNoTracking().Where(a => a.EntityType == nameof(LuaAccessRequest)).Select(a => a.Action).ToListAsync();
        Assert.Equal(3, actions.Count(a => a == "LuaAccessRequestFiled"));
        Assert.Equal(3, actions.Count(a => a == "LuaAccessRequestApproved"));
        Assert.Contains("LuaAccessGrantRevoked", actions);
        Assert.Contains(w.Hub.TestClients.TestClient.LuaAccessRequests, r => r.Status == LuaAccessRequestStatus.Approved);
    }

    [Fact]
    public async Task SavingANewSource_InvalidatesPendingRequestsAndGrants()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);
        await using var db = w.Db();
        var requests = w.Requests(db);
        var grant = await requests.FileAsync(script.Id, Ask(), User("u-eng", HeimdallRoles.Engineer, "org-a"));
        await requests.ApproveAsync(grant.Id, null, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a"));
        // machines.write is already held by the engineer in org-a: no request is needed (409), so only the grant exists.
        var refusedRequest = await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.FileAsync(script.Id, Ask(LuaAccessRights.MachinesWrite + ""), User("u-eng", HeimdallRoles.Engineer, "org-a")));
        Assert.Equal(409, refusedRequest.StatusCode);

        var edited = await w.Lua.UpdateScriptAsync(script.Id, new LuaScriptRecord { Name = "job", Code = "return 'something else'" });
        Assert.NotNull(edited);
        await using var check = w.Db();
        var stored = await check.LuaAccessRequests.AsNoTracking().SingleAsync(r => r.Id == grant.Id);
        Assert.Equal(LuaAccessRequestStatus.Invalidated, stored.Status);
        Assert.Contains(await check.AuditLogs.AsNoTracking().Select(a => a.Action).ToListAsync(), a => a == "LuaAccessRequestInvalidated");

        // A request filed for the old source cannot be approved after the edit either.
        var stale = new LuaAccessRequest
        {
            ScriptId = script.Id,
            ScriptName = "job",
            OrganizationId = "org-a",
            Right = LuaAccessRights.PersonnelGroupsWrite,
            Reason = "old source",
            SourceHash = LuaAccessRights.SourceHash(AddToTeam),
            RequestedByUserId = "u-eng"
        };
        check.LuaAccessRequests.Add(stale);
        await check.SaveChangesAsync();
        var refused = await Assert.ThrowsAsync<LuaAccessRequestException>(() => w.Requests(check).ApproveAsync(stale.Id, null, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a")));
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal(LuaAccessRequestStatus.Invalidated, (await check.LuaAccessRequests.AsNoTracking().SingleAsync(r => r.Id == stale.Id)).Status);
    }

    [Fact]
    public async Task Approval_NeverByTheRequesterOrTheRunAsUser_OnlyByAManagerOfTheOrganisationOrAPlatformAdministrator_AndNeverBeyondTheApproversOwnRights()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);
        await using var db = w.Db();
        var requests = w.Requests(db);
        // Filed by the group leader for a script that runs as the engineer.
        var filed = await requests.FileAsync(script.Id, Ask(), User("u-lead-a", HeimdallRoles.GroupLeader, "org-a"));

        async Task<LuaAccessRequestException> RefusedAsync(string id, string role, string? org) =>
            await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.ApproveAsync(filed.Id, null, User(id, role, org)));

        var self = await RefusedAsync("u-lead-a", HeimdallRoles.GroupLeader, "org-a");
        Assert.Equal((403, true), (self.StatusCode, self.Message.Contains("your own request")));
        var runAs = await RefusedAsync("u-eng", HeimdallRoles.Engineer, "org-a");
        Assert.Contains("runs as you", runAs.Message);
        // A group leader of another organisation: out of scope.
        var outOfScope = await RefusedAsync("u-lead-b", HeimdallRoles.GroupLeader, "org-b");
        Assert.Contains("Only a manager of organisation 'org-a' or a platform administrator", outOfScope.Message);
        // A manager of org-a manages the organisation but holds no DelegationManagement: cannot grant what they lack.
        var beyond = await RefusedAsync("u-mgr-a", HeimdallRoles.Manager, "org-a");
        Assert.Contains("you do not hold it there yourself", beyond.Message);
        Assert.Equal(LuaAccessRequestStatus.Pending, (await db.LuaAccessRequests.AsNoTracking().SingleAsync()).Status);

        // What each of them sees: "awaiting my approval" lists it for the platform administrator only.
        Assert.Empty(await requests.ListAsync("approvals", null, null, User("u-mgr-a", HeimdallRoles.Manager, "org-a")));
        Assert.Empty(await requests.ListAsync("approvals", null, null, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a")));
        var mine = Assert.Single(await requests.ListAsync("mine", null, null, User("u-lead-a", HeimdallRoles.GroupLeader, "org-a")));
        Assert.Equal((false, true), (mine.CanDecide, mine.CannotDecideReason!.Contains("your own request")));
        Assert.Single(await requests.ListAsync("approvals", null, null, User("u-root", HeimdallRoles.SystemAdmin)));
        Assert.Single(await requests.ListAsync("script", script.Id, "pending", User("u-eng", HeimdallRoles.Engineer, "org-a")));

        // Rejection needs the same authority; the requester cancels instead.
        Assert.Equal(403, (await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.RejectAsync(filed.Id, null, User("u-lead-b", HeimdallRoles.GroupLeader, "org-b")))).StatusCode);
        Assert.Equal(403, (await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.CancelAsync(filed.Id, User("u-eng", HeimdallRoles.Engineer, "org-a")))).StatusCode);
        Assert.Equal(LuaAccessRequestStatus.Approved, (await requests.ApproveAsync(filed.Id, null, User("u-root", HeimdallRoles.SystemAdmin))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.ApproveAsync(filed.Id, null, User("u-root", HeimdallRoles.SystemAdmin)))).StatusCode);
    }

    [Fact]
    public async Task Filing_ValidatesTheRight_TheReason_AndDuplicates()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);
        var legacy = await w.AddScriptAsync(AddToTeam, runAs: null);
        await using var db = w.Db();
        var requests = w.Requests(db);
        var engineer = User("u-eng", HeimdallRoles.Engineer, "org-a");

        async Task<int> StatusAsync(Guid id, FileLuaAccessRequest body) =>
            (await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.FileAsync(id, body, engineer))).StatusCode;
        Assert.Equal(400, await StatusAsync(script.Id, new FileLuaAccessRequest { Right = "everything", Reason = "because I need it all" }));
        Assert.Equal(400, await StatusAsync(script.Id, new FileLuaAccessRequest { Right = LuaAccessRights.PersonnelGroupsWrite, Reason = "short" }));
        Assert.Equal(404, await StatusAsync(Guid.NewGuid(), Ask()));
        Assert.Equal(409, await StatusAsync(legacy.Id, Ask()));                                        // no run-as user yet
        Assert.Equal(409, await StatusAsync(script.Id, Ask(LuaAccessRights.MachineGroupsWrite)));      // already held

        var filed = await requests.FileAsync(script.Id, Ask(), engineer);
        Assert.Equal(409, await StatusAsync(script.Id, Ask()));                                        // already pending
        Assert.Equal(LuaAccessRequestStatus.Cancelled, (await requests.CancelAsync(filed.Id, engineer)).Status);
        Assert.Equal(LuaAccessRequestStatus.Pending, (await requests.FileAsync(script.Id, Ask(), engineer)).Status);
    }

    [Fact]
    public async Task Filing_ARightWithAPendingRequest_Answers409_SayingWhoFiledItAndWhen()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);
        var engineer = User("u-eng", HeimdallRoles.Engineer, "org-a");

        async Task<Microsoft.AspNetCore.Mvc.ObjectResult> FileAsync(string? tenant, string right = LuaAccessRights.PersonnelGroupsWrite)
        {
            await using var db = w.Db(tenant);
            var controller = new Heimdall.Backend.Api.Controllers.V1.LuaAccessRequestController(w.Requests(db), _authorization).As(engineer);
            return Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(await controller.File(script.Id, Ask(right), default));
        }
        static System.Text.Json.JsonElement Body(Microsoft.AspNetCore.Mvc.ObjectResult result) =>
            System.Text.Json.JsonSerializer.SerializeToElement(result.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        var created = await FileAsync("org-a");
        Assert.Equal(201, created.StatusCode);
        var filed = Assert.IsType<LuaAccessRequestDto>(created.Value);

        // The second request for the same right: 409 DuplicateEntity, the reason as the message (not the code's generic text).
        var conflict = await FileAsync("org-a");
        Assert.Equal(409, conflict.StatusCode);
        var body = Body(conflict);
        var expected = $"A request for {LuaAccessRights.PersonnelGroupsWrite} on this script is already waiting for a decision: filed by Erin Engineer on "
                       + $"{filed.RequestedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. It can be decided or cancelled, not filed again.";
        Assert.Equal(expected, body.GetProperty("message").GetString());
        Assert.Equal(expected, body.GetProperty("details").GetString());
        Assert.Equal("DuplicateEntity", body.GetProperty("codeName").GetString());
        Assert.Equal((int)Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity, body.GetProperty("code").GetInt32());
        Assert.NotEqual(Heimdall.Contracts.Errors.ApiError.GetDefaultMessage(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity), body.GetProperty("message").GetString());

        // The other refusals of the endpoint carry their reason the same way.
        var held = Body(await FileAsync("org-a", LuaAccessRights.MachineGroupsWrite));
        Assert.Equal($"The script's run-as user 'Erin Engineer' already holds {LuaAccessRights.MachineGroupsWrite} in the script's scope: no grant is needed.", held.GetProperty("message").GetString());
        var unknown = await FileAsync("org-a", "everything");
        Assert.Equal(400, unknown.StatusCode);
        Assert.StartsWith("Unknown right 'everything'.", Body(unknown).GetProperty("message").GetString());

        // A caller whose organisation scope does not show the pending request reads that one waits, not who filed it.
        await using (var move = w.Db())
        {
            (await move.LuaScripts.SingleAsync(s => s.Id == script.Id)).OrganizationId = "org-b";
            await move.SaveChangesAsync();
        }
        var hidden = await FileAsync("org-b");
        Assert.Equal(409, hidden.StatusCode);
        Assert.Equal($"A request for {LuaAccessRights.PersonnelGroupsWrite} on this script is already waiting for a decision.", Body(hidden).GetProperty("message").GetString());
    }

    [Fact]
    public async Task AccessRights_ForAScript_FlagWhatFilingWouldRefuseAsAlreadyHeld()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);
        var legacy = await w.AddScriptAsync(AddToTeam, runAs: null);
        await using var db = w.Db();
        var requests = w.Requests(db);
        var engineer = User("u-eng", HeimdallRoles.Engineer, "org-a");
        var leader = User("u-lead-a", HeimdallRoles.GroupLeader, "org-a");

        // Without a script nothing is held; the rights and their policies are listed as before.
        var plain = await requests.RightsAsync(null);
        Assert.Equal(LuaAccessRights.All, plain.Select(r => r.Right));
        Assert.All(plain, r => Assert.False(r.AlreadyHeld));
        Assert.All(plain, r => Assert.Equal(LuaAccessRules.RequiredPolicy(r.Right), r.RequiredPolicy));

        // The engineer the script runs as holds some rights by role and lacks others.
        var forScript = await requests.RightsAsync(script.Id);
        Assert.True(forScript.Single(r => r.Right == LuaAccessRights.MachineGroupsWrite).AlreadyHeld);
        Assert.False(forScript.Single(r => r.Right == LuaAccessRights.PersonnelGroupsWrite).AlreadyHeld);

        // The flag and the 409 of filing agree for every right.
        foreach (var right in forScript)
        {
            if (right.AlreadyHeld)
            {
                Assert.Equal(409, (await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.FileAsync(script.Id, Ask(right.Right), engineer))).StatusCode);
            }
            else
            {
                await requests.CancelAsync((await requests.FileAsync(script.Id, Ask(right.Right), engineer)).Id, engineer);
            }
        }

        // A pending request is not held; an approved grant is, until the source changes.
        var filed = await requests.FileAsync(script.Id, Ask(), engineer);
        Assert.False((await requests.RightsAsync(script.Id)).Single(r => r.Right == LuaAccessRights.PersonnelGroupsWrite).AlreadyHeld);
        await requests.ApproveAsync(filed.Id, null, leader);
        Assert.True((await requests.RightsAsync(script.Id)).Single(r => r.Right == LuaAccessRights.PersonnelGroupsWrite).AlreadyHeld);
        var refused = await Assert.ThrowsAsync<LuaAccessRequestException>(() => requests.FileAsync(script.Id, Ask(), engineer));
        Assert.Equal((409, $"The script already has {LuaAccessRights.PersonnelGroupsWrite}."), (refused.StatusCode, refused.Message));
        await using (var edit = w.Db())
        {
            (await edit.LuaScripts.SingleAsync(s => s.Id == script.Id)).Code = AddToTeam + " -- edited";
            await edit.SaveChangesAsync();
        }
        Assert.False((await requests.RightsAsync(script.Id)).Single(r => r.Right == LuaAccessRights.PersonnelGroupsWrite).AlreadyHeld);

        // A script without a run-as user holds nothing.
        Assert.All(await requests.RightsAsync(legacy.Id), r => Assert.False(r.AlreadyHeld));
    }

    [Fact]
    public async Task AccessRights_ForAScript_FollowTheScriptReadRule()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToTeam);

        async Task<Microsoft.AspNetCore.Mvc.IActionResult> AskAsync(ClaimsPrincipal caller, string? tenant, Guid? scriptId)
        {
            await using var db = w.Db(tenant);
            return await new Heimdall.Backend.Api.Controllers.V1.LuaAccessRequestController(w.Requests(db), _authorization).As(caller).Rights(scriptId, default);
        }
        static int StatusOf(Microsoft.AspNetCore.Mvc.IActionResult result) => Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(result).StatusCode ?? 200;

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await AskAsync(User("u-eng", HeimdallRoles.Engineer, "org-a"), "org-a", script.Id));
        var rights = Assert.IsAssignableFrom<IReadOnlyList<LuaAccessRightDto>>(ok.Value);
        Assert.Contains(rights, r => r.AlreadyHeld);
        // The wire names the UI reads.
        var json = System.Text.Json.JsonSerializer.Serialize(rights, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"right\":\"machine_groups.write\"", json);
        Assert.Contains("\"requiredPolicy\":", json);
        Assert.Contains("\"alreadyHeld\":true", json);

        // Another organisation does not see the script (404, as GET scripts/{id}); a role that cannot read scripts gets 403.
        Assert.Equal(404, StatusOf(await AskAsync(User("u-lead-b", HeimdallRoles.GroupLeader, "org-b"), "org-b", script.Id)));
        Assert.Equal(404, StatusOf(await AskAsync(User("u-eng", HeimdallRoles.Engineer, "org-a"), "org-a", Guid.NewGuid())));
        Assert.Equal(403, StatusOf(await AskAsync(User("u-op", HeimdallRoles.Operator, "org-a"), "org-a", script.Id)));
        // Without a script the list stays open to every signed-in caller.
        Assert.Equal(200, StatusOf(await AskAsync(User("u-op", HeimdallRoles.Operator, "org-a"), "org-a", null)));
    }

    // ------------------------------------------------------------------ system user for premade scripts

    private static async Task<LuaScriptRecord> AddPremadeAsync(World w, string code, string? runAs = null, string createdBy = "demo-seed", string? org = null)
    {
        var seededAt = DateTimeOffset.UtcNow.AddDays(-3);
        var script = new LuaScriptRecord
        {
            Name = "premade",
            Code = code,
            OrganizationId = org,
            CreatedBy = createdBy,
            CreatedAt = seededAt,
            UpdatedAt = seededAt,
            RunAsUserId = runAs,
            RunAsUserName = runAs == null ? null : "Someone"
        };
        await using var db = w.Db();
        db.LuaScripts.Add(script);
        await db.SaveChangesAsync();
        return script;
    }

    private static async Task<LuaScriptRecord> ReloadAsync(World w, Guid id)
    {
        await using var db = w.Db();
        return await db.LuaScripts.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    [Fact]
    public async Task PremadeScriptsWithoutARunAsUser_AreAssignedTheSystemUser_AndNothingElseIs()
    {
        await using var w = await CreateAsync();
        var premade = await AddPremadeAsync(w, "return 'ok'");
        // "system-seed" marked the bundled example scripts, which nothing ever inserted; it is no seeder's marker now.
        var formerBundled = await AddPremadeAsync(w, "return 'ok'", createdBy: "system-seed");
        var editedPremade = await AddPremadeAsync(w, "return 'ok'", runAs: "u-eng");
        var userAuthored = await AddPremadeAsync(w, "return 'ok'", createdBy: "Erin Engineer", org: "org-a");
        var anonymous = await AddPremadeAsync(w, "return 'ok'", createdBy: null!);
        // Seeded, then rewritten by a caller without an account (before or after this rule): not the shipped script.
        var rewrittenSeed = await AddPremadeAsync(w, "return 'ok'");
        await using (var edit = w.Db())
        {
            var row = await edit.LuaScripts.SingleAsync(s => s.Id == rewrittenSeed.Id);
            row.Code = "return 'something else'";
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await edit.SaveChangesAsync();
        }

        await using (var db = w.Db("org-a")) // the tenant filter of the context is not what selects the rows
        {
            Assert.Equal(1, await LuaPremadeScriptBackfill.ApplyAsync(db));
            Assert.Equal(0, await LuaPremadeScriptBackfill.ApplyAsync(db));
        }

        var seededRow = await ReloadAsync(w, premade.Id);
        Assert.Equal((LuaSystemUser.Id, LuaSystemUser.DisplayName, true), (seededRow.RunAsUserId, seededRow.RunAsUserName, seededRow.RunAsIsSystem));
        Assert.Null((await ReloadAsync(w, formerBundled.Id)).RunAsUserId);
        Assert.Equal(new[] { "demo-seed" }, LuaSystemUser.PremadeCreatedBy);
        Assert.Equal(("u-eng", false), ((await ReloadAsync(w, editedPremade.Id)).RunAsUserId, (await ReloadAsync(w, editedPremade.Id)).RunAsIsSystem));
        Assert.Null((await ReloadAsync(w, userAuthored.Id)).RunAsUserId);
        Assert.Null((await ReloadAsync(w, anonymous.Id)).RunAsUserId);
        Assert.Null((await ReloadAsync(w, rewrittenSeed.Id)).RunAsUserId);

        // A user-authored script without a run-as user keeps the restricted (unenforced) behaviour.
        await using (var db = w.Db())
        {
            Assert.True((await w.Resolver.AdmitAsync(db, await ReloadAsync(w, userAuthored.Id))).Legacy);
            var admitted = await w.Resolver.AdmitAsync(db, await ReloadAsync(w, premade.Id));
            Assert.Equal((false, null, LuaSystemUser.Id, LuaSystemUser.DisplayName), (admitted.Legacy, admitted.Refusal, admitted.Identity?.UserId, admitted.RunAsName));
        }

        // What the UI reads.
        var json = System.Text.Json.JsonSerializer.Serialize(await ReloadAsync(w, premade.Id), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"runAsIsSystem\":true", json);
        Assert.Contains("\"runAsUserName\":\"System\"", json);
        Assert.Contains("\"runAsIsSystem\":false", System.Text.Json.JsonSerializer.Serialize(await ReloadAsync(w, userAuthored.Id), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task TheSystemUser_HoldsTicketAndTaskWritesEverywhere_AndNothingElse()
    {
        await using var w = await CreateAsync();
        // Even an account with the system user's id and an administrator role is not what the system user is.
        await using (var seed = w.Db())
        {
            seed.AuthUsers.Add(new AuthUser { Id = LuaSystemUser.Id, Name = "Impostor", Email = "impostor@factory.test", Role = HeimdallRoles.SystemAdmin, Banned = true });
            await seed.SaveChangesAsync();
        }
        await using var db = w.Db();
        var (system, suspended) = await w.Resolver.ResolveUserAsync(db, LuaSystemUser.Id);
        Assert.False(suspended);
        Assert.Equal((LuaSystemUser.Id, "System", "system"), (system!.UserId, system.UserName, system.Role));
        Assert.Equal(
            new[] { AuthorizationPolicies.MaintenanceOperations, AuthorizationPolicies.PlantWideAccess, AuthorizationPolicies.RemoteExecution }.OrderBy(p => p),
            system.Policies.OrderBy(p => p));
        Assert.Null(LuaAccessRules.RunRefusal(system, null));
        Assert.Null(LuaAccessRules.RunRefusal(system, "org-a"));
        foreach (var organization in new[] { null, "org-a", "org-b" })
        {
            Assert.True(LuaAccessRules.Holds(system, LuaAccessRights.TicketsWrite, organization));
            Assert.True(LuaAccessRules.Holds(system, LuaAccessRights.TasksWrite, organization));
            Assert.False(LuaAccessRules.Holds(system, LuaAccessRights.MachinesWrite, organization));
            Assert.False(LuaAccessRules.Holds(system, LuaAccessRights.MachineGroupsWrite, organization));
            Assert.False(LuaAccessRules.Holds(system, LuaAccessRights.PersonnelGroupsWrite, organization));
        }
        // It decides nobody's access requests.
        var request = new LuaAccessRequest { Right = LuaAccessRights.TicketsWrite, OrganizationId = "org-a", RequestedByUserId = "u-eng" };
        Assert.NotNull(LuaAccessRequestService.ApprovalRefusal(system, request, "u-eng"));

        // A run: enforced as "System"; a ticket is created, a machine-group change is refused and says why.
        var ticketing = await AddPremadeAsync(w, $"local t = tickets.create({{ title = 'threshold', machine_id = '{PressA}', priority = 'High' }}) return tostring(t ~= nil)", runAs: LuaSystemUser.Id);
        var grouping = await AddPremadeAsync(w, $"return tostring(groupings.add_member('{Fleet}', '{PressA}', 'machine'))", runAs: LuaSystemUser.Id);
        var created = await w.RunAsync(ticketing.Id);
        Assert.True(created.Result.Success, created.Result.Error);
        Assert.Equal(("true", "System"), (created.Result.ReturnValue, created.RunAs));
        Assert.Equal(1, await db.MaintenanceTickets.IgnoreQueryFilters().CountAsync(t => t.Title == "threshold"));
        var refused = await w.RunAsync(grouping.Id);
        Assert.Equal("false", refused.Result.ReturnValue);
        Assert.Contains("[access]", refused.Result.Output);
        Assert.Contains("run-as user 'System' (role system)", refused.Result.Output);
        Assert.False(await w.IsMemberAsync(Fleet, PressA));

        // The request dialog and filing agree for a premade script too.
        var rights = await w.Requests(db).RightsAsync(ticketing.Id);
        Assert.Equal(new[] { LuaAccessRights.TasksWrite, LuaAccessRights.TicketsWrite }, rights.Where(r => r.AlreadyHeld).Select(r => r.Right).OrderBy(r => r));
    }

    [Fact]
    public async Task SavingAPremadeScript_MakesItRunAsTheEditor_AndNobodyCanPickTheSystemUser()
    {
        await using var w = await CreateAsync();
        var http = new Microsoft.AspNetCore.Http.HttpContextAccessor();
        var service = new LuaAutomationService(w.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance, httpContextAccessor: http);
        void SignIn(string userId, string role, string? scope)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = User(userId, role, scope) };
            context.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = scope ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
            http.HttpContext = context;
        }
        LuaScriptRecord Payload(LuaScriptRecord from, string code) => new()
        {
            Name = from.Name,
            Code = code,
            TriggerType = from.TriggerType,
            IsActive = true,
            RunAsUserId = LuaSystemUser.Id,
            RunAsUserName = LuaSystemUser.DisplayName,
            CreatedBy = "demo-seed"
        };

        // A person saves a premade script: it runs as that person from then on (the "last editor" rule), even unchanged.
        var premade = await AddPremadeAsync(w, "return 'ok'", runAs: LuaSystemUser.Id);
        SignIn("u-root", HeimdallRoles.SystemAdmin, null);
        var saved = await service.UpdateScriptAsync(premade.Id, Payload(premade, "return 'ok'"));
        Assert.Equal(("u-root", "Root", false), (saved!.RunAsUserId, saved.RunAsUserName, saved.RunAsIsSystem));
        // The backfill never takes it back.
        await using (var db = w.Db()) Assert.Equal(0, await LuaPremadeScriptBackfill.ApplyAsync(db));
        Assert.Equal("u-root", (await ReloadAsync(w, premade.Id)).RunAsUserId);

        // A normal user cannot pick the system user: the payload's run-as fields and created_by are ignored on create and update.
        SignIn("u-eng", HeimdallRoles.Engineer, "org-a");
        var created = await service.CreateScriptAsync(Payload(premade, "return 1"), "Erin Engineer");
        Assert.Equal(("u-eng", false, "Erin Engineer", "org-a"), (created.RunAsUserId, created.RunAsIsSystem, created.CreatedBy, created.OrganizationId));
        var updated = await service.UpdateScriptAsync(created.Id, Payload(created, "return 2"));
        Assert.Equal(("u-eng", false), (updated!.RunAsUserId, updated.RunAsIsSystem));
        Assert.False(LuaSystemUser.IsPremade(await ReloadAsync(w, created.Id)));

        // A caller without an account: saving a premade script unchanged leaves it with the system user; a new source
        // is not the shipped script any more and loses it (restricted behaviour), it is never kept under "System".
        var other = await AddPremadeAsync(w, "return 'ok'", runAs: LuaSystemUser.Id);
        http.HttpContext = null;
        Assert.True((await service.UpdateScriptAsync(other.Id, Payload(other, "return 'ok'")))!.RunAsIsSystem);
        var rewritten = await service.UpdateScriptAsync(other.Id, Payload(other, $"return tostring(groupings.add_member('{Fleet}', '{PressA}', 'machine'))"));
        Assert.Equal((null, null, false), (rewritten!.RunAsUserId, rewritten.RunAsUserName, rewritten.RunAsIsSystem));
        // created_by still says premade, but the row is no longer as seeded: the backfill does not hand edited code to the system user.
        await using (var db = w.Db()) Assert.Equal(0, await LuaPremadeScriptBackfill.ApplyAsync(db));
    }

    [PostgresFact]
    public async Task Postgres_TheBackfill_AssignsTheSystemUserToSeededRowsOnly()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("lua_system_user");
        await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        // As the demo seeder writes them: created_at = updated_at, created_by 'demo-seed', no organisation.
        var seededAt = new DateTimeOffset(2026, 11, 10, 8, 0, 0, 123, TimeSpan.Zero);
        LuaScriptRecord Row(string name, string? createdBy, string? runAs = null, bool saved = false) => new()
        {
            Name = name,
            Code = "return 1",
            CreatedBy = createdBy,
            RunAsUserId = runAs,
            CreatedAt = seededAt,
            UpdatedAt = saved ? seededAt.AddHours(2) : seededAt
        };
        db.LuaScripts.AddRange(Row("seeded", "demo-seed"), Row("former bundled marker", "system-seed"), Row("seeded, saved by a person", "demo-seed", runAs: "u-eng", saved: true),
            Row("seeded, rewritten without an account", "demo-seed", saved: true), Row("user-authored", "Erin Engineer"), Row("no author", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(1, await LuaPremadeScriptBackfill.ApplyAsync(db));
        Assert.Equal(0, await LuaPremadeScriptBackfill.ApplyAsync(db));
        db.ChangeTracker.Clear();
        var runAs = await db.LuaScripts.AsNoTracking().ToDictionaryAsync(s => s.Name, s => s.RunAsUserId);
        Assert.Equal(LuaSystemUser.Id, runAs["seeded"]);
        Assert.Null(runAs["former bundled marker"]);
        Assert.Equal("u-eng", runAs["seeded, saved by a person"]);
        Assert.Null(runAs["seeded, rewritten without an account"]);
        Assert.Null(runAs["user-authored"]);
        Assert.Null(runAs["no author"]);
        Assert.Equal(seededAt, (await db.LuaScripts.AsNoTracking().SingleAsync(s => s.Name == "seeded")).UpdatedAt); // the backfill is not a save
    }

    [PostgresFact]
    public async Task Postgres_OneOpenRequestPerScriptAndRight_AndAStaleGrantMakesRoomForANewRequest()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("lua_access");
        await scratch.CreateAuthTablesAsync();
        await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-eng", Name = "Erin Engineer", Email = "erin@factory.test", Role = HeimdallRoles.Engineer },
            new AuthUser { Id = "u-root", Name = "Root", Email = "root@factory.test", Role = HeimdallRoles.SystemAdmin });
        db.AuthOrganizations.Add(new AuthOrganization { Id = "org-a", Name = "Line A" });
        await db.SaveChangesAsync();
        db.AuthMembers.Add(new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-eng", Role = "member" });
        var script = new LuaScriptRecord { Name = "job", Code = "return 1", OrganizationId = "org-a", RunAsUserId = "u-eng" };
        db.LuaScripts.Add(script);
        await db.SaveChangesAsync();
        var requests = new LuaAccessRequestService(db, new LuaRunAccessResolver(_authorization), NullLogger<LuaAccessRequestService>.Instance);
        var engineer = User("u-eng", HeimdallRoles.Engineer, "org-a");

        var first = await requests.FileAsync(script.Id, Ask(), engineer);
        // The index refuses a second open row whatever the service checked (two filings at the same time).
        db.LuaAccessRequests.Add(new LuaAccessRequest { ScriptId = script.Id, Right = first.Right, Reason = "duplicate", SourceHash = "x", RequestedByUserId = "u-eng" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        await requests.ApproveAsync(first.Id, null, User("u-root", HeimdallRoles.SystemAdmin));
        // The source changes behind the grant: the stale grant is closed and the new request stored in one save.
        (await db.LuaScripts.SingleAsync(s => s.Id == script.Id)).Code = "return 2";
        await db.SaveChangesAsync();
        var second = await requests.FileAsync(script.Id, Ask(), engineer);
        Assert.Equal(LuaAccessRequestStatus.Pending, second.Status);
        Assert.Equal(LuaAccessRequestStatus.Invalidated, (await db.LuaAccessRequests.AsNoTracking().SingleAsync(r => r.Id == first.Id)).Status);
    }

    // ------------------------------------------------------------------ targets

    [Fact]
    public async Task AScheduledRun_IsConfinedToItsDeclaredTargets()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync($$"""
            local seen = #machines.list()
            local other = machines.get('{{PressA2}}')
            local a = machines.update_status('{{PressA}}', 'maintenance', '')
            local b = machines.update_status('{{PressA2}}', 'maintenance', '')
            local g = groupings.add_member('{{LineA}}', '{{PressA}}', 'machine')
            return table.concat({ tostring(seen), tostring(other), tostring(a), tostring(b), tostring(g) }, '|')
            """);

        // Confined to Press A: the other station is neither listed, readable nor writable, and no group is a target.
        var confined = await w.RunAsync(script.Id, new LuaRunOptions(null, new[] { PressA.ToString() }, Array.Empty<string>()));
        Assert.True(confined.Result.Success, confined.Result.Error);
        Assert.Equal("1|nil|true|false|false", confined.Result.ReturnValue);
        Assert.Contains("outside the schedule's targets", confined.Result.Output);
        await using (var db = w.Db())
        {
            Assert.Equal("maintenance", (await db.Machines.AsNoTracking().SingleAsync(m => m.Id == PressA)).Status);
            Assert.Equal("running", (await db.Machines.AsNoTracking().SingleAsync(m => m.Id == PressA2)).Status);
        }

        // Without targets the run is not confined.
        var free = await w.RunAsync(script.Id);
        Assert.Equal("2|", ((string)free.Result.ReturnValue!)[..2]);
        Assert.EndsWith("|true|true|true", (string)free.Result.ReturnValue!);
    }

    // ------------------------------------------------------------------ rules

    [Fact]
    public void Rules_MirrorTheRestApi()
    {
        LuaRunIdentity Identity(IEnumerable<string> policies, params string[] organizations) => new()
        {
            UserId = "u",
            UserName = "U",
            Role = "x",
            Policies = new HashSet<string>(policies),
            OrganizationIds = new HashSet<string>(organizations)
        };
        var engineer = Identity(new[] { AuthorizationPolicies.RemoteExecution, AuthorizationPolicies.EndpointConfigManagement, AuthorizationPolicies.MaintenanceOperations }, "org-a");
        Assert.True(LuaAccessRules.Holds(engineer, LuaAccessRights.MachineGroupsWrite, "org-a"));
        Assert.False(LuaAccessRules.Holds(engineer, LuaAccessRights.MachineGroupsWrite, "org-b"));
        Assert.False(LuaAccessRules.Holds(engineer, LuaAccessRights.MachineGroupsWrite, null));          // platform-managed groups
        Assert.False(LuaAccessRules.Holds(engineer, LuaAccessRights.PersonnelGroupsWrite, "org-a"));
        Assert.False(LuaAccessRules.Holds(engineer, "anything.else", "org-a"));

        var engineeringAdmin = Identity(new[] { AuthorizationPolicies.EndpointConfigManagement, AuthorizationPolicies.EngineeringAdministration }, "org-a");
        Assert.True(LuaAccessRules.Holds(engineeringAdmin, LuaAccessRights.MachineGroupsWrite, null));
        Assert.False(LuaAccessRules.Holds(engineeringAdmin, LuaAccessRights.MachinesWrite, null));       // global rows are read-only for tenants

        var director = Identity(new[] { AuthorizationPolicies.PlantWideAccess, AuthorizationPolicies.EndpointConfigManagement, AuthorizationPolicies.RemoteExecution });
        Assert.True(LuaAccessRules.Holds(director, LuaAccessRights.MachineGroupsWrite, "org-b"));
        Assert.Null(LuaAccessRules.RunRefusal(director, null));
        Assert.NotNull(LuaAccessRules.RunRefusal(engineer, "org-b"));

        var access = new LuaRunAccess();
        Assert.True(access.Allows(LuaAccessRights.PersonnelGroupsWrite, "org-b"));                         // not enforced
        access.Enforce(engineer, "org-a", new[] { LuaAccessRights.PersonnelGroupsWrite });
        Assert.True(access.Allows(LuaAccessRights.PersonnelGroupsWrite, "org-a"));                         // the grant, in the script's scope
        Assert.False(access.Allows(LuaAccessRights.PersonnelGroupsWrite, "org-b"));                        // not beyond it
        Assert.False(access.Allows(LuaAccessRights.PersonnelGroupsWrite, null));
        Assert.Equal(2, access.Refusals.Count);
    }

    // ------------------------------------------------------------------ dry runs (defect 18 of the Lua reference)

    private async Task<Heimdall.Shared.Lua.Core.LuaExecutionResult> DryRunAsync(World w, Guid scriptId) =>
        (await w.Lua.RunScriptAsync(scriptId, null, dryRun: true))!;

    [Fact]
    public async Task ADryRun_RecordsAWriteTheRealRunWouldRefuse_AsFailing()
    {
        await using var w = await CreateAsync();
        var team = await DryRunAsync(w, (await w.AddScriptAsync(AddToTeam)).Id);    // an engineer lacks personnel_groups.write
        Assert.True(team.Success, team.Error);
        var refused = Assert.Single(team.RecordedWrites);
        Assert.False(refused.WouldSucceed);
        Assert.Contains("personnel_groups.write refused for organisation 'org-a'", refused.Reason);
        Assert.Equal("false", team.ReturnValue);                                    // answers what the real run answers
        Assert.Contains("[access] personnel_groups.write refused", team.Output);

        var line = await DryRunAsync(w, (await w.AddScriptAsync(AddToLine)).Id);    // org-a's line: allowed
        var allowed = Assert.Single(line.RecordedWrites);
        Assert.True(allowed.WouldSucceed);
        Assert.Null(allowed.Reason);
        Assert.False(await w.IsMemberAsync(LineA, PressA));                         // still not applied
    }

    [Fact]
    public async Task ADryRun_OfAScriptWhoseRunAsUserMayNotRun_IsRefusedLikeTheRealRun()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync(AddToLine);
        await w.ChangeUserAsync("u-eng", u => u.Banned = true);
        var dry = await DryRunAsync(w, script.Id);
        Assert.False(dry.Success);
        Assert.StartsWith(LuaAutomationService.RunRefusedPrefix, dry.Error);
    }

    [Fact]
    public async Task ADryRun_KnowsTheRunAsUser_ForTheTaskOverview()
    {
        await using var w = await CreateAsync();
        var script = await w.AddScriptAsync("local o = tasks.overview({ scope = 'mine' }); return tostring(o ~= nil)");
        Assert.Equal("true", (await w.RunAsync(script.Id)).Result.ReturnValue);   // the real run
        Assert.Equal("true", (await DryRunAsync(w, script.Id)).ReturnValue);
    }

    // ------------------------------------------------------------------ runs a tenant starts (security review r9, D-2)

    private static readonly Guid SharedPress = Guid.NewGuid();

    /// <summary>The automation service as a request of <paramref name="tenant"/> (null: a platform administrator) sees it.</summary>
    private static LuaAutomationService AsRequest(World w, string? tenant, string userId, string role)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = User(userId, role, tenant) };
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = tenant ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
        return new LuaAutomationService(w.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance,
            httpContextAccessor: new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });
    }

    private static async Task<string?> StatusAsync(World w, Guid machineId)
    {
        await using var db = w.Db();
        return (await db.Machines.SingleAsync(m => m.Id == machineId)).Status;
    }

    private static async Task AddSharedPressAsync(World w)
    {
        await using var db = w.Db();
        db.Machines.Add(new Machine { Id = SharedPress, Name = "Shared press", OrganizationId = null, Status = "running" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AGlobalScript_RunByATenant_WritesOnlyTheTenantsRows_WhateverItsRunAsUserMayDo()
    {
        await using var w = await CreateAsync();
        await AddSharedPressAsync(w);
        // A global script runs as a platform administrator (plant-wide rights everywhere).
        var script = await w.AddScriptAsync("return tostring(machines.update_status(machine_id, 'decommissioned'))", runAs: "u-root", org: null);
        var tenant = AsRequest(w, "org-a", "u-eng", HeimdallRoles.Engineer);

        var shared = await tenant.RunScriptAsync(script.Id, new Dictionary<string, object?> { ["machine_id"] = SharedPress.ToString() });
        Assert.NotNull(shared);
        Assert.Equal("false", shared!.ReturnValue);
        Assert.Contains("outside this run's write scope", shared.Output);
        Assert.Equal("running", await StatusAsync(w, SharedPress));

        // The dry run says the same.
        var dry = await tenant.RunScriptAsync(script.Id, new Dictionary<string, object?> { ["machine_id"] = SharedPress.ToString() }, dryRun: true);
        Assert.False(Assert.Single(dry!.RecordedWrites).WouldSucceed);

        // Ad-hoc code of the tenant: the same scope.
        var adHoc = await tenant.TestExecuteAsync($"return tostring(machines.update_status('{SharedPress}', 'decommissioned'))", dryRun: false);
        Assert.Equal("false", adHoc.ReturnValue);
        Assert.Equal("running", await StatusAsync(w, SharedPress));

        // The tenant's own station: inside the scope.
        var own = await tenant.RunScriptAsync(script.Id, new Dictionary<string, object?> { ["machine_id"] = PressA.ToString() });
        Assert.Equal("true", own!.ReturnValue);
        Assert.Equal("decommissioned", await StatusAsync(w, PressA));

        // A platform administrator's run of the same script changes the shared station.
        var platform = await AsRequest(w, null, "u-root", HeimdallRoles.SystemAdmin)
            .RunScriptAsync(script.Id, new Dictionary<string, object?> { ["machine_id"] = SharedPress.ToString() });
        Assert.Equal("true", platform!.ReturnValue);
        Assert.Equal("decommissioned", await StatusAsync(w, SharedPress));
    }

    [Fact]
    public async Task AGlobalUiAction_InvokedByATenantUser_WritesNoSharedRow()
    {
        await using var w = await CreateAsync();
        await AddSharedPressAsync(w);
        await using (var db = w.Db())
        {
            db.LuaScripts.Add(new LuaScriptRecord
            {
                Name = "retire",
                OrganizationId = null,
                RunAsUserId = "u-root",
                RunAsUserName = "Root",
                IsActive = true,
                TriggerType = LuaScriptTriggerType.UiExtension,
                Code = $@"ui.register_action({{ id = 'd2.retire', title = 'Retire', target = 'machine', handler = function(ctx)
  return tostring(machines.update_status('{SharedPress}', 'decommissioned'))
end }})"
            });
            await db.SaveChangesAsync();
        }

        var result = await AsRequest(w, "org-a", "u-op", HeimdallRoles.Operator).InvokeUiActionAsync("d2.retire");
        Assert.NotNull(result);
        Assert.Equal("false", result!.ReturnValue);
        Assert.Equal("running", await StatusAsync(w, SharedPress));
    }

    [Fact]
    public async Task ATenant_FeedsTelemetry_OnlyForItsOwnStations()
    {
        await using var w = await CreateAsync();
        await AddSharedPressAsync(w);
        var tenant = AsRequest(w, "org-a", "u-eng", HeimdallRoles.Engineer);
        var script = await w.AddScriptAsync("return 'seen'", runAs: "u-root", org: null);
        await using (var db = w.Db())
        {
            (await db.LuaScripts.SingleAsync(s => s.Id == script.Id)).TriggerType = LuaScriptTriggerType.TelemetryChange;
            (await db.LuaScripts.SingleAsync(s => s.Id == script.Id)).IsActive = true;
            await db.SaveChangesAsync();
        }
        Assert.Empty(await tenant.EvaluateTelemetryChangeAsync(SharedPress.ToString(), "temp", 99));
        Assert.Single(await tenant.EvaluateTelemetryChangeAsync(PressA.ToString(), "temp", 21));
    }
}
