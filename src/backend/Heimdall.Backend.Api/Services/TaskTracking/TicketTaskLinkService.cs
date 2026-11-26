using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Caching;
using Heimdall.Contracts.Errors;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>A link request the service refuses (answered with <see cref="StatusCode"/> and an <see cref="ApiError"/>).</summary>
public sealed class TaskLinkException : Exception
{
    public int StatusCode { get; }
    public ErrorCode Code { get; }

    public TaskLinkException(int statusCode, ErrorCode code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static TaskLinkException BadRequest(string message) => new(StatusCodes.Status400BadRequest, ErrorCode.InvalidInput, message);
    public static TaskLinkException NotFound(string message) => new(StatusCodes.Status404NotFound, ErrorCode.EntityNotFound, message);
}

/// <summary>
/// Links between maintenance tickets and tasks (native board, Jira, generic trackers): add / create / remove,
/// status sync (manual refresh, webhooks, poller, native changes) and the task-driven auto-close of Resolved tickets.
/// Ticket visibility follows the caller's tenant scope (the request's <see cref="AppDbContext"/>); a ticket's links
/// are read without filters once the ticket is visible, exactly as the closure gate reads them.
/// </summary>
public sealed class TicketTaskLinkService
{
    private readonly AppDbContext _db;
    private readonly IMaintenanceTicketRepository _tickets;
    private readonly IReadOnlyDictionary<string, ITaskTrackerProvider> _providers;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly ICacheService? _cache;
    private readonly ILogger<TicketTaskLinkService> _logger;
    private readonly TimeProvider _clock;

    public TicketTaskLinkService(
        AppDbContext db,
        IMaintenanceTicketRepository tickets,
        IEnumerable<ITaskTrackerProvider> providers,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null,
        ICacheService? cache = null,
        ILogger<TicketTaskLinkService>? logger = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _tickets = tickets;
        _providers = providers.ToDictionary(p => p.Provider, StringComparer.OrdinalIgnoreCase);
        _hub = hub;
        _cache = cache;
        _logger = logger ?? NullLogger<TicketTaskLinkService>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The provider of a <see cref="TaskTrackerProviders"/> value.</summary>
    public ITaskTrackerProvider ProviderFor(string provider)
        => _providers.TryGetValue(provider, out var p) ? p : throw TaskLinkException.BadRequest($"Unknown task provider '{provider}'.");

    // ---------------------------------------------------------------- reads

    /// <summary>The ticket's links and closure state; null when the ticket is unknown or outside the caller's scope.</summary>
    public async Task<TicketTaskLinksDto?> GetLinksAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        var ticket = await _db.MaintenanceTickets.AsNoTracking()
            .Where(t => t.Id == ticketId).Select(t => new { t.Id, t.Status }).FirstOrDefaultAsync(cancellationToken);
        if (ticket == null) return null;
        var links = await LinksOfAsync(ticketId, tracked: false, cancellationToken);
        return await ToDtoAsync(ticket.Id, ticket.Status, links, cancellationToken);
    }

    private async Task<TicketTaskLinksDto> ToDtoAsync(Guid ticketId, string status, IReadOnlyList<TicketTaskLink> links, CancellationToken cancellationToken)
    {
        var names = await ConnectionNamesAsync(links.Select(l => l.ConnectionId), cancellationToken);
        var open = links.Where(TicketClosureGate.IsOpenBlockingLink).ToList();
        string? reason = open.Count == 0 ? null : new TicketClosureBlockedException(ticketId, open).Message;
        return new TicketTaskLinksDto(ticketId, status, open.Count == 0, reason,
            links.Select(l => TicketTaskLinkDto.From(l, l.ConnectionId is { } c && names.TryGetValue(c, out var n) ? n : null)).ToList());
    }

    private async Task<Dictionary<Guid, string>> ConnectionNamesAsync(IEnumerable<Guid?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(i => i != null).Select(i => i!.Value).Distinct().ToList();
        if (wanted.Count == 0) return new Dictionary<Guid, string>();
        return await _db.TaskTrackerConnections.IgnoreQueryFilters().AsNoTracking()
            .Where(c => wanted.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
    }

    private async Task<List<TicketTaskLink>> LinksOfAsync(Guid ticketId, bool tracked, CancellationToken cancellationToken)
    {
        var query = _db.TicketTaskLinks.IgnoreQueryFilters().Where(l => l.MaintenanceTicketId == ticketId);
        if (!tracked) query = query.AsNoTracking();
        return await query.OrderBy(l => l.CreatedAt).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The ticket a link is written for: 404 when not visible, 403 (<see cref="TenantWriteDeniedException"/>) when it is a
    /// global ticket and the caller a tenant (review r9 A-5).
    /// </summary>
    private async Task<MaintenanceTicket> RequireTicketAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        var ticket = await _db.MaintenanceTickets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken)
            ?? throw new TaskLinkException(StatusCodes.Status404NotFound, ErrorCode.TicketNotFound, "Maintenance ticket was not found.");
        TenantWriteScope.EnsureMayChange(_db, ticket.OrganizationId);
        return ticket;
    }

    // ---------------------------------------------------------------- link management

    /// <summary>Links an existing task (key, id or URL). The task is read once to verify it exists and cache its status.</summary>
    public async Task<TicketTaskLinkDto> AddLinkAsync(Guid ticketId, AddTicketTaskLinkRequest request, string? actor, CancellationToken cancellationToken = default)
    {
        var ticket = await RequireTicketAsync(ticketId, cancellationToken);
        var (provider, connection) = await ResolveProviderAsync(ticket, request.Provider, request.ConnectionId, cancellationToken);
        if (string.IsNullOrWhiteSpace(request.KeyOrUrl)) throw TaskLinkException.BadRequest("keyOrUrl is required.");
        var key = provider.ParseKey(connection, request.KeyOrUrl)
                  ?? throw TaskLinkException.BadRequest($"'{request.KeyOrUrl}' is not a task key or URL of this tracker.");

        ExternalTaskSnapshot? snapshot;
        string? syncError = null;
        if (provider is HeimdallTaskBoardProvider native)
        {
            var task = await native.FindAsync(key, cancellationToken) ?? throw TaskLinkException.BadRequest($"Task {key} was not found on the task board.");
            if (!string.Equals(task.OrganizationId, ticket.OrganizationId, StringComparison.Ordinal))
            {
                throw TaskLinkException.BadRequest($"Task {key} belongs to another organization than the ticket.");
            }
            snapshot = HeimdallTaskBoardProvider.Snapshot(task);
        }
        else
        {
            try
            {
                snapshot = await provider.GetTaskAsync(connection, key, cancellationToken)
                           ?? throw TaskLinkException.BadRequest($"{key} was not found in {connection!.Name}.");
            }
            catch (TaskTrackerException ex)
            {
                // The tracker is down or refused: link anyway (status Unknown blocks closure) and let the sync catch up.
                syncError = ex.Message;
                snapshot = new ExternalTaskSnapshot(key, null, null, null, TaskStatusCategories.Unknown, null, null);
            }
        }

        if (await _db.TicketTaskLinks.IgnoreQueryFilters().AnyAsync(l => l.MaintenanceTicketId == ticketId
                && l.Provider == provider.Provider && l.ConnectionId == (connection == null ? null : connection.Id)
                && l.ExternalKey == snapshot.Key, cancellationToken))
        {
            throw new TaskLinkException(StatusCodes.Status409Conflict, ErrorCode.DuplicateEntity, $"{snapshot.Key} is already linked to this ticket.");
        }

        var link = NewLink(ticket, provider.Provider, connection, snapshot, request.BlocksClosure, actor);
        link.LastSyncError = syncError;
        if (syncError != null) link.LastSyncedAt = null;
        _db.TicketTaskLinks.Add(link);
        await SaveWithHistoryAsync(ticketId, actor, LinkHistoryField, null, link.ExternalKey,
            $"Linked task {Describe(link, connection?.Name)}; {BlocksText(link.BlocksClosure)}.", cancellationToken);
        await NotifyTicketAsync(ticketId, cancellationToken);
        return TicketTaskLinkDto.From(link, connection?.Name);
    }

    /// <summary>Creates a native task or a Jira issue from the ticket and links it.</summary>
    public async Task<TicketTaskLinkDto> CreateLinkedTaskAsync(Guid ticketId, CreateLinkedTaskRequest request, string? actor, CancellationToken cancellationToken = default)
    {
        var ticket = await RequireTicketAsync(ticketId, cancellationToken);
        var (provider, connection) = await ResolveProviderAsync(ticket, request.Provider, request.ConnectionId, cancellationToken);
        if (!provider.CanCreate) throw TaskLinkException.BadRequest($"Tasks cannot be created in {connection?.Name ?? provider.Provider}; link an existing one.");

        // A board task inherits the ticket's priority (urgency); a line stop makes it Critical severity (impact).
        var priority = string.IsNullOrWhiteSpace(request.Priority) ? TaskBoardPriorities.NormalizeOrDefault(ticket.Priority)
            : TaskBoardPriorities.Normalize(request.Priority) ?? throw TaskLinkException.BadRequest(TaskBoardRules.UnknownPriority(request.Priority));
        var severity = string.IsNullOrWhiteSpace(request.Severity) ? (ticket.IsLineStop ? TaskBoardSeverities.Critical : TaskBoardSeverities.Default)
            : TaskBoardSeverities.Normalize(request.Severity) ?? throw TaskLinkException.BadRequest(TaskBoardRules.UnknownSeverity(request.Severity));

        var number = ticket.TicketNumber ?? ticket.Id.ToString();
        var title = string.IsNullOrWhiteSpace(request.Title) ? $"{number}: {ticket.Title}" : request.Title.Trim();
        var description = string.IsNullOrWhiteSpace(request.Description)
            ? $"Follow-up of maintenance ticket {number} ({ticket.Title}).{(string.IsNullOrWhiteSpace(ticket.Description) ? string.Empty : "\n\n" + ticket.Description)}"
            : request.Description;

        ExternalTaskSnapshot snapshot;
        try
        {
            snapshot = await provider.CreateTaskAsync(connection,
                new NewExternalTask(title, description, request.Assignee, request.DueAt, request.ProjectKey, request.IssueType, ticket.OrganizationId, actor, priority, severity),
                cancellationToken);
        }
        catch (TaskTrackerException ex)
        {
            throw new TaskLinkException(StatusCodes.Status502BadGateway, ErrorCode.TaskTrackerUnavailable, ex.Message);
        }

        var link = NewLink(ticket, provider.Provider, connection, snapshot, request.BlocksClosure, actor);
        _db.TicketTaskLinks.Add(link);
        await SaveWithHistoryAsync(ticketId, actor, LinkHistoryField, null, link.ExternalKey,
            $"Created and linked task {Describe(link, connection?.Name)}; {BlocksText(link.BlocksClosure)}.", cancellationToken);
        await NotifyTicketAsync(ticketId, cancellationToken);
        return TicketTaskLinkDto.From(link, connection?.Name);
    }

    private TicketTaskLink NewLink(MaintenanceTicket ticket, string provider, TaskTrackerConnection? connection, ExternalTaskSnapshot snapshot, bool blocks, string? actor)
    {
        var now = _clock.GetUtcNow();
        var link = new TicketTaskLink
        {
            MaintenanceTicketId = ticket.Id,
            OrganizationId = ticket.OrganizationId,
            Provider = provider,
            ConnectionId = connection?.Id,
            BlocksClosure = blocks,
            CreatedBy = Truncate(actor, 255),
            CreatedAt = now
        };
        Apply(link, snapshot, now);
        return link;
    }

    /// <summary>Changes whether a link blocks closure (a change is written to the ticket's history). Null when the ticket or link is unknown.</summary>
    /// <param name="mayLiftClosureGate">
    /// Whether the caller may unblock a blocking link whose task is not done (leads and managers); otherwise that is
    /// refused with 403, as the closure gate's documented override is force-close (review r9 A-6).
    /// </param>
    public async Task<TicketTaskLinkDto?> UpdateLinkAsync(Guid ticketId, Guid linkId, UpdateTicketTaskLinkRequest request, string? actor = null,
        bool mayLiftClosureGate = false, CancellationToken cancellationToken = default)
    {
        var link = await TrackedLinkAsync(ticketId, linkId, cancellationToken);
        if (link == null) return null;
        if (request.BlocksClosure == false && !mayLiftClosureGate && TicketClosureGate.IsOpenBlockingLink(link)) throw ClosureGateLiftRefused();
        var connectionName = (await ConnectionNamesAsync(new[] { link.ConnectionId }, cancellationToken)).GetValueOrDefault(link.ConnectionId ?? Guid.Empty);
        if (request.BlocksClosure is { } blocks && blocks != link.BlocksClosure)
        {
            link.BlocksClosure = blocks;
            await SaveWithHistoryAsync(ticketId, actor, BlocksHistoryField, BlocksValue(!blocks), BlocksValue(blocks),
                $"Task {Describe(link, connectionName)} {(blocks ? "now blocks closure" : "no longer blocks closure")}.", cancellationToken);
        }
        else
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        await NotifyTicketAsync(ticketId, cancellationToken);
        return TicketTaskLinkDto.From(link, connectionName);
    }

    /// <summary>Removes a link (the task itself stays; written to the ticket's history). False when the ticket or link is unknown.</summary>
    /// <param name="mayLiftClosureGate">Whether the caller may remove a blocking link whose task is not done (see <see cref="UpdateLinkAsync"/>).</param>
    public async Task<bool> RemoveLinkAsync(Guid ticketId, Guid linkId, string? actor = null, bool mayLiftClosureGate = false, CancellationToken cancellationToken = default)
    {
        var link = await TrackedLinkAsync(ticketId, linkId, cancellationToken);
        if (link == null) return false;
        if (!mayLiftClosureGate && TicketClosureGate.IsOpenBlockingLink(link)) throw ClosureGateLiftRefused();
        var connectionName = (await ConnectionNamesAsync(new[] { link.ConnectionId }, cancellationToken)).GetValueOrDefault(link.ConnectionId ?? Guid.Empty);
        _db.TicketTaskLinks.Remove(link);
        await SaveWithHistoryAsync(ticketId, actor, LinkHistoryField, link.ExternalKey, null,
            $"Unlinked task {Describe(link, connectionName)} ({link.Status ?? link.StatusCategory}; it {(link.BlocksClosure ? "blocked" : "did not block")} closure). The task itself is kept.",
            cancellationToken);
        await NotifyTicketAsync(ticketId, cancellationToken);
        return true;
    }

    // ---------------------------------------------------------------- change history

    /// <summary>History field of linking / unlinking a task (old value: the unlinked key, new value: the linked key).</summary>
    public const string LinkHistoryField = "linkedTask";

    /// <summary>History field of a link's closure blocking (values <c>blocking</c> / <c>not blocking</c>).</summary>
    public const string BlocksHistoryField = "linkedTaskBlocksClosure";

    private static string BlocksValue(bool blocks) => blocks ? "blocking" : "not blocking";
    private static string BlocksText(bool blocks) => blocks ? "blocks closure" : "does not block closure";

    /// <summary>"TASK-000042 on the task board" / "PROJ-7 in Plant Jira (jira)" / "PROJ-7 (jira)" without a known connection.</summary>
    private static string Describe(TicketTaskLink link, string? connectionName)
        => link.Provider == TaskTrackerProviders.Heimdall ? $"{link.ExternalKey} on the task board"
            : string.IsNullOrWhiteSpace(connectionName) ? $"{link.ExternalKey} ({link.Provider})"
            : $"{link.ExternalKey} in {connectionName} ({link.Provider})";

    /// <summary>
    /// Saves the pending link change together with one entry in the ticket's change history (same shape as the
    /// status history the repository writes). The ticket was checked visible by the caller; it is read unfiltered so
    /// the entry lands on the ticket the link belongs to. When the save fails the entry is taken back, so a later
    /// save on this context (a Lua script's) does not record a change that did not happen.
    /// </summary>
    private async Task SaveWithHistoryAsync(Guid ticketId, string? actor, string field, string? oldValue, string? newValue, string note, CancellationToken cancellationToken)
    {
        var ticket = await _db.MaintenanceTickets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null)
        {
            await _db.SaveChangesAsync(cancellationToken);
            return;
        }
        var history = _db.Entry(ticket).Property(t => t.ChangeHistory);
        var (previous, wasModified) = (ticket.ChangeHistory, history.IsModified);
        TicketAuditTrail.AppendChange(ticket, Truncate(string.IsNullOrWhiteSpace(actor) ? "unknown" : actor, 255)!, field, oldValue, newValue, note, _clock.GetUtcNow());
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            ticket.ChangeHistory = previous;
            if (!wasModified) history.IsModified = false;
            throw;
        }
    }

    /// <summary>403: unblocking or unlinking an open blocking task is for leads and managers.</summary>
    private static TaskLinkException ClosureGateLiftRefused() => new(StatusCodes.Status403Forbidden, ErrorCode.AccessDenied,
        "Only leads and managers can unblock or unlink a blocking task that is not done; finish the task, or ask for a force-close.");

    /// <summary>A link to change: null when the ticket or link is unknown; 403 for a global ticket in a tenant scope (A-5).</summary>
    private async Task<TicketTaskLink?> TrackedLinkAsync(Guid ticketId, Guid linkId, CancellationToken cancellationToken)
    {
        var owner = await _db.MaintenanceTickets.Where(t => t.Id == ticketId).Select(t => new { t.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
        if (owner == null) return null;
        TenantWriteScope.EnsureMayChange(_db, owner.OrganizationId);
        return await _db.TicketTaskLinks.IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.Id == linkId && l.MaintenanceTicketId == ticketId, cancellationToken);
    }

    /// <summary>
    /// Re-reads the ticket's linked tasks (one link, or all) from their trackers, then auto-closes the ticket when
    /// the last blocking task became done. Null when the ticket (or link) is unknown.
    /// </summary>
    public async Task<TicketTaskLinksDto?> RefreshAsync(Guid ticketId, Guid? linkId, string? actor, CancellationToken cancellationToken = default)
    {
        var ticket = await _db.MaintenanceTickets.AsNoTracking().Where(t => t.Id == ticketId)
            .Select(t => new { t.Id, t.Status }).FirstOrDefaultAsync(cancellationToken);
        if (ticket == null) return null;
        var links = await LinksOfAsync(ticketId, tracked: true, cancellationToken);
        var selected = linkId == null ? links : links.Where(l => l.Id == linkId).ToList();
        if (linkId != null && selected.Count == 0) return null;

        var connections = await ConnectionsAsync(selected.Select(l => l.ConnectionId), cancellationToken);
        bool becameDone = false;
        foreach (var link in selected)
        {
            becameDone |= await SyncAsync(link, link.ConnectionId is { } c ? connections.GetValueOrDefault(c) : null, cancellationToken);
        }
        await _db.SaveChangesAsync(cancellationToken);
        if (becameDone) await TryAutoCloseAsync(ticketId, actor ?? "Task sync", cancellationToken);

        var status = await _db.MaintenanceTickets.AsNoTracking().Where(t => t.Id == ticketId).Select(t => t.Status).FirstAsync(cancellationToken);
        return await ToDtoAsync(ticketId, status, await LinksOfAsync(ticketId, tracked: false, cancellationToken), cancellationToken);
    }

    private async Task<Dictionary<Guid, TaskTrackerConnection>> ConnectionsAsync(IEnumerable<Guid?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(i => i != null).Select(i => i!.Value).Distinct().ToList();
        if (wanted.Count == 0) return new Dictionary<Guid, TaskTrackerConnection>();
        return await _db.TaskTrackerConnections.IgnoreQueryFilters().AsNoTracking()
            .Where(c => wanted.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
    }

    /// <summary>Reads one link's task and applies it; true when the link became done. Tracker errors are recorded on the link.</summary>
    private async Task<bool> SyncAsync(TicketTaskLink link, TaskTrackerConnection? connection, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        try
        {
            ExternalTaskSnapshot? snapshot;
            if (link.Provider == TaskTrackerProviders.Heimdall)
            {
                // Native tasks: unfiltered by id (the link was validated when it was made).
                var task = Guid.TryParse(link.ExternalId, out var id)
                    ? await _db.TaskBoardTasks.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                    : null;
                snapshot = task == null ? null : HeimdallTaskBoardProvider.Snapshot(task);
            }
            else
            {
                if (connection == null) throw new TaskTrackerException("The link's connection no longer exists.");
                if (!connection.Enabled) throw new TaskTrackerException($"Connection '{connection.Name}' is disabled.");
                snapshot = await ProviderFor(link.Provider).GetTaskAsync(connection, link.ExternalKey, cancellationToken);
            }
            if (snapshot == null)
            {
                MarkMissing(link, now);
                return false;
            }
            return Apply(link, snapshot, now);
        }
        catch (TaskTrackerException ex)
        {
            link.LastSyncError = Truncate(ex.Message, 1024);
            return false;
        }
    }

    /// <summary>The task no longer exists: Unknown (blocks closure until it is unlinked or made non-blocking).</summary>
    public static void MarkMissing(TicketTaskLink link, DateTimeOffset now)
    {
        link.Status = "Not found";
        link.StatusCategory = TaskStatusCategories.Unknown;
        link.LastSyncedAt = now;
        link.LastSyncError = "The task no longer exists in the tracker.";
    }

    /// <summary>Copies a snapshot onto a link; true when the link's category changed to Done.</summary>
    public static bool Apply(TicketTaskLink link, ExternalTaskSnapshot snapshot, DateTimeOffset now)
    {
        bool wasDone = link.StatusCategory == TaskStatusCategories.Done;
        link.ExternalKey = Truncate(snapshot.Key, 255)!;
        link.ExternalId = Truncate(snapshot.ExternalId, 255) ?? link.ExternalId;
        link.Title = Truncate(snapshot.Title, 512) ?? link.Title;
        link.Url = Truncate(snapshot.Url, 1024) ?? link.Url;
        if (snapshot.Status != null || snapshot.StatusCategory != TaskStatusCategories.Unknown)
        {
            link.Status = Truncate(snapshot.Status, 128);
            link.StatusCategory = snapshot.StatusCategory;
            link.LastSyncedAt = now;
            link.LastSyncError = null;
        }
        link.Assignee = Truncate(snapshot.Assignee, 255) ?? link.Assignee;
        return !wasDone && link.StatusCategory == TaskStatusCategories.Done;
    }

    // ---------------------------------------------------------------- inbound changes

    /// <summary>
    /// A native task changed: its links take the new status at once; tickets whose last blocking task became done
    /// are auto-closed. Links are read without tenant filters (a task links only to tickets of its organization).
    /// </summary>
    public async Task<int> OnNativeTaskChangedAsync(TaskBoardTask task, string? actor, CancellationToken cancellationToken = default)
    {
        var id = task.Id.ToString();
        var links = await _db.TicketTaskLinks.IgnoreQueryFilters()
            .Where(l => l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId == id).ToListAsync(cancellationToken);
        if (links.Count == 0) return 0;
        var snapshot = HeimdallTaskBoardProvider.Snapshot(task);
        var now = _clock.GetUtcNow();
        var done = links.Where(l => Apply(l, snapshot, now)).Select(l => l.MaintenanceTicketId).Distinct().ToList();
        await _db.SaveChangesAsync(cancellationToken);
        foreach (var ticketId in links.Select(l => l.MaintenanceTicketId).Distinct())
        {
            if (done.Contains(ticketId)) await TryAutoCloseAsync(ticketId, actor ?? "Task board", cancellationToken);
            else await NotifyTicketAsync(ticketId, cancellationToken);
        }
        return links.Count;
    }

    /// <summary>
    /// Applies tracker snapshots (webhook or poller) to the connection's links that name the task (by key or by the
    /// tracker's id, so a moved Jira issue still matches). A snapshot without a status is re-read from the tracker.
    /// Returns the number of links updated.
    /// </summary>
    public async Task<int> ApplyFromConnectionAsync(TaskTrackerConnection connection, IEnumerable<ExternalTaskSnapshot> snapshots, string actor, CancellationToken cancellationToken = default)
    {
        int updated = 0;
        var doneTickets = new HashSet<Guid>();
        var touchedTickets = new HashSet<Guid>();
        var now = _clock.GetUtcNow();
        foreach (var incoming in snapshots)
        {
            var key = incoming.Key;
            var externalId = incoming.ExternalId;
            var links = await _db.TicketTaskLinks.IgnoreQueryFilters()
                .Where(l => l.ConnectionId == connection.Id && (l.ExternalKey == key || (externalId != null && l.ExternalId == externalId)))
                .ToListAsync(cancellationToken);
            if (links.Count == 0) continue;

            var snapshot = incoming;
            if (snapshot.Status == null && snapshot.StatusCategory == TaskStatusCategories.Unknown)
            {
                try
                {
                    var read = await ProviderFor(connection.Provider).GetTaskAsync(connection, key, cancellationToken);
                    if (read == null)
                    {
                        foreach (var link in links) MarkMissing(link, now);
                        updated += links.Count;
                        continue;
                    }
                    snapshot = read;
                }
                catch (TaskTrackerException ex)
                {
                    foreach (var link in links) link.LastSyncError = Truncate(ex.Message, 1024);
                    continue;
                }
            }

            foreach (var link in links)
            {
                if (Apply(link, snapshot, now)) doneTickets.Add(link.MaintenanceTicketId);
                touchedTickets.Add(link.MaintenanceTicketId);
                updated++;
            }
        }
        await _db.SaveChangesAsync(cancellationToken);
        foreach (var ticketId in touchedTickets)
        {
            if (doneTickets.Contains(ticketId)) await TryAutoCloseAsync(ticketId, actor, cancellationToken);
            else await NotifyTicketAsync(ticketId, cancellationToken);
        }
        return updated;
    }

    // ---------------------------------------------------------------- auto-close

    /// <summary>
    /// Closes a Resolved ticket whose blocking links are all done, unless one of their connections has auto-close
    /// turned off (native tasks always allow it). Writes the change-history entry and comment server-side
    /// (<see cref="IMaintenanceTicketRepository.CloseAfterTasksDoneAsync"/>) and notifies clients. Returns the closed ticket.
    /// </summary>
    public async Task<MaintenanceTicket?> TryAutoCloseAsync(Guid ticketId, string actor, CancellationToken cancellationToken = default)
    {
        var blocking = await _db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.MaintenanceTicketId == ticketId && l.BlocksClosure).ToListAsync(cancellationToken);
        if (blocking.Count == 0 || blocking.Any(l => l.StatusCategory != TaskStatusCategories.Done))
        {
            await NotifyTicketAsync(ticketId, cancellationToken);
            return null;
        }
        var connectionIds = blocking.Where(l => l.ConnectionId != null).Select(l => l.ConnectionId!.Value).Distinct().ToList();
        if (connectionIds.Count > 0 && await _db.TaskTrackerConnections.IgnoreQueryFilters()
                .AnyAsync(c => connectionIds.Contains(c.Id) && !c.AutoCloseTickets, cancellationToken))
        {
            await NotifyTicketAsync(ticketId, cancellationToken);
            return null;
        }

        var summary = string.Join(", ", blocking.Select(l => l.ExternalKey));
        var closed = await _tickets.CloseAfterTasksDoneAsync(ticketId, Truncate(actor, 255)!, summary);
        if (closed == null)
        {
            await NotifyTicketAsync(ticketId, cancellationToken);
            return null;
        }
        _logger.LogInformation("Ticket {TicketId} auto-closed: blocking linked tasks done ({Tasks})", ticketId, summary);
        await InvalidateTicketCachesAsync();
        if (_hub != null)
        {
            await TicketClosureGate.FillBlockingTaskCountsAsync(_db, new[] { closed }, cancellationToken);
            var clients = MaintenanceHubGroups.ForOrganization(_hub.Clients, closed.OrganizationId);
            await clients.StatusChanged(ticketId, closed.Status);
            await clients.TicketUpdated(closed);
        }
        return closed;
    }

    /// <summary>
    /// Tells the ticket's clients that it changed (its links), so open detail views reload them; the ticket carries its
    /// new <see cref="MaintenanceTicket.BlockingTaskCount"/>, so the kanban and list views follow without a reload.
    /// </summary>
    private async Task NotifyTicketAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        if (_hub == null) return;
        try
        {
            var ticket = await _db.MaintenanceTickets.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
            if (ticket == null) return;
            await TicketClosureGate.FillBlockingTaskCountsAsync(_db, new[] { ticket }, cancellationToken);
            await MaintenanceHubGroups.ForOrganization(_hub.Clients, ticket.OrganizationId).TicketUpdated(ticket);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Ticket {TicketId} change notification failed", ticketId);
        }
    }

    private async Task InvalidateTicketCachesAsync()
    {
        if (_cache == null) return;
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Tickets.Namespace);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Dashboard.Namespace);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// The provider and connection of a link request: a connection (visible to the caller, enabled, of the ticket's
    /// organization) names its provider; without one only the native board is possible.
    /// </summary>
    private async Task<(ITaskTrackerProvider Provider, TaskTrackerConnection? Connection)> ResolveProviderAsync(
        MaintenanceTicket ticket, string? providerName, Guid? connectionId, CancellationToken cancellationToken)
    {
        if (connectionId is { } id)
        {
            var connection = await _db.TaskTrackerConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                             ?? throw TaskLinkException.BadRequest("Unknown task tracker connection.");
            if (!connection.Enabled) throw TaskLinkException.BadRequest($"Connection '{connection.Name}' is disabled.");
            if (!string.Equals(connection.OrganizationId, ticket.OrganizationId, StringComparison.Ordinal))
            {
                throw TaskLinkException.BadRequest($"Connection '{connection.Name}' belongs to another organization than the ticket.");
            }
            if (!string.IsNullOrWhiteSpace(providerName) && !string.Equals(providerName, connection.Provider, StringComparison.OrdinalIgnoreCase))
            {
                throw TaskLinkException.BadRequest($"Connection '{connection.Name}' is a {connection.Provider} connection, not {providerName}.");
            }
            return (ProviderFor(connection.Provider), connection);
        }
        var name = string.IsNullOrWhiteSpace(providerName) ? TaskTrackerProviders.Heimdall : providerName.Trim().ToLowerInvariant();
        if (name != TaskTrackerProviders.Heimdall) throw TaskLinkException.BadRequest($"A {name} link needs a connectionId.");
        return (ProviderFor(name), null);
    }

    private static string? Truncate(string? value, int max) => value == null ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value, max);
}
