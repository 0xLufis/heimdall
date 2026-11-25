namespace Heimdall.Backend.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;
using Heimdall.Shared.Lua.Bridge;

/// <summary>
/// Thread-safe in-memory implementation of ILuaPlantDataProvider with sample machines, groups, telemetry and tickets,
/// for the Lua engine tests. Test double only (moved here from the shared Lua library, which shipped it): production
/// DI registers DbPlantDataProvider.
/// </summary>
public class InMemoryPlantDataProvider : ILuaPlantDataProvider
{
    private readonly ConcurrentDictionary<string, Machine> _machines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, object?>> _machineCustomFields = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MachineGroup> _machineGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HashSet<string>> _groupMemberships = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, List<(double Value, DateTimeOffset Timestamp)>>> _telemetryStore = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, MaintenanceTicket> _tickets = new();
    private readonly ConcurrentDictionary<Guid, TaskBoardTask> _tasks = new();
    private readonly List<TicketTaskLink> _taskLinks = new();
    private readonly List<TaskBoardTaskDependency> _dependencies = new();
    private readonly List<TaskBoardComment> _comments = new();
    private readonly List<TaskBoardMention> _mentionRows = new();
    private readonly object _taskGate = new();
    private long _taskSequence;

    private readonly ConcurrentBag<TicketEscalationEvent> _escalationEvents = new();

    public InMemoryPlantDataProvider()
    {
        SeedSampleData();
    }

    private void SeedSampleData()
    {
        // Seed Machines
        var m1 = new Machine
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Name = "CNC Milling Station 01",
            CustomIdentifier = "L01-CNC-01",
            MachineType = "Milling",
            Status = "active",
            OperationalState = "Running",
            Criticality = "Tier1_Critical",
            Technologies = new List<string> { "Machining", "CNC", "Cooling" },
            Spoc = "Sarah Miller",
            SpocUserId = "usr-tech-01",
            Owner = "Line 01 Production",
            GroupId = "grp-line-01"
        };

        var m2 = new Machine
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Name = "Robotic Welder Cell 02",
            CustomIdentifier = "L01-WLD-02",
            MachineType = "Welding",
            Status = "active",
            OperationalState = "Running",
            Criticality = "Tier1_Critical",
            Technologies = new List<string> { "Robotics", "Welding" },
            Spoc = "Alex Kovacs",
            SpocUserId = "usr-tech-02",
            Owner = "Line 01 Production",
            GroupId = "grp-line-01"
        };

        var m3 = new Machine
        {
            Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            Name = "Optical Inspection SMT 03",
            CustomIdentifier = "L02-AOI-03",
            MachineType = "Automatic Optical Inspection",
            Status = "maintenance",
            OperationalState = "Maintenance",
            Criticality = "Tier2_Major",
            Technologies = new List<string> { "Vision", "SMT" },
            Spoc = "Elena Rossi",
            SpocUserId = "usr-tech-03",
            Owner = "Line 02 SMT",
            GroupId = "grp-line-02"
        };

        _machines[m1.Id.ToString()] = m1;
        _machines[m1.CustomIdentifier] = m1;
        _machines[m2.Id.ToString()] = m2;
        _machines[m2.CustomIdentifier] = m2;
        _machines[m3.Id.ToString()] = m3;
        _machines[m3.CustomIdentifier] = m3;

        // Seed Machine Groups
        var mgLine1 = new MachineGroup
        {
            Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            Name = "Production Line 01",
            Description = "Main powertrain machining and welding line",
            Color = "#2563eb"
        };
        _machineGroups[mgLine1.Id.ToString()] = mgLine1;
        _machineGroups["grp-line-01"] = mgLine1;
        _machineGroups["Line 01"] = mgLine1;

        // Group Memberships
        SetGroupMembers("machine", mgLine1.Id.ToString(), new[] { m1.Id.ToString(), m2.Id.ToString() });
        SetGroupMembers("machine", "grp-line-01", new[] { m1.Id.ToString(), m2.Id.ToString() });

        // User / Technician Group Memberships
        SetGroupMembers("user", "tier1-responders", new[] { "usr-tech-01", "usr-tech-02" });
        SetGroupMembers("user", "electrical-specialists", new[] { "usr-tech-02", "usr-tech-03" });

        // Seed Telemetry
        RecordTelemetry(m1.Id.ToString(), "spindle_vibration", 0.045);
        RecordTelemetry(m1.Id.ToString(), "spindle_vibration", 0.048);
        RecordTelemetry(m1.Id.ToString(), "spindle_vibration", 0.052);
        RecordTelemetry(m1.Id.ToString(), "temperature", 68.5);
        RecordTelemetry(m1.Id.ToString(), "runtime_hours", 1420.0);
        RecordTelemetry(m1.Id.ToString(), "cycle_time", 42.1);

        RecordTelemetry(m2.Id.ToString(), "weld_current", 125.0);
        RecordTelemetry(m2.Id.ToString(), "temperature", 74.0);
        RecordTelemetry(m2.Id.ToString(), "runtime_hours", 2150.0);

        // Seed Tickets
        var t1 = new MaintenanceTicket
        {
            Id = Guid.Parse("99999999-9999-9999-9999-999999999991"),
            Title = "Spindle Calibration Due",
            Description = "Preventive maintenance: 1000h spindle calibration inspection.",
            Status = "Open",
            Priority = "Medium",
            MachineId = m1.Id,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-10),
            AssignedTo = "Sarah Miller"
        };
        _tickets[t1.Id] = t1;

        // Seed board tasks: one follow-up of the ticket (blocks its closure), one free-standing.
        var task1 = NewSeedTask("Order spare spindle bearing", TaskBoardStatuses.InProgress, TaskBoardPriorities.High, TaskBoardSeverities.Major, "Sarah Miller", DateTimeOffset.UtcNow.AddDays(2));
        NewSeedTask("Clean coolant filter", TaskBoardStatuses.ToDo, TaskBoardPriorities.Low, TaskBoardSeverities.Minor, null, null);
        _taskLinks.Add(NativeLink(t1, task1, blocksClosure: true));
    }

    private TaskBoardTask NewSeedTask(string title, string status, string priority, string severity, string? assignee, DateTimeOffset? dueAt)
    {
        var now = DateTimeOffset.UtcNow;
        var task = new TaskBoardTask
        {
            Title = title,
            Status = status,
            Priority = priority,
            Severity = severity,
            Assignee = assignee,
            DueAt = dueAt,
            CreatedBy = "seed",
            CreatedAt = now.AddHours(-5 + _tasks.Count),
            UpdatedAt = now
        };
        Store(task);
        return task;
    }

    private void SetGroupMembers(string groupType, string groupId, IEnumerable<string> members)
    {
        string key = $"{groupType}:{groupId}".ToLowerInvariant();
        _groupMemberships[key] = new HashSet<string>(members, StringComparer.OrdinalIgnoreCase);
    }

    private void RecordTelemetry(string machineId, string metric, double value)
    {
        var machineMetrics = _telemetryStore.GetOrAdd(machineId, _ => new ConcurrentDictionary<string, List<(double, DateTimeOffset)>>(StringComparer.OrdinalIgnoreCase));
        var series = machineMetrics.GetOrAdd(metric, _ => new List<(double, DateTimeOffset)>());
        lock (series)
        {
            series.Add((value, DateTimeOffset.UtcNow));
        }
    }

    // --- MACHINES ---
    public Task<Machine?> GetMachineAsync(string machineId, CancellationToken cancellationToken = default)
    {
        _machines.TryGetValue(machineId, out var machine);
        return Task.FromResult(machine);
    }

    public Task<IReadOnlyList<Machine>> ListMachinesAsync(string? status = null, string? machineType = null, string? lineGroupId = null, CancellationToken cancellationToken = default)
    {
        // Distinct by Id since machines are indexed by both Guid and CustomIdentifier
        var query = _machines.Values.GroupBy(m => m.Id).Select(g => g.First()).AsEnumerable();

        if (!string.IsNullOrEmpty(status))
            query = query.Where(m => string.Equals(m.Status, status, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(machineType))
            query = query.Where(m => string.Equals(m.MachineType, machineType, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(lineGroupId))
            query = query.Where(m => string.Equals(m.GroupId, lineGroupId, StringComparison.OrdinalIgnoreCase) ||
                                     m.LineGroupId?.ToString() == lineGroupId);

        return Task.FromResult<IReadOnlyList<Machine>>(query.ToList());
    }

    public Task<bool> UpdateMachineStatusAsync(string machineId, string status, string? reason = null, CancellationToken cancellationToken = default)
    {
        if (_machines.TryGetValue(machineId, out var machine))
        {
            machine.Status = status;
            machine.OperationalState = status;
            if (!string.IsNullOrEmpty(reason))
            {
                machine.DecommissionReason = reason;
            }
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<bool> SetMachineCustomFieldAsync(string machineId, string key, object? value, CancellationToken cancellationToken = default)
    {
        var fields = _machineCustomFields.GetOrAdd(machineId, _ => new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase));
        fields[key] = value;
        return Task.FromResult(true);
    }

    public Task<object?> GetMachineCustomFieldAsync(string machineId, string key, CancellationToken cancellationToken = default)
    {
        if (_machineCustomFields.TryGetValue(machineId, out var fields) && fields.TryGetValue(key, out var val))
        {
            return Task.FromResult<object?>(val);
        }
        return Task.FromResult<object?>(null);
    }

    // --- GROUPINGS ---
    public Task<object?> GetGroupAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (string.Equals(groupType, "machine", StringComparison.OrdinalIgnoreCase))
        {
            _machineGroups.TryGetValue(groupId, out var grp);
            return Task.FromResult<object?>(grp);
        }
        string key = $"{groupType}:{groupId}".ToLowerInvariant();
        if (_groupMemberships.ContainsKey(key))
        {
            return Task.FromResult<object?>(new { Id = groupId, GroupType = groupType });
        }
        return Task.FromResult<object?>(null);
    }

    public Task<IReadOnlyList<object>> ListGroupsAsync(string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (string.Equals(groupType, "machine", StringComparison.OrdinalIgnoreCase))
        {
            var groups = _machineGroups.Values.GroupBy(g => g.Id).Select(g => g.First()).Cast<object>().ToList();
            return Task.FromResult<IReadOnlyList<object>>(groups);
        }

        string prefix = $"{groupType.ToLowerInvariant()}:";
        var groupKeys = _groupMemberships.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => (object)new { Id = k[prefix.Length..], GroupType = groupType })
            .ToList();

        return Task.FromResult<IReadOnlyList<object>>(groupKeys);
    }

    public Task<IReadOnlyList<string>> GetGroupMembersAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        string key = $"{groupType}:{groupId}".ToLowerInvariant();
        if (_groupMemberships.TryGetValue(key, out var members))
        {
            return Task.FromResult<IReadOnlyList<string>>(members.ToList());
        }
        return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }

    public Task<bool> AddGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        string key = $"{groupType}:{groupId}".ToLowerInvariant();
        var set = _groupMemberships.GetOrAdd(key, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (set)
        {
            set.Add(memberId);
        }
        return Task.FromResult(true);
    }

    public Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        string key = $"{groupType}:{groupId}".ToLowerInvariant();
        if (_groupMemberships.TryGetValue(key, out var set))
        {
            lock (set)
            {
                return Task.FromResult(set.Remove(memberId));
            }
        }
        return Task.FromResult(false);
    }

    public Task<bool> IsGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        string key = $"{groupType}:{groupId}".ToLowerInvariant();
        if (_groupMemberships.TryGetValue(key, out var set))
        {
            lock (set)
            {
                return Task.FromResult(set.Contains(memberId));
            }
        }
        return Task.FromResult(false);
    }

    // --- TELEMETRY ---
    public Task<double?> GetLatestTelemetryValueAsync(string machineId, string metric, CancellationToken cancellationToken = default)
    {
        if (_telemetryStore.TryGetValue(machineId, out var metrics) &&
            metrics.TryGetValue(metric, out var series))
        {
            lock (series)
            {
                if (series.Count > 0)
                {
                    return Task.FromResult<double?>(series[^1].Value);
                }
            }
        }
        return Task.FromResult<double?>(null);
    }

    public Task<IReadOnlyList<(double Value, DateTimeOffset Timestamp)>> GetTelemetryHistoryAsync(string machineId, string metric, int count = 20, CancellationToken cancellationToken = default)
    {
        if (_telemetryStore.TryGetValue(machineId, out var metrics) &&
            metrics.TryGetValue(metric, out var series))
        {
            lock (series)
            {
                var takeCount = Math.Min(series.Count, count);
                var slice = series.Skip(series.Count - takeCount).ToList();
                return Task.FromResult<IReadOnlyList<(double, DateTimeOffset)>>(slice);
            }
        }
        return Task.FromResult<IReadOnlyList<(double, DateTimeOffset)>>(Array.Empty<(double, DateTimeOffset)>());
    }

    public Task EmitTelemetryAsync(string machineId, string metric, double value, Dictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
    {
        RecordTelemetry(machineId, metric, value);
        return Task.CompletedTask;
    }

    // --- TICKETS ---
    public Task<MaintenanceTicket?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        _tickets.TryGetValue(ticketId, out var ticket);
        return Task.FromResult(ticket);
    }

    public Task<IReadOnlyList<MaintenanceTicket>> ListTicketsAsync(string? status = null, string? machineId = null, string? priority = null, bool? isEscalated = null, CancellationToken cancellationToken = default)
    {
        var query = _tickets.Values.AsEnumerable();

        if (!string.IsNullOrEmpty(status))
            query = query.Where(t => string.Equals(t.Status, status, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(machineId) && Guid.TryParse(machineId, out var mGuid))
            query = query.Where(t => t.MachineId == mGuid);

        if (!string.IsNullOrEmpty(priority))
            query = query.Where(t => string.Equals(t.Priority, priority, StringComparison.OrdinalIgnoreCase));

        if (isEscalated.HasValue)
            query = query.Where(t => t.IsEscalated == isEscalated.Value);

        return Task.FromResult<IReadOnlyList<MaintenanceTicket>>(query.OrderByDescending(t => t.CreatedAt).ToList());
    }

    public Task<MaintenanceTicket> CreateTicketAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        if (ticket.Id == Guid.Empty)
            ticket.Id = Guid.NewGuid();

        if (ticket.CreatedAt == default)
            ticket.CreatedAt = DateTimeOffset.UtcNow;

        _tickets[ticket.Id] = ticket;
        return Task.FromResult(ticket);
    }

    public Task<bool> UpdateTicketStatusAsync(Guid ticketId, string status, string? notes = null, CancellationToken cancellationToken = default)
    {
        if (_tickets.TryGetValue(ticketId, out var ticket))
        {
            ticket.Status = status;
            if (!string.IsNullOrEmpty(notes))
            {
                ticket.Description = $"{ticket.Description}\n[Status Updated to {status}]: {notes}";
            }
            if (status == "Closed" || status == "Resolved")
            {
                ticket.ResolvedAt = DateTimeOffset.UtcNow;
            }
            else if (status == "InProgress" && !ticket.StartedAt.HasValue)
            {
                ticket.StartedAt = DateTimeOffset.UtcNow;
            }
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<bool> EscalateTicketAsync(Guid ticketId, string reason, string escalatedBy, string? target = null, CancellationToken cancellationToken = default)
    {
        if (_tickets.TryGetValue(ticketId, out var ticket))
        {
            var now = DateTimeOffset.UtcNow;
            if (!ticket.IsEscalated) ticket.EscalatedAt = now;
            ticket.IsEscalated = true;
            ticket.EscalationReason = reason;
            ticket.EscalatedBy = escalatedBy;
            if (!string.IsNullOrEmpty(target))
            {
                ticket.AssignedTo = target;
            }
            // One level up on the built-in matrix, as the database provider does.
            var matrix = EscalationMatrixDefaults.Create();
            ticket.EscalationLevel = Math.Min(matrix.Levels.Count, ticket.EscalationLevel + 1);
            ticket.EscalationLevelReachedAt = now;
            _escalationEvents.Add(new TicketEscalationEvent
            {
                TicketId = ticket.Id,
                Action = TicketEscalationActions.Escalated,
                Source = TicketEscalationSources.Lua,
                Level = ticket.EscalationLevel,
                LevelName = matrix.Level(ticket.EscalationLevel)?.Name,
                Reason = reason,
                Actor = escalatedBy,
                TargetLabel = target,
                OccurredAt = now
            });
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    // --- TASKS ---
    // Mirrors the backend's task board rules: keys per sequence, links to tickets, and the auto-close of a Resolved
    // ticket once its last blocking task is Done.

    private void Store(TaskBoardTask task)
    {
        lock (_taskGate)
        {
            task.TaskKey ??= TaskKeys.Format(++_taskSequence);
            task.SortOrder = _tasks.Values.Where(t => t.Status == task.Status).Select(t => t.SortOrder).DefaultIfEmpty(0).Max() + 1;
            _tasks[task.Id] = task;
        }
    }

    private TaskBoardTask? FindTask(string? idOrKey)
    {
        if (string.IsNullOrWhiteSpace(idOrKey)) return null;
        if (Guid.TryParse(idOrKey, out var id)) return _tasks.TryGetValue(id, out var byId) ? byId : null;
        var key = idOrKey.Trim();
        return _tasks.Values.FirstOrDefault(t => string.Equals(t.TaskKey, key, StringComparison.OrdinalIgnoreCase));
    }

    private MaintenanceTicket? FindTicket(string? idOrNumber)
    {
        if (string.IsNullOrWhiteSpace(idOrNumber)) return null;
        if (Guid.TryParse(idOrNumber, out var id)) return _tickets.TryGetValue(id, out var byId) ? byId : null;
        var number = idOrNumber.Trim();
        return _tickets.Values.FirstOrDefault(t => string.Equals(t.TicketNumber, number, StringComparison.OrdinalIgnoreCase));
    }

    private static TicketTaskLink NativeLink(MaintenanceTicket ticket, TaskBoardTask task, bool blocksClosure) => new()
    {
        MaintenanceTicketId = ticket.Id,
        OrganizationId = ticket.OrganizationId,
        Provider = TaskTrackerProviders.Heimdall,
        ExternalKey = task.TaskKey ?? task.Id.ToString(),
        ExternalId = task.Id.ToString(),
        Title = task.Title,
        Status = task.Status,
        StatusCategory = TaskBoardStatuses.Normalize(task.Status) ?? TaskStatusCategories.Unknown,
        Assignee = task.Assignee,
        BlocksClosure = blocksClosure,
        CreatedBy = "Lua",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private LuaTask View(TaskBoardTask task)
    {
        var id = task.Id.ToString();
        lock (_taskGate)
        {
            var tickets = _taskLinks.Where(l => l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId == id)
                .Select(l => _tickets.TryGetValue(l.MaintenanceTicketId, out var t)
                    ? new LuaTaskTicketRef(t.Id, t.TicketNumber, t.Title, t.Status, l.BlocksClosure) : null)
                .Where(r => r != null).Select(r => r!).ToList();
            var blockedBy = _dependencies.Where(d => d.BlockedTaskId == task.Id && _tasks.ContainsKey(d.BlockingTaskId))
                .Select(d => TaskBoardTaskRef.From(_tasks[d.BlockingTaskId])).OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
            var blocks = _dependencies.Where(d => d.BlockingTaskId == task.Id && _tasks.ContainsKey(d.BlockedTaskId))
                .Select(d => TaskBoardTaskRef.From(_tasks[d.BlockedTaskId])).OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
            var mentions = _mentionRows.Where(m => m.TaskId == task.Id && m.CommentId == null)
                .Select(m => new TaskMentionRef(m.Kind, m.TargetId, m.Label, TaskMentions.Url(m.Kind, m.TargetId))).ToList();
            return new LuaTask(task, tickets, new TaskBoardRelations(blockedBy, blocks, mentions, _comments.Count(c => c.TaskId == task.Id)));
        }
    }

    /// <summary>The mention targets this provider knows: tasks (label: key) and machines (label: name).</summary>
    private string? MentionLabel(string kind, string id)
    {
        if (!Guid.TryParse(id, out var guid)) return null;
        return kind switch
        {
            TaskMentionKinds.Task => _tasks.TryGetValue(guid, out var t) ? t.TaskKey ?? t.Title : null,
            TaskMentionKinds.Machine => _machines.Values.FirstOrDefault(m => m.Id == guid)?.Name,
            _ => null
        };
    }

    /// <summary>Replaces the mention rows of a task's description or comment (caller holds the gate).</summary>
    private List<TaskMentionRef> RewriteMentions(TaskBoardTask task, Guid? commentId, string? text)
    {
        _mentionRows.RemoveAll(m => m.TaskId == task.Id && m.CommentId == commentId);
        var resolved = new List<TaskMentionRef>();
        foreach (var token in TaskMentions.Parse(text))
        {
            if (token.Kind == null || TaskMentions.NormalizeId(token.Kind, token.Id) is not { } id || resolved.Any(r => r.Kind == token.Kind && r.Id == id)) continue;
            if (MentionLabel(token.Kind, id) is not { } label) continue;
            resolved.Add(new TaskMentionRef(token.Kind, id, label, TaskMentions.Url(token.Kind, id), commentId));
            _mentionRows.Add(new TaskBoardMention { OrganizationId = task.OrganizationId, TaskId = task.Id, CommentId = commentId, Kind = token.Kind, TargetId = id, Label = label });
        }
        return resolved;
    }

    /// <summary>Linked tickets see the task's new state; a Resolved ticket whose blocking tasks are all done closes.</summary>
    private void OnTaskChanged(TaskBoardTask task)
    {
        var id = task.Id.ToString();
        lock (_taskGate)
        {
            var links = _taskLinks.Where(l => l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId == id).ToList();
            foreach (var link in links)
            {
                bool wasDone = link.StatusCategory == TaskStatusCategories.Done;
                link.Title = task.Title;
                link.Status = task.Status;
                link.StatusCategory = TaskBoardStatuses.Normalize(task.Status) ?? TaskStatusCategories.Unknown;
                link.Assignee = task.Assignee;
                if (wasDone || link.StatusCategory != TaskStatusCategories.Done) continue;
                var blocking = _taskLinks.Where(l => l.MaintenanceTicketId == link.MaintenanceTicketId && l.BlocksClosure).ToList();
                if (blocking.All(l => l.StatusCategory == TaskStatusCategories.Done)
                    && _tickets.TryGetValue(link.MaintenanceTicketId, out var ticket) && ticket.Status == "Resolved")
                {
                    ticket.Status = "Closed";
                }
            }
        }
    }

    public Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default)
    {
        List<TaskBoardTask> tasks;
        lock (_taskGate)
        {
            tasks = TaskBoardQueries.Apply(_tasks.Values.ToList().AsQueryable(), filter ?? new TaskBoardFilter(), _taskLinks.ToList().AsQueryable(),
                _dependencies.ToList().AsQueryable(), _mentionRows.ToList().AsQueryable()).ToList();
        }
        return Task.FromResult<IReadOnlyList<LuaTask>>(tasks.Select(View).ToList());
    }

    public Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        return Task.FromResult(task == null ? null : View(task));
    }

    public Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default)
    {
        if (draft == null) return Task.FromResult<LuaTask?>(null);
        MaintenanceTicket? ticket = null;
        if (!string.IsNullOrWhiteSpace(draft.TicketId))
        {
            ticket = FindTicket(draft.TicketId);
            if (ticket == null) return Task.FromResult<LuaTask?>(null);
        }
        var task = TaskBoardRules.NewTask(draft, DateTimeOffset.UtcNow, "Lua", out _, ticket?.Priority, ticket?.IsLineStop ?? false);
        if (task == null) return Task.FromResult<LuaTask?>(null);
        task.OrganizationId = ticket?.OrganizationId;
        Store(task);
        lock (_taskGate) RewriteMentions(task, null, task.Description);
        if (ticket != null)
        {
            lock (_taskGate) _taskLinks.Add(NativeLink(ticket, task, draft.BlocksClosure));
        }
        return Task.FromResult<LuaTask?>(View(task));
    }

    public Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        if (task == null || changes == null) return Task.FromResult<LuaTask?>(null);
        string? error;
        if (TaskBoardDependencyRules.MovesToDone(task, changes) && View(task).View.IsBlocked) return Task.FromResult<LuaTask?>(null);
        lock (_taskGate)
        {
            var before = task.Status;
            error = TaskBoardRules.Apply(task, changes, DateTimeOffset.UtcNow);
            if (error == null && changes.Description != null) RewriteMentions(task, null, task.Description);
            if (error == null && before != task.Status)
            {
                task.SortOrder = _tasks.Values.Where(t => t.Status == task.Status && t.Id != task.Id).Select(t => t.SortOrder).DefaultIfEmpty(0).Max() + 1;
            }
        }
        if (error != null) return Task.FromResult<LuaTask?>(null);
        OnTaskChanged(task);
        return Task.FromResult<LuaTask?>(View(task));
    }

    public Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default) =>
        UpdateTaskAsync(idOrKey, new TaskBoardChanges { Status = status ?? string.Empty }, cancellationToken);

    public Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default)
    {
        var ticket = FindTicket(ticketIdOrNumber);
        if (ticket == null) return Task.FromResult<IReadOnlyList<TicketTaskLink>?>(null);
        lock (_taskGate)
        {
            return Task.FromResult<IReadOnlyList<TicketTaskLink>?>(_taskLinks.Where(l => l.MaintenanceTicketId == ticket.Id).OrderBy(l => l.CreatedAt).ToList());
        }
    }

    public Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default)
    {
        var ticket = FindTicket(ticketIdOrNumber);
        var task = FindTask(taskIdOrKey);
        if (ticket == null || task == null || !string.Equals(ticket.OrganizationId, task.OrganizationId, StringComparison.Ordinal))
        {
            return Task.FromResult<TicketTaskLink?>(null);
        }
        lock (_taskGate)
        {
            var id = task.Id.ToString();
            if (_taskLinks.Any(l => l.MaintenanceTicketId == ticket.Id && l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId == id))
            {
                return Task.FromResult<TicketTaskLink?>(null);
            }
            var link = NativeLink(ticket, task, blocksClosure);
            _taskLinks.Add(link);
            return Task.FromResult<TicketTaskLink?>(link);
        }
    }

    public async Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        var blocker = FindTask(blockerIdOrKey);
        if (task == null || blocker == null) return null;
        List<Guid> existing;
        lock (_taskGate) existing = _dependencies.Where(d => d.BlockedTaskId == task.Id).Select(d => d.BlockingTaskId).ToList();
        var refusal = await TaskBoardDependencyRules.CheckAsync(task, blocker, existing, ids =>
        {
            lock (_taskGate)
            {
                return Task.FromResult<IReadOnlyCollection<Guid>>(_dependencies.Where(d => ids.Contains(d.BlockedTaskId)).Select(d => d.BlockingTaskId).ToList());
            }
        });
        if (refusal != TaskDependencyRefusal.None) return null;
        lock (_taskGate)
        {
            _dependencies.Add(new TaskBoardTaskDependency { OrganizationId = task.OrganizationId, BlockedTaskId = task.Id, BlockingTaskId = blocker.Id, CreatedBy = "Lua" });
        }
        return View(task);
    }

    public Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        var blocker = FindTask(blockerIdOrKey);
        if (task == null || blocker == null) return Task.FromResult<LuaTask?>(null);
        int removed;
        lock (_taskGate) removed = _dependencies.RemoveAll(d => d.BlockedTaskId == task.Id && d.BlockingTaskId == blocker.Id);
        return Task.FromResult(removed == 0 ? null : View(task));
    }

    public Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        return Task.FromResult(task == null ? null : (IReadOnlyList<TaskBoardTaskRef>?)View(task).View.BlockedBy);
    }

    public Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        if (task == null) return Task.FromResult<IReadOnlyList<LuaTaskComment>?>(null);
        lock (_taskGate)
        {
            return Task.FromResult<IReadOnlyList<LuaTaskComment>?>(_comments.Where(c => c.TaskId == task.Id).OrderBy(c => c.CreatedAt)
                .Select(c => new LuaTaskComment(c, _mentionRows.Where(m => m.CommentId == c.Id)
                    .Select(m => new TaskMentionRef(m.Kind, m.TargetId, m.Label, TaskMentions.Url(m.Kind, m.TargetId), c.Id)).ToList()))
                .ToList());
        }
    }

    public Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default)
    {
        var task = FindTask(idOrKey);
        var text = body?.Trim() ?? string.Empty;
        if (task == null || text.Length == 0 || text.Length > TaskBoardRules.MaxCommentLength) return Task.FromResult<LuaTaskComment?>(null);
        lock (_taskGate)
        {
            var comment = new TaskBoardComment { OrganizationId = task.OrganizationId, TaskId = task.Id, AuthorName = "Lua script", Body = text };
            _comments.Add(comment);
            return Task.FromResult<LuaTaskComment?>(new LuaTaskComment(comment, RewriteMentions(task, comment.Id, text)));
        }
    }

    public Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default)
    {
        var canonical = TaskMentionKinds.Normalize(kind);
        var target = canonical == null ? null : TaskMentions.NormalizeId(canonical, id);
        return Task.FromResult(canonical == null || target == null ? null : MentionLabel(canonical, target));
    }

    /// <summary>The organization overview grouped by assignee text or status (this provider knows no people: mine / team answer null).</summary>
    public Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default)
    {
        var scope = request?.Scope ?? TaskBoardOverviewScopes.Organization;
        var groupBy = request?.GroupBy ?? TaskBoardOverviewGroupings.Assignee;
        if (request == null || scope != TaskBoardOverviewScopes.Organization || groupBy == TaskBoardOverviewGroupings.PersonnelGroup) return Task.FromResult<TaskBoardOverview?>(null);
        List<TaskBoardTask> tasks;
        HashSet<Guid> blocked;
        lock (_taskGate)
        {
            tasks = _tasks.Values.ToList();
            blocked = _dependencies.Where(d => _tasks.TryGetValue(d.BlockingTaskId, out var b) && b.Status != TaskBoardStatuses.Done).Select(d => d.BlockedTaskId).ToHashSet();
        }
        var (dueSoonDays, open) = TaskBoardOverviewBuilder.Limits(request);
        return Task.FromResult<TaskBoardOverview?>(TaskBoardOverviewBuilder.Build(tasks, blocked, scope, groupBy,
            t => t.Assignee == null ? Array.Empty<TaskBoardOverviewKey>() : new[] { new TaskBoardOverviewKey("name:" + t.Assignee.ToLowerInvariant(), t.Assignee) },
            DateTimeOffset.UtcNow, dueSoonDays, open));
    }

    /// <summary>Adds a link to an external tracker issue (tests: <c>tasks.links</c> lists them with their cached status).</summary>
    public void AddExternalLink(TicketTaskLink link)
    {
        lock (_taskGate) _taskLinks.Add(link);
    }

    // --- ESCALATIONS (built-in default matrix; history of escalations made through this provider) ---
    public Task<TicketEscalationState?> GetTicketEscalationAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        if (!_tickets.TryGetValue(ticketId, out var ticket)) return Task.FromResult<TicketEscalationState?>(null);
        var events = _escalationEvents.Where(e => e.TicketId == ticketId).ToList();
        return Task.FromResult<TicketEscalationState?>(TicketEscalationState.Build(ticket, EscalationMatrixDefaults.Create(), 0, events, DateTimeOffset.UtcNow));
    }

    public Task<EscalationMatrixSnapshot> GetEscalationMatrixAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new EscalationMatrixSnapshot(EscalationMatrixDefaults.Create(), 0, true));
    // --- END ESCALATIONS ---
}
