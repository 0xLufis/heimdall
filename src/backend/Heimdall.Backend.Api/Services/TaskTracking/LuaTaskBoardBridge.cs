using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Services.LuaAccess;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// The Lua <c>tasks</c> API on the real task board (wired into <c>DbPlantDataProvider</c>): the same
/// <see cref="TaskBoardService"/> and <see cref="TicketTaskLinkService"/> paths as the REST API, in the script's tenant
/// scope (the scoped <see cref="AppDbContext"/>; trigger scripts also enforce the write scope). A refused write answers
/// null instead of throwing and leaves no pending change behind for the script's later writes.
/// </summary>
public sealed class LuaTaskBoardBridge : ILuaTaskBoard
{
    /// <summary>Actor of task changes made by scripts (task history, auto-close comments).</summary>
    public const string Actor = "Lua script";

    private readonly AppDbContext _db;
    private readonly TaskBoardService _board;
    private readonly TicketTaskLinkService _links;
    private readonly ILogger<LuaTaskBoardBridge> _logger;
    /// <summary>The run's access (run-as user): the person of <c>tasks.overview{ scope = 'mine' | 'team' }</c> and the comment author.</summary>
    private readonly LuaRunAccess? _access;

    public LuaTaskBoardBridge(AppDbContext db, TaskBoardService board, TicketTaskLinkService links, ILogger<LuaTaskBoardBridge>? logger = null,
        LuaRunAccess? access = null)
    {
        _db = db;
        _board = board;
        _links = links;
        _logger = logger ?? NullLogger<LuaTaskBoardBridge>.Instance;
        _access = access;
    }

    public async Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default)
    {
        var tasks = await _board.ListAsync(filter ?? new TaskBoardFilter(), cancellationToken);
        return await ViewsAsync(tasks, cancellationToken);
    }

    public async Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        var task = await _board.FindAsync(idOrKey, tracked: false, cancellationToken);
        return task == null ? null : (await ViewsAsync(new[] { task }, cancellationToken))[0];
    }

    public async Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default)
    {
        if (draft == null) return null;
        MaintenanceTicket? ticket = null;
        if (!string.IsNullOrWhiteSpace(draft.TicketId))
        {
            ticket = await FindTicketAsync(draft.TicketId, cancellationToken);
            if (ticket == null) return null;
        }
        return await GuardAsync("create", draft.Title, async () =>
        {
            // A task for a ticket belongs to the ticket's organization (so it can be linked); otherwise to the script's scope.
            var organization = ticket != null ? ticket.OrganizationId
                : _db.CurrentOrganizationId == TenantWriteScope.NoOrganizationScope ? null : _db.CurrentOrganizationId;
            if (ticket == null)
            {
                var standalone = await _board.CreateAsync(draft, organization, Actor, cancellationToken: cancellationToken);
                return await GetTaskAsync(standalone.Id.ToString(), cancellationToken);
            }

            // A task created for a ticket and its link are one write: when the link is refused (the ticket's
            // tracker settings, a concurrent change, the write scope) no task may stay behind without its ticket.
            // In a transaction where the provider has them and none is open; otherwise the created task is removed.
            var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;
            TaskBoardTask? task = null;
            try
            {
                task = await _board.CreateAsync(draft, organization, Actor, ticket: ticket, cancellationToken: cancellationToken);
                await _links.AddLinkAsync(ticket.Id, new AddTicketTaskLinkRequest
                {
                    Provider = TaskTrackerProviders.Heimdall,
                    KeyOrUrl = task.Id.ToString(),
                    BlocksClosure = draft.BlocksClosure
                }, Actor, cancellationToken);
                if (transaction != null) await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                if (transaction != null) await transaction.RollbackAsync(cancellationToken);
                DiscardPendingTaskChanges();
                if (task != null)
                {
                    if (transaction == null) await RemoveCreatedTaskAsync(task, cancellationToken);
                    else _db.Entry(task).State = EntityState.Detached; // rolled back: the tracked copy describes no row
                }
                throw;
            }
            finally
            {
                if (transaction != null) await transaction.DisposeAsync();
            }
            return await GetTaskAsync(task.Id.ToString(), cancellationToken);
        });
    }

    public async Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default)
    {
        if (changes == null) return null;
        var task = await _board.FindAsync(idOrKey, tracked: true, cancellationToken);
        if (task == null) return null;
        return await GuardAsync("update", task.TaskKey, async () =>
        {
            await _board.ChangeAsync(task, changes, Actor, cancellationToken: cancellationToken);
            return await GetTaskAsync(task.Id.ToString(), cancellationToken);
        });
    }

    public Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default)
        => UpdateTaskAsync(idOrKey, new TaskBoardChanges { Status = status ?? string.Empty }, cancellationToken);

    public async Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default)
    {
        var ticket = await FindTicketAsync(ticketIdOrNumber, cancellationToken);
        if (ticket == null) return null;
        // Once the ticket is visible its links are read unfiltered, as the closure gate reads them.
        return await _db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.MaintenanceTicketId == ticket.Id).OrderBy(l => l.CreatedAt).ToListAsync(cancellationToken);
    }

    public async Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default)
    {
        var ticket = await FindTicketAsync(ticketIdOrNumber, cancellationToken);
        if (ticket == null || string.IsNullOrWhiteSpace(taskIdOrKey)) return null;
        return await GuardAsync("link", taskIdOrKey, async () =>
        {
            var dto = await _links.AddLinkAsync(ticket.Id, new AddTicketTaskLinkRequest
            {
                Provider = TaskTrackerProviders.Heimdall,
                KeyOrUrl = taskIdOrKey,
                BlocksClosure = blocksClosure
            }, Actor, cancellationToken);
            return await _db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(l => l.Id == dto.Id, cancellationToken);
        });
    }

    /// <summary>A visible ticket by id (GUID) or number (TKT-000042, case-insensitive).</summary>
    private async Task<MaintenanceTicket?> FindTicketAsync(string? idOrNumber, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idOrNumber)) return null;
        var query = _db.MaintenanceTickets.AsNoTracking();
        if (Guid.TryParse(idOrNumber, out var id)) return await query.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        var number = idOrNumber.Trim().ToUpperInvariant();
        return await query.FirstOrDefaultAsync(t => t.TicketNumber == number, cancellationToken);
    }

    // ------------------------------------------------------------------ dependencies, comments, mentions, overview

    public async Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        var task = await _board.FindAsync(idOrKey, tracked: false, cancellationToken);
        if (task == null || string.IsNullOrWhiteSpace(blockerIdOrKey)) return null;
        return await GuardAsync("block", task.TaskKey, async () =>
        {
            await _board.AddBlockerAsync(task, blockerIdOrKey, Actor, cancellationToken);
            return await GetTaskAsync(task.Id.ToString(), cancellationToken);
        });
    }

    public async Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        var task = await _board.FindAsync(idOrKey, tracked: false, cancellationToken);
        if (task == null || string.IsNullOrWhiteSpace(blockerIdOrKey)) return null;
        return await GuardAsync("unblock", task.TaskKey, async () =>
        {
            await _board.RemoveBlockerAsync(task, blockerIdOrKey, cancellationToken);
            return await GetTaskAsync(task.Id.ToString(), cancellationToken);
        });
    }

    public async Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        var task = await _board.FindAsync(idOrKey, tracked: false, cancellationToken);
        return task == null ? null : await _board.BlockersAsync(task.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        var task = await _board.FindAsync(idOrKey, tracked: false, cancellationToken);
        return task == null ? null : await _board.CommentsAsync(task.Id, cancellationToken);
    }

    public async Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default)
    {
        var task = await _board.FindAsync(idOrKey, tracked: false, cancellationToken);
        if (task == null) return null;
        // The comment is the script's; with a run-as user it names that user as the author.
        var identity = _access is { Enforced: true } ? _access.Identity : null;
        var author = identity == null || LuaSystemUser.Is(identity.UserId) ? Actor : $"{Actor} ({identity.UserName})";
        return await GuardAsync<LuaTaskComment>("comment", task.TaskKey, async () => await _board.AddCommentAsync(task, body, null, author, cancellationToken));
    }

    public async Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default)
    {
        var canonical = TaskMentionKinds.Normalize(kind);
        if (canonical == null) return null;
        var token = TaskMentions.Token(canonical, TaskMentions.NormalizeId(canonical, id), "x");
        if (token == null) return null;
        // Resolved for a task of the script's scope, as a description written by the script would be.
        var scope = _db.CurrentOrganizationId == TenantWriteScope.NoOrganizationScope ? null : _db.CurrentOrganizationId;
        var resolution = await _board.Mentions.ResolveAsync(token, scope, cancellationToken);
        return resolution.Resolved.Count == 1 ? resolution.Resolved[0].Label : null;
    }

    public async Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null) return null;
        var identity = _access is { Enforced: true } ? _access.Identity : null;
        var caller = identity == null || LuaSystemUser.Is(identity.UserId) ? null : new TaskBoardOverviewCaller(identity.UserId, identity.UserName, null);
        if (caller == null && (request.Scope ?? TaskBoardOverviewScopes.Organization) != TaskBoardOverviewScopes.Organization) return null;
        return await new TaskBoardOverviewService(_db).BuildAsync(request, caller, cancellationToken);
    }

    private async Task<IReadOnlyList<LuaTask>> ViewsAsync(IReadOnlyList<TaskBoardTask> tasks, CancellationToken cancellationToken)
    {
        var ids = tasks.Select(t => t.Id).ToList();
        var tickets = await _board.LinkedTicketsAsync(ids, cancellationToken);
        var relations = await _board.RelationsAsync(ids, cancellationToken);
        return tasks.Select(t => new LuaTask(t, tickets.GetValueOrDefault(t.Id) ?? Array.Empty<LuaTaskTicketRef>(), relations.GetValueOrDefault(t.Id))).ToList();
    }

    /// <summary>Runs a write; a refusal (validation, write scope, link and dependency rules, a failed save) is logged and answered with null.</summary>
    private async Task<T?> GuardAsync<T>(string operation, string? target, Func<Task<T?>> write) where T : class
    {
        try
        {
            return await write();
        }
        catch (Exception ex) when (ex is TaskLinkException or TaskBlockedException or WriteScopeViolationException or TenantWriteDeniedException or DbUpdateException)
        {
            _logger.LogInformation("Lua tasks.{Operation} on {Target} refused: {Reason}", operation, target, ex.Message);
            DiscardPendingTaskChanges();
            return null;
        }
    }

    /// <summary>Deletes a task this bridge just created whose ticket link was refused (no transaction to roll back).</summary>
    private async Task RemoveCreatedTaskAsync(TaskBoardTask task, CancellationToken cancellationToken)
    {
        try
        {
            _db.TaskBoardTasks.Remove(task);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or WriteScopeViolationException or TenantWriteDeniedException)
        {
            _db.Entry(task).State = EntityState.Detached;
            _logger.LogWarning(ex, "Lua tasks.create: task {TaskKey} was created but its ticket link was refused, and it could not be removed", task.TaskKey);
        }
    }

    /// <summary>Drops unsaved task and link changes, so the script's next save does not retry the refused write.</summary>
    private void DiscardPendingTaskChanges()
    {
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => e.Entity is TaskBoardTask or TicketTaskLink or TaskBoardTaskDependency or TaskBoardComment or TaskBoardMention).ToList())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case EntityState.Modified:
                case EntityState.Deleted:
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    break;
            }
        }
    }
}
