using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking.Mentions;

/// <summary>
/// The mention registry: one <see cref="ITaskMentionResolver"/> per <see cref="TaskMentionKinds"/> kind. Stations,
/// controllers, tickets, inventory and users are searched through the global search (<see cref="IGlobalSearchService"/>,
/// its ranking and typo tolerance); tasks, machine groups and personnel groups by name.
/// </summary>
public static class TaskMentionResolvers
{
    /// <summary>The registry for one request (its tenant-scoped context).</summary>
    public static IReadOnlyList<ITaskMentionResolver> Create(AppDbContext db, IGlobalSearchService? search = null)
    {
        var global = search ?? new GlobalSearchService(db);
        var people = new TaskBoardPeople(db);
        return new ITaskMentionResolver[]
        {
            new UserMentionResolver(db, people, global),
            new TicketMentionResolver(db, global),
            new MachineMentionResolver(db, global),
            new PartMentionResolver(db, global),
            new TaskMentionResolver(db),
            new ClientMentionResolver(db, global),
            new MachineGroupMentionResolver(db),
            new PersonnelGroupMentionResolver(db)
        };
    }
}

/// <summary>A row a GUID-keyed resolver reads: id, name, a second line and the owning organization.</summary>
public sealed class TaskMentionRow
{
    public Guid Id { get; init; }
    public string Label { get; init; } = string.Empty;
    public string? Detail { get; init; }
    public string? OrganizationId { get; init; }
}

/// <summary>
/// A resolver over a GUID-keyed, organization-owned table. Visibility comes from the tenant-scoped context (query
/// filters); a target is accepted for a task when it has no organization or the task's one.
/// </summary>
public abstract class EntityMentionResolver : ITaskMentionResolver
{
    public abstract string Kind { get; }

    /// <summary>The visible rows of the kind.</summary>
    protected abstract IQueryable<TaskMentionRow> Rows();

    /// <summary>The web path of a target, when the backend knows one.</summary>
    protected virtual string? Url(TaskMentionRow row) => null;

    public async Task<IReadOnlyDictionary<string, TaskMentionTarget>> ResolveAsync(IReadOnlyCollection<string> ids, string? taskOrganizationId,
        CancellationToken cancellationToken = default)
    {
        var guids = ids.Select(i => Guid.TryParse(i, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().ToList();
        if (guids.Count == 0) return new Dictionary<string, TaskMentionTarget>();
        var organization = string.IsNullOrEmpty(taskOrganizationId) ? null : taskOrganizationId;
        var rows = await Rows().Where(r => guids.Contains(r.Id) && (r.OrganizationId == null || r.OrganizationId == organization))
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id.ToString("D"), r => new TaskMentionTarget(r.Id.ToString("D"), Label(r.Label, r.Id), Url(r)));
    }

    public virtual async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        var text = query.Trim().ToLower();
        if (text.Length == 0) return Array.Empty<TaskMentionCandidate>();
        var rows = await Rows()
            .Where(r => r.Label.ToLower().Contains(text) || (r.Detail != null && r.Detail.ToLower().Contains(text)))
            .OrderBy(r => r.Label).ThenBy(r => r.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return rows.Select(r => new TaskMentionCandidate(Kind, r.Id.ToString("D"), Label(r.Label, r.Id), r.Detail, Url(r),
            r.Label.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.5)).ToList();
    }

    /// <summary>A name that fits a mention label (never empty).</summary>
    protected static string Label(string? name, Guid id)
    {
        var label = string.IsNullOrWhiteSpace(name) ? id.ToString("D") : name.Trim();
        return label.Length > TaskMentions.MaxLabelLength ? label[..TaskMentions.MaxLabelLength] : label;
    }
}

/// <summary>Searches one kind of the global search and maps its hits.</summary>
internal static class GlobalSearchMentions
{
    public static async Task<GlobalSearchResponse> SearchAsync(IGlobalSearchService search, string kind, string query, int limit,
        CancellationToken cancellationToken) =>
        await search.SearchAsync(new GlobalSearchQuery
        {
            Text = query,
            Kinds = new[] { kind },
            Limit = limit,
            CanSearchUsers = kind == SearchKinds.Users
        }, cancellationToken);
}

/// <summary>Stations (<see cref="TaskMentionKinds.Machine"/>).</summary>
internal sealed class MachineMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    private readonly IGlobalSearchService _search;
    public MachineMentionResolver(AppDbContext db, IGlobalSearchService search) { _db = db; _search = search; }
    public override string Kind => TaskMentionKinds.Machine;

    protected override IQueryable<TaskMentionRow> Rows() => _db.Machines.AsNoTracking()
        .Select(m => new TaskMentionRow { Id = m.Id, Label = m.DisplayName ?? m.Name, Detail = m.Name, OrganizationId = m.OrganizationId });

    public override async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default)
        => (await GlobalSearchMentions.SearchAsync(_search, SearchKinds.Stations, query, limit, cancellationToken)).Stations
            .Select(h => new TaskMentionCandidate(Kind, h.Id.ToString("D"), Label(h.DisplayName ?? h.Name, h.Id),
                string.Join(" · ", new[] { h.Name, h.MachineType, h.Status }.Where(s => !string.IsNullOrWhiteSpace(s))), null, h.Score))
            .ToList();
}

/// <summary>Inventory items that are not stations (<see cref="TaskMentionKinds.Part"/>).</summary>
internal sealed class PartMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    private readonly IGlobalSearchService _search;
    public PartMentionResolver(AppDbContext db, IGlobalSearchService search) { _db = db; _search = search; }
    public override string Kind => TaskMentionKinds.Part;

    protected override IQueryable<TaskMentionRow> Rows() => _db.InventoryItems.AsNoTracking().Where(i => !(i is Machine))
        .Select(i => new TaskMentionRow { Id = i.Id, Label = i.DisplayName ?? i.Name, Detail = i.Name, OrganizationId = i.OrganizationId });

    public override async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default)
        => (await GlobalSearchMentions.SearchAsync(_search, SearchKinds.Inventory, query, limit, cancellationToken)).Inventory
            .Select(h => new TaskMentionCandidate(Kind, h.Id.ToString("D"), Label(h.DisplayName ?? h.Name, h.Id),
                string.Join(" · ", new[] { h.ItemType, h.SerialNumber, h.StorageLocation ?? h.MachineName }.Where(s => !string.IsNullOrWhiteSpace(s))), null, h.Score))
            .ToList();
}

/// <summary>Client PCs / controllers (<see cref="TaskMentionKinds.Client"/>).</summary>
internal sealed class ClientMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    private readonly IGlobalSearchService _search;
    public ClientMentionResolver(AppDbContext db, IGlobalSearchService search) { _db = db; _search = search; }
    public override string Kind => TaskMentionKinds.Client;

    protected override IQueryable<TaskMentionRow> Rows() => _db.ClientPcs.AsNoTracking()
        .Select(c => new TaskMentionRow { Id = c.Id, Label = c.Hostname ?? c.Name, Detail = c.IpAddress, OrganizationId = c.OrganizationId });

    public override async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default)
        => (await GlobalSearchMentions.SearchAsync(_search, SearchKinds.Controllers, query, limit, cancellationToken)).Controllers
            .Select(h => new TaskMentionCandidate(Kind, h.Id.ToString("D"), Label(h.Hostname ?? h.Name, h.Id),
                string.Join(" · ", new[] { h.IpAddress, h.StationName }.Where(s => !string.IsNullOrWhiteSpace(s))), null, h.Score))
            .ToList();
}

/// <summary>Maintenance tickets (<see cref="TaskMentionKinds.Ticket"/>); the label is the ticket number.</summary>
internal sealed class TicketMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    private readonly IGlobalSearchService _search;
    public TicketMentionResolver(AppDbContext db, IGlobalSearchService search) { _db = db; _search = search; }
    public override string Kind => TaskMentionKinds.Ticket;

    protected override IQueryable<TaskMentionRow> Rows() => _db.MaintenanceTickets.AsNoTracking()
        .Select(t => new TaskMentionRow { Id = t.Id, Label = t.TicketNumber ?? t.Title, Detail = t.Title, OrganizationId = t.OrganizationId });

    public override async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default)
        => (await GlobalSearchMentions.SearchAsync(_search, SearchKinds.Tickets, query, limit, cancellationToken)).Tickets
            .Select(h => new TaskMentionCandidate(Kind, h.Id.ToString("D"), Label(string.IsNullOrEmpty(h.TicketNumber) ? h.Title : h.TicketNumber, h.Id),
                string.Join(" · ", new[] { h.Title, h.Status, h.StationName }.Where(s => !string.IsNullOrWhiteSpace(s))), null, h.Score))
            .ToList();
}

/// <summary>Board tasks (<see cref="TaskMentionKinds.Task"/>); the label is the task key; the URL opens it on the board.</summary>
internal sealed class TaskMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    public TaskMentionResolver(AppDbContext db) { _db = db; }
    public override string Kind => TaskMentionKinds.Task;

    protected override IQueryable<TaskMentionRow> Rows() => _db.TaskBoardTasks.AsNoTracking()
        .Select(t => new TaskMentionRow { Id = t.Id, Label = t.TaskKey ?? t.Title, Detail = t.Title, OrganizationId = t.OrganizationId });

    protected override string? Url(TaskMentionRow row) => TaskMentions.Url(Kind, row.Id.ToString("D"));
}

/// <summary>
/// Machine groups (<see cref="TaskMentionKinds.MachineGroup"/>). The table has no query filter (every signed-in user
/// reads every group), so the tenant rule of the other kinds is applied here: platform-managed groups and those of the
/// caller's organization (platform administrators: all), the only ones a task of the caller may name anyway.
/// </summary>
internal sealed class MachineGroupMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    public MachineGroupMentionResolver(AppDbContext db) { _db = db; }
    public override string Kind => TaskMentionKinds.MachineGroup;

    protected override IQueryable<TaskMentionRow> Rows()
    {
        var scope = _db.CurrentOrganizationId;
        return _db.MachineGroups.AsNoTracking()
            .Where(g => scope == null || g.OrganizationId == null || g.OrganizationId == scope)
            .Select(g => new TaskMentionRow { Id = g.Id, Label = g.Name, Detail = g.Description, OrganizationId = g.OrganizationId });
    }
}

/// <summary>Personnel groups (<see cref="TaskMentionKinds.PersonnelGroup"/>), tenant-filtered.</summary>
internal sealed class PersonnelGroupMentionResolver : EntityMentionResolver
{
    private readonly AppDbContext _db;
    public PersonnelGroupMentionResolver(AppDbContext db) { _db = db; }
    public override string Kind => TaskMentionKinds.PersonnelGroup;

    protected override IQueryable<TaskMentionRow> Rows() => _db.PersonnelGroups.AsNoTracking()
        .Select(g => new TaskMentionRow { Id = g.Id, Label = g.Name, Detail = g.ShiftPattern, OrganizationId = g.OrganizationId });
}

/// <summary>
/// Users (<see cref="TaskMentionKinds.User"/>). The directory is global, but a task names members of its organization
/// only (<see cref="TaskBoardPeople"/>); the picker offers members of the caller's tenant scope.
/// </summary>
internal sealed class UserMentionResolver : ITaskMentionResolver
{
    private readonly AppDbContext _db;
    private readonly TaskBoardPeople _people;
    private readonly IGlobalSearchService _search;

    public UserMentionResolver(AppDbContext db, TaskBoardPeople people, IGlobalSearchService search)
    {
        _db = db;
        _people = people;
        _search = search;
    }

    public string Kind => TaskMentionKinds.User;

    public async Task<IReadOnlyDictionary<string, TaskMentionTarget>> ResolveAsync(IReadOnlyCollection<string> ids, string? taskOrganizationId,
        CancellationToken cancellationToken = default)
    {
        var found = await _people.FindManyAsync(ids, _people.PeopleScope(taskOrganizationId), cancellationToken);
        return found.Values.ToDictionary(p => p.UserId, p => new TaskMentionTarget(p.UserId, string.IsNullOrWhiteSpace(p.Name) ? p.Email : p.Name.Trim()),
            StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        // The global search ranks the whole directory; keep the members of the caller's scope (fetch more to fill the page).
        var hits = (await GlobalSearchMentions.SearchAsync(_search, SearchKinds.Users, query, Math.Min(limit * 4, GlobalSearchService.MaxLimit), cancellationToken)).Users;
        var visible = await _people.FindManyAsync(hits.Select(h => h.Id).ToList(), _people.PeopleScope(null), cancellationToken);
        return hits.Where(h => visible.ContainsKey(h.Id)).Take(limit)
            .Select(h => new TaskMentionCandidate(Kind, h.Id, string.IsNullOrWhiteSpace(h.Name) ? h.Email : h.Name, h.Email, null, h.Score))
            .ToList();
    }
}
