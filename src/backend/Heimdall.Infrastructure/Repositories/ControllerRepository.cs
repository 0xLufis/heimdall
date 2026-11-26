using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Infrastructure.Repositories;

public class ControllerRepository : IControllerRepository
{
    private readonly AppDbContext _context;
    private readonly ICommandSigner? _commandSigner;

    /// <param name="context">Database context.</param>
    /// <param name="commandSigner">Signs queued agent commands; without it (or without a usable key) they are queued unsigned and agents with a <c>ServerPublicKey</c> reject them.</param>
    public ControllerRepository(AppDbContext context, ICommandSigner? commandSigner = null)
    {
        _context = context;
        _commandSigner = commandSigner;
    }

    public async Task<List<ClientPc>> GetAllAsync()
    {
        return await _context.ClientPcs
            .AsSplitQuery()
            .Include(c => c.ControlledMachines)
            .Include(c => c.ResponsibleTeams)
            .Include(c => c.InventoryItems)
                .ThenInclude(i => i.Children)
                    .ThenInclude(c => c.Children)
            .ToListAsync();
    }

    public async Task<ClientPc?> GetByIdAsync(Guid id)
    {
        return await _context.ClientPcs
            .Include(pc => pc.ControlledMachines)
            .Include(pc => pc.ResponsibleTeams)
            .Include(pc => pc.InventoryItems)
            .FirstOrDefaultAsync(pc => pc.Id == id);
    }

    public async Task<ClientPc> CreateAsync(ClientPc pc)
    {
        _context.ClientPcs.Add(pc);
        await _context.SaveChangesAsync();
        return pc;
    }

    public async Task<ClientPcUpsertResult> UpsertReportedDeviceAsync(ClientPc pc, Func<Task<bool>>? admitNewDevice = null, ReportedInventoryScope? scope = null)
    {
        scope ??= ReportedInventoryScope.NothingComplete;
        // Agent reports run without a tenant scope: the identity rules below are what keeps one device
        // from overwriting another. There is deliberately no host name fallback (host names are not unique
        // and are chosen by whoever runs the agent).
        var reportedId = pc.MachineIdentifier?.Trim();
        ClientPc? targetPc = null;
        if (!string.IsNullOrEmpty(reportedId))
        {
            targetPc = await _context.ClientPcs
                .Include(x => x.InventoryItems)
                .WithMachineIdentifier(reportedId)
                .FirstOrDefaultAsync();
        }

        var existingByMac = string.IsNullOrEmpty(pc.MacAddress) ? null : await _context.ClientPcs
            .Include(x => x.InventoryItems)
            .FirstOrDefaultAsync(x => x.MacAddress == pc.MacAddress);

        if (targetPc == null && existingByMac != null)
        {
            if (!string.IsNullOrEmpty(existingByMac.MachineIdentifier) && existingByMac.MachineIdentifier != reportedId)
            {
                return new ClientPcUpsertResult(pc, InventoryChanged: false,
                    Rejection: $"MAC address {pc.MacAddress} belongs to client PC {existingByMac.Id}, which reports another machine identifier");
            }
            // Registered by an operator (MAC only) and reporting for the first time: adopt it.
            targetPc = existingByMac;
        }

        if (targetPc == null)
        {
            if (admitNewDevice != null && !await admitNewDevice())
            {
                return new ClientPcUpsertResult(pc, InventoryChanged: false, Rejection: "automatic registration of unknown devices is at its limit");
            }
            pc.MachineIdentifier = string.IsNullOrEmpty(reportedId) ? pc.MachineIdentifier : reportedId;
            // The report's own metadata slices only: never server-managed keys, and no empty document.
            pc.SystemMetadata = AgentMetadataToStore(null, pc.SystemMetadata, scope.MetadataSlices);
            // Reported hardware belongs to the PC's organisation (none for an automatically registered device).
            if (pc.InventoryItems != null)
            {
                foreach (var item in pc.InventoryItems)
                {
                    item.OrganizationId = pc.OrganizationId;
                    item.ParentId = null;
                }
                // A new device has no stored items: parents can only be components of this report.
                LinkReportedParents(scope.Parents, ReportedRows(pc.InventoryItems), Array.Empty<BaseInventoryItem>());
            }
            _context.ClientPcs.Add(pc);
            await _context.SaveChangesAsync();
            return new ClientPcUpsertResult(pc, InventoryChanged: true);
        }

        // The device's first report on a PC an organisation user registered (or re-addressed) before it reported: the
        // MAC address or machine identifier the claim named is no proof that the device is that organisation's (security
        // review r9 B-4: another site's device could be captured by pre-registering it). The PC is adopted without an
        // organisation, read-only for tenants and not commandable by them, and the claim stays for a system administrator
        // to confirm with PUT api/v1/ClientPc/{id}/organization.
        string? pendingClaim = null;
        if (targetPc.LastOnline == null && targetPc.OrganizationId != null
            && Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(targetPc.SystemMetadata) is { } claimed)
        {
            pendingClaim = claimed;
            targetPc.OrganizationId = null;
        }

        if (scope.IsReplay)
        {
            // A report the agent replays from its spool after an outage: older than what the device last reported, so it
            // changes nothing of the stored state. It only proves the device is reachable again (its receive time).
            var reachable = pc.LastOnline is { } replayedOnline && (targetPc.LastOnline is not { } storedOnline || replayedOnline > storedOnline);
            if (reachable) targetPc.LastOnline = pc.LastOnline;
            if (reachable || pendingClaim != null) await _context.SaveChangesAsync();
            return new ClientPcUpsertResult(targetPc, InventoryChanged: pendingClaim != null, PendingOrganizationClaim: pendingClaim);
        }

        // Volatile live values (last seen, free disk, CPU / RAM; in the metadata the PLC driver health counters, the report's
        // trigger and the live PLC values, VolatileReportFields) are stored but do not count as an inventory change: they
        // arrive with every report and are pushed live over SignalR or read with the next list.
        bool changed = false;
        bool inventoryChanged = pendingClaim != null;

        // A new network adapter on the device itself: take the MAC address unless another PC holds it.
        if (!string.IsNullOrEmpty(pc.MacAddress) && targetPc.MacAddress != pc.MacAddress &&
            (existingByMac == null || existingByMac.Id == targetPc.Id))
        {
            targetPc.MacAddress = pc.MacAddress;
            inventoryChanged = true;
        }

        if (!string.IsNullOrEmpty(reportedId) && targetPc.MachineIdentifier != reportedId)
        {
            targetPc.MachineIdentifier = reportedId;
            inventoryChanged = true;
        }

        if (targetPc.Hostname != pc.Hostname) { targetPc.Hostname = pc.Hostname; inventoryChanged = true; }

        // Only forward in time (the ingestion sets the receive time; several backend instances, or the PLC path, may store
        // a later one first).
        if (pc.LastOnline is { } reportedOnline && (targetPc.LastOnline is not { } knownOnline || reportedOnline > knownOnline))
        {
            targetPc.LastOnline = reportedOnline;
            changed = true;
        }

        // The ingestion stores only IP literals (null otherwise); a report without one keeps a valid stored address but
        // clears one stored before addresses were checked (the web app builds .rdp files and dwmrc:// links from it).
        if (!string.IsNullOrEmpty(pc.IpAddress)
                ? targetPc.IpAddress != pc.IpAddress
                : targetPc.IpAddress != null && !Heimdall.Contracts.Sanitization.IpAddressLiteral.IsValid(targetPc.IpAddress))
        {
            targetPc.IpAddress = string.IsNullOrEmpty(pc.IpAddress) ? null : pc.IpAddress;
            inventoryChanged = true;
        }

        if (pc.FreeDiskSpace != null)
        {
            targetPc.FreeDiskSpace = pc.FreeDiskSpace;
            changed = true;
        }

        // The report replaces the metadata slices it carries (OS block, industrial-OT keys); the others keep their
        // stored values (a heartbeat has no OS block), and operator-managed links (remote access, PLC memory
        // descriptor) are not the agent's to delete.
        var mergedMetadata = AgentMetadataToStore(targetPc.SystemMetadata, pc.SystemMetadata, scope.MetadataSlices);
        if (mergedMetadata != null && !SameJson(targetPc.SystemMetadata, mergedMetadata))
        {
            if (VolatileReportFields.SameIgnoringVolatile(targetPc.SystemMetadata, mergedMetadata)) changed = true;
            else inventoryChanged = true;
            targetPc.SystemMetadata = mergedMetadata;
        }

        if (pc.ResourceAverages != null)
        {
            targetPc.ResourceAverages = pc.ResourceAverages;
            changed = true;
        }

        if (pc.InventoryItems != null)
        {
            var reportedHardwares = pc.InventoryItems.OfType<PcHardware>().ToList();
            var existingHardwares = targetPc.InventoryItems.OfType<PcHardware>().ToList();
            var reportedNames = new HashSet<string>(reportedHardwares.Select(h => h.Name));

            // An item the report does not name is gone only when the report carries its whole family: a heartbeat
            // without the hardware slice, a component left out for size or a failed contributor deletes nothing.
            var toRemove = existingHardwares
                .Where(h => !reportedNames.Contains(h.Name) &&
                            Heimdall.Contracts.Inventory.ReportedInventoryFamilies.Of(h.Name) is { } family && scope.CompleteFamilies.Contains(family))
                .ToList();
            if (toRemove.Count > 0)
            {
                // The parent foreign key cascades: a child of a removed item (another reported component, an operator's
                // part) would be deleted with it. It stays, without the parent.
                var removedIds = toRemove.Select(r => r.Id).ToList();
                var orphans = await _context.InventoryItems.IgnoreQueryFilters()
                    .Where(i => i.ParentId != null && removedIds.Contains(i.ParentId.Value) && !removedIds.Contains(i.Id))
                    .ToListAsync();
                foreach (var orphan in orphans) orphan.ParentId = null;
            }
            foreach (var rem in toRemove)
            {
                targetPc.InventoryItems.Remove(rem);
                _context.InventoryItems.Remove(rem);
                inventoryChanged = true;
            }

            // The stored row each reported component is (or becomes): parents are linked to these, never to the
            // throw-away ids the mapper gave this report's objects.
            var rows = new Dictionary<string, BaseInventoryItem>(StringComparer.Ordinal);
            foreach (var reported in reportedHardwares)
            {
                var existing = existingHardwares.FirstOrDefault(h => h.Name == reported.Name);
                if (existing != null)
                {
                    // Compare the metadata by content: two JsonDocument instances are never reference-equal,
                    // which used to rewrite every hardware row on every report.
                    if (existing.Type != reported.Type || existing.Capacity != reported.Capacity || !SameJson(existing.Metadata, reported.Metadata))
                    {
                        // Stored either way; only a difference beyond the volatile fields (driver counters, trigger, live PLC
                        // values of the industrial-OT component) is an inventory change.
                        if (existing.Type != reported.Type || existing.Capacity != reported.Capacity
                            || !VolatileReportFields.SameIgnoringVolatile(existing.Metadata, reported.Metadata))
                        {
                            inventoryChanged = true;
                        }
                        else
                        {
                            changed = true;
                        }
                        existing.Type = reported.Type;
                        existing.Capacity = reported.Capacity;
                        existing.Metadata = reported.Metadata;
                    }
                    rows.TryAdd(reported.Name, existing);
                }
                else
                {
                    reported.ClientPcId = targetPc.Id;
                    reported.OrganizationId = targetPc.OrganizationId;
                    reported.ParentId = null;
                    _context.Add(reported);
                    rows.TryAdd(reported.Name, reported);
                    inventoryChanged = true;
                }
            }

            inventoryChanged |= LinkReportedParents(scope.Parents, rows, targetPc.InventoryItems.ToList());
        }

        // Reported hardware follows its PC's organisation: without one the rows are "global" and every tenant
        // reads them through the inventory endpoints. Re-stamped on every report, so a PC moved to another
        // organisation takes its hardware along with its next report.
        foreach (var hardware in targetPc.InventoryItems.OfType<PcHardware>())
        {
            if (hardware.OrganizationId != targetPc.OrganizationId)
            {
                hardware.OrganizationId = targetPc.OrganizationId;
                inventoryChanged = true;
            }
        }

        if (changed || inventoryChanged)
        {
            await _context.SaveChangesAsync();
        }
        return new ClientPcUpsertResult(targetPc, inventoryChanged, PendingOrganizationClaim: pendingClaim);
    }

    /// <summary>The first reported row of each component name.</summary>
    private static Dictionary<string, BaseInventoryItem> ReportedRows(IEnumerable<BaseInventoryItem> reported)
    {
        var rows = new Dictionary<string, BaseInventoryItem>(StringComparer.Ordinal);
        foreach (var item in reported) rows.TryAdd(item.Name, item);
        return rows;
    }

    /// <summary>
    /// Links reported components to the parent their payload names, after they were matched to their stored rows: a
    /// <c>ParentComponentId</c> only when it is the id of a stored item of this client PC (the agent cannot know other ids,
    /// and must not attach its components to another device's or tenant's items), otherwise the component of this report
    /// or the stored item of the client PC named <c>ParentComponentName</c>. A link that would make a component its own
    /// ancestor is not made; an unresolved parent leaves the stored link as it is. Returns whether a stored link changed.
    /// </summary>
    /// <param name="hints">The parents the report names, per component.</param>
    /// <param name="rows">The stored (or newly added) row of each reported component, by name.</param>
    /// <param name="storedItems">The client PC's stored items that remain after this report.</param>
    private static bool LinkReportedParents(IReadOnlyList<ReportedParentHint> hints, IReadOnlyDictionary<string, BaseInventoryItem> rows, IReadOnlyCollection<BaseInventoryItem> storedItems)
    {
        if (hints.Count == 0) return false;
        var byId = new Dictionary<Guid, BaseInventoryItem>();
        foreach (var item in storedItems.Concat(rows.Values)) byId.TryAdd(item.Id, item);

        bool changed = false;
        foreach (var hint in hints)
        {
            if (!rows.TryGetValue(hint.ComponentName, out var child)) continue;

            BaseInventoryItem? parent = null;
            if (hint.ParentId is { } parentId)
            {
                parent = storedItems.FirstOrDefault(i => i.Id == parentId);
            }
            if (parent == null && !string.IsNullOrEmpty(hint.ParentName))
            {
                parent = rows.Values.FirstOrDefault(i => string.Equals(i.Name, hint.ParentName, StringComparison.OrdinalIgnoreCase))
                    ?? storedItems.FirstOrDefault(i => string.Equals(i.Name, hint.ParentName, StringComparison.OrdinalIgnoreCase));
            }
            if (parent == null || parent.Id == child.Id || child.ParentId == parent.Id || IsAncestorOrSelf(child.Id, parent, byId)) continue;

            child.ParentId = parent.Id;
            changed = true;
        }
        return changed;
    }

    /// <summary>True when <paramref name="id"/> is <paramref name="item"/> or one of its ancestors (a link to it would close a cycle).</summary>
    private static bool IsAncestorOrSelf(Guid id, BaseInventoryItem item, IReadOnlyDictionary<Guid, BaseInventoryItem> byId)
    {
        var seen = new HashSet<Guid>();
        for (BaseInventoryItem? current = item; current != null && seen.Add(current.Id);)
        {
            if (current.Id == id) return true;
            current = current.ParentId is { } next && byId.TryGetValue(next, out var parent) ? parent : null;
        }
        return false;
    }

    /// <summary>
    /// The <c>system_metadata</c> to store after a report: the stored document with the report's slices replaced, or null
    /// when the report carries none (nothing to write), or when there is nothing stored and nothing to store.
    /// </summary>
    private static JsonDocument? AgentMetadataToStore(JsonDocument? stored, JsonDocument? reported, Heimdall.Contracts.Inventory.AgentMetadataSlices slices)
    {
        if (reported == null || slices == Heimdall.Contracts.Inventory.AgentMetadataSlices.None) return null;
        var merged = Heimdall.Contracts.Inventory.ComponentLinkResolver.MergeAgentMetadata(stored, reported, slices);
        return stored == null && !merged.RootElement.EnumerateObject().Any() ? null : merged;
    }

    /// <summary>
    /// True when both documents hold the same JSON value (both null counts as equal): property order, white space, string
    /// escapes and number notation do not matter. A document read back from a PostgreSQL <c>jsonb</c> column is in jsonb's
    /// canonical text (keys reordered, <c>": "</c> and <c>", "</c> separators), so comparing the raw text made every report
    /// an inventory change: every hardware row and the metadata rewritten, the inventory caches cleared and
    /// <c>InventoryUpdated</c> broadcast on every heartbeat.
    /// </summary>
    private static bool SameJson(JsonDocument? a, JsonDocument? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    public async Task<ClientPc?> UpdateAsync(
        Guid id,
        string? name,
        string? hostname,
        string? macAddress,
        string? pinnedObjectHandle,
        List<Guid>? controlledMachineIds)
    {
        var pc = await _context.ClientPcs
            .Include(c => c.ControlledMachines)
            .Include(c => c.ResponsibleTeams)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (pc == null) return null;
        // Shared (organisation-less) PCs are read-only for tenants (403); another organisation's PC is not found above.
        TenantWriteScope.EnsureMayChange(_context, pc.OrganizationId);

        // null = leave the pin unchanged; an empty string removes it (unpin).
        if (pinnedObjectHandle != null) pc.PinnedObjectHandle = string.IsNullOrWhiteSpace(pinnedObjectHandle) ? null : pinnedObjectHandle.Trim();
        if (!string.IsNullOrEmpty(name)) pc.Name = name;
        if (!string.IsNullOrEmpty(hostname)) pc.Hostname = hostname;
        if (!string.IsNullOrEmpty(macAddress) && macAddress != pc.MacAddress)
        {
            pc.MacAddress = macAddress;
            // A tenant re-addressing a PC that never reported claims whichever device has that address: the claim
            // waits for a system administrator when the device reports (security review r9 B-4).
            if (_context.CurrentOrganizationId != null && pc.LastOnline == null && pc.OrganizationId != null)
            {
                pc.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithOrganizationClaim(pc.SystemMetadata, pc.OrganizationId, DateTimeOffset.UtcNow);
            }
        }

        if (controlledMachineIds != null)
        {
            // A binding belongs to both ends: a station the caller may not change (a shared, organisation-less one for a
            // tenant) is neither bound nor unbound here. Unchanged bindings stay; unknown or invisible ids are ignored.
            var wanted = controlledMachineIds.ToHashSet();
            foreach (var bound in pc.ControlledMachines.Where(m => !wanted.Contains(m.Id)).ToList())
            {
                TenantWriteScope.EnsureMayChange(_context, bound.OrganizationId);
                pc.ControlledMachines.Remove(bound);
            }
            foreach (var machineId in wanted.Where(id => pc.ControlledMachines.All(m => m.Id != id)))
            {
                var existingMachine = await _context.Machines.FindAsync(machineId);
                if (existingMachine == null) continue;
                TenantWriteScope.EnsureMayChange(_context, existingMachine.OrganizationId);
                pc.ControlledMachines.Add(existingMachine);
            }
        }

        await _context.SaveChangesAsync();
        return pc;
    }

    public async Task<ClientPc?> SetVncEndpointAsync(Guid id, Heimdall.Contracts.Inventory.RemoteAccessEndpointDto? vnc)
    {
        var pc = await _context.ClientPcs.FirstOrDefaultAsync(c => c.Id == id);
        if (pc == null) return null;
        TenantWriteScope.EnsureMayChange(_context, pc.OrganizationId);

        pc.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithVnc(pc.SystemMetadata, vnc);
        await _context.SaveChangesAsync();
        return pc;
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        var pc = await _context.ClientPcs.FindAsync(id);
        if (pc == null) return false;
        TenantWriteScope.EnsureMayChange(_context, pc.OrganizationId);
        _context.ClientPcs.Remove(pc);
        await _context.SaveChangesAsync();
        return true;
    }

    public Task<bool> MachineIdentifierInUseAsync(string machineIdentifier) =>
        _context.ClientPcs.IgnoreQueryFilters().AnyAsync(p => p.MachineIdentifier == machineIdentifier);

    public async Task<int> GetCountAsync()
    {
        return await _context.ClientPcs.CountAsync();
    }

    public async Task<int> GetActiveCountAsync(TimeSpan activeThreshold)
    {
        var threshold = DateTimeOffset.UtcNow.Subtract(activeThreshold);
        return await _context.ClientPcs.CountAsync(c => c.LastOnline >= threshold);
    }

    public async Task<List<ClientPc>> GetRecentClientsAsync(int count)
    {
        return await _context.ClientPcs
            .OrderByDescending(c => c.LastOnline)
            .Take(count)
            .ToListAsync();
    }

    public async Task<DiagnosticSnapshot> CreateDiagnosticSnapshotAsync(Guid clientPcId, string userId, string? userName, string? orgId)
    {
        var pc = await _context.ClientPcs
            .AsSplitQuery()
            .Include(c => c.ControlledMachines)
            .Include(c => c.ResponsibleTeams)
            .Include(c => c.InventoryItems)
            .Include(c => c.Events)
            .FirstOrDefaultAsync(c => c.Id == clientPcId);

        if (pc == null)
        {
            throw new KeyNotFoundException($"ClientPc with ID '{clientPcId}' not found.");
        }

        // The client PC's organization owns the snapshot; the caller's only for an organization-less PC
        // (a platform administrator's active organization must not re-home another tenant's snapshot).
        var organizationId = pc.OrganizationId ?? orgId;
        var snapshotId = Guid.NewGuid();
        var capturedAt = DateTimeOffset.UtcNow;

        var snapshotData = new
        {
            SnapshotId = snapshotId,
            ClientPcId = pc.Id,
            Hostname = pc.Hostname ?? pc.Name,
            pc.MachineIdentifier,
            pc.MacAddress,
            pc.IpAddress,
            pc.LastOnline,
            CapturedAtUtc = capturedAt,
            CapturedBy = new { UserId = userId, UserName = userName },
            ResourceMetrics = new
            {
                CpuUsageAverage = pc.ResourceAverages?.CpuUsageAverage ?? 0,
                RamUsageAverage = pc.ResourceAverages?.RamUsageAverage ?? 0,
                Disk = pc.FreeDiskSpace != null ? new
                {
                    pc.FreeDiskSpace.TotalFreeGB,
                    pc.FreeDiskSpace.OsDriveFreeGB,
                    pc.FreeDiskSpace.Drives
                } : null
            },
            HardwareComponents = pc.InventoryItems.Select(i => new
            {
                i.Id,
                i.Name,
                i.DisplayName,
                ItemType = i.GetType().Name,
                i.Technology,
                Metadata = i.Metadata
            }).ToList(),
            ControlledStations = pc.ControlledMachines.Select(m => new
            {
                m.Id,
                m.Name,
                m.CustomIdentifier,
                m.MachineType
            }).ToList(),
            RecentEvents = pc.Events.OrderByDescending(e => e.Timestamp).Take(25).Select(e => new
            {
                e.Id,
                e.Source,
                e.Level,
                e.Message,
                e.Timestamp
            }).ToList(),
            SystemMetadata = pc.SystemMetadata
        };

        string jsonPayload = JsonSerializer.Serialize(snapshotData, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        // Compute SHA-256 integrity hash
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(jsonPayload));
        string payloadHash = Convert.ToHexString(hashBytes).ToLowerInvariant();

        var snapshot = new DiagnosticSnapshot
        {
            Id = snapshotId,
            ClientPcId = pc.Id,
            Hostname = pc.Hostname ?? pc.Name,
            MachineIdentifier = pc.MachineIdentifier,
            CapturedByUserId = userId,
            CapturedByUserName = userName,
            CapturedAtUtc = capturedAt,
            SnapshotPayloadJson = jsonPayload,
            PayloadHashSha256 = payloadHash,
            OrganizationId = organizationId
        };

        _context.DiagnosticSnapshots.Add(snapshot);

        // Record AuditLog for compliance
        var auditLog = new AuditLog
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            UserName = userName,
            Action = "DIAGNOSTIC_SNAPSHOT",
            EntityType = "ClientPc",
            EntityId = pc.Id.ToString(),
            NewValuesJson = JsonSerializer.Serialize(new
            {
                SnapshotId = snapshot.Id,
                Hostname = snapshot.Hostname,
                PayloadHash = payloadHash,
                ComponentsCount = pc.InventoryItems.Count
            }),
            OrganizationId = organizationId,
            Timestamp = DateTimeOffset.UtcNow
        };
        _context.AuditLogs.Add(auditLog);

        // Record operational AgentEvent
        var agentEvent = new AgentEvent
        {
            Id = Guid.NewGuid(),
            ClientPcId = pc.Id,
            Source = "DiagnosticSnapshot",
            Level = "Information",
            Message = $"Diagnostic snapshot '{snapshot.Id}' captured by {userName ?? userId} (SHA256: {payloadHash[..12]}...)",
            Timestamp = DateTime.UtcNow,
            OrganizationId = organizationId
        };
        _context.AgentEvents.Add(agentEvent);

        // Queue command for edge agent to immediately re-sync state
        var cmd = new QueuedAgentCommand
        {
            Id = Guid.NewGuid(),
            ClientPcId = pc.Id,
            Type = "TRIGGER_DIAGNOSTIC_SNAPSHOT",
            Payload = JsonSerializer.Serialize(new { SnapshotId = snapshot.Id }),
            CreatedBy = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(userName ?? userId, 255),
            CreatedAt = DateTimeOffset.UtcNow,
            OrganizationId = organizationId
        };
        // Commands are delivered only to the device whose machine identifier they name.
        cmd.TargetMachineIdentifier = pc.MachineIdentifier;
        if (_commandSigner is { CanSign: true } && !string.IsNullOrWhiteSpace(pc.MachineIdentifier))
        {
            _commandSigner.Sign(cmd, pc.MachineIdentifier);
        }
        _context.QueuedAgentCommands.Add(cmd);

        await _context.SaveChangesAsync();
        return snapshot;
    }

    /// <summary>
    /// Snapshots carry no tenant filter of their own: they are visible exactly when their client PC is
    /// (the <c>ClientPcs</c> query filter applies inside the subquery).
    /// </summary>
    private IQueryable<DiagnosticSnapshot> VisibleSnapshots() =>
        _context.DiagnosticSnapshots.Where(s => _context.ClientPcs.Any(p => p.Id == s.ClientPcId));

    public async Task<List<DiagnosticSnapshot>> GetSnapshotsByClientPcIdAsync(Guid clientPcId, int limit = 20)
    {
        return await VisibleSnapshots()
            .Where(s => s.ClientPcId == clientPcId)
            .OrderByDescending(s => s.CapturedAtUtc)
            .Take(limit)
            .ToListAsync();
    }

    public async Task<AgentCrashReport?> AddCrashReportAsync(AgentCrashReport report)
    {
        report.Reason = Truncate(report.Reason, 1000) ?? string.Empty;
        report.ExceptionType = Truncate(report.ExceptionType, 512);
        report.StackTrace = Truncate(report.StackTrace, AgentCrashReport.MaxTextLength);
        report.EnvironmentInfo = Truncate(report.EnvironmentInfo, AgentCrashReport.MaxTextLength);
        report.MachineIdentifier = Truncate(report.MachineIdentifier, 128) ?? string.Empty;
        report.Hostname = Truncate(report.Hostname, 255) ?? string.Empty;
        report.ReceivedAtUtc = DateTimeOffset.UtcNow;

        // Matched by machine identifier only, like every agent report. Host names are not unique across
        // organisations and the agent key is shared by the whole fleet, so a host-name match would let any agent
        // pin a crash report and a Critical event on another tenant's PC. A report that matches no client PC is
        // not stored: it would be a row without an organisation, which every tenant sees, written by whoever holds
        // the agent key.
        if (string.IsNullOrWhiteSpace(report.MachineIdentifier)) return null;
        var pc = await _context.ClientPcs.WithMachineIdentifier(report.MachineIdentifier).FirstOrDefaultAsync();
        if (pc == null) return null;

        report.ClientPcId = pc.Id;
        report.OrganizationId = pc.OrganizationId;
        _context.AgentEvents.Add(new AgentEvent
        {
            Id = Guid.NewGuid(),
            ClientPcId = pc.Id,
            Source = "AgentCrash",
            Level = "Critical",
            Message = Truncate($"Agent crashed (exit code {report.ExitCode}): {report.Reason}", 1000)!,
            Timestamp = report.CrashedAtUtc.UtcDateTime,
            OrganizationId = pc.OrganizationId
        });

        _context.AgentCrashReports.Add(report);
        await _context.SaveChangesAsync();
        return report;
    }

    public async Task<List<AgentCrashReport>> GetCrashReportsAsync(Guid? clientPcId, string? machineIdentifier, int limit)
    {
        var query = _context.AgentCrashReports.AsNoTracking();
        // Rows with neither a client PC nor an organisation were stored unattributed by older versions (any holder of
        // the agent key could write them): platform data, not shown to tenants.
        if (_context.CurrentOrganizationId != null) query = query.Where(r => r.ClientPcId != null || r.OrganizationId != null);
        if (clientPcId.HasValue) query = query.Where(r => r.ClientPcId == clientPcId);
        if (!string.IsNullOrWhiteSpace(machineIdentifier)) query = query.Where(r => r.MachineIdentifier == machineIdentifier);
        return await query.OrderByDescending(r => r.CrashedAtUtc).Take(limit).ToListAsync();
    }

    private static string? Truncate(string? value, int max) => value == null ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value, max);

    public async Task<DiagnosticSnapshot?> GetSnapshotByIdAsync(Guid snapshotId)
    {
        return await VisibleSnapshots()
            .FirstOrDefaultAsync(s => s.Id == snapshotId);
    }
}
