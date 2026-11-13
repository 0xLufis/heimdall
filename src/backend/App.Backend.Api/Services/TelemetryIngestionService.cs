namespace App.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using App.Backend.Api.Hubs;
using App.Backend.Api.Services.Telemetry;
using App.Contracts.Telemetry;
using App.Infrastructure.Repositories;
using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Protos;
using App.Shared.Protos.Telemetry;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Core implementation of industrial telemetry ingestion, inventory merging,
/// ADS PLC memory unmarshalling, and real-time SignalR dissemination.
/// </summary>
public class TelemetryIngestionService : ITelemetryIngestionService
{
    private static class ComponentNames
    {
        public const string Events = "Events";
        public const string OsEnvironment = "OS Environment";
        public const string OsDriverTelemetry = "OS & Driver Telemetry";
        public const string OperatingSystemAndCmi = "Operating System & CMI";
        public const string Software = "Software";
        public const string IndustrialOt = "IndustrialOT";
        public const string LiveTelemetry = "Live Telemetry";
        public const string RealTimeMetrics = "Real-Time Metrics";
    }

    private readonly ILogger<TelemetryIngestionService> _logger;
    private readonly IControllerRepository _repository;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hubContext;
    private readonly ICacheService? _cache;
    private readonly ILuaAutomationService? _luaAutomation;
    private readonly IStationFreshnessTracker _freshness;
    private readonly IReadOnlyList<IStationTelemetrySink> _stationSinks;

    public TelemetryIngestionService(
        ILogger<TelemetryIngestionService> logger,
        IControllerRepository repository,
        IDbContextFactory<AppDbContext> dbContextFactory,
        IHostEnvironment environment,
        IConfiguration configuration,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hubContext = null,
        ICacheService? cache = null,
        ILuaAutomationService? luaAutomation = null,
        IStationFreshnessTracker? freshness = null,
        IEnumerable<IStationTelemetrySink>? stationSinks = null)
    {
        _logger = logger;
        _repository = repository;
        _dbContextFactory = dbContextFactory;
        _environment = environment;
        _configuration = configuration;
        _hubContext = hubContext;
        _cache = cache;
        _luaAutomation = luaAutomation;
        _freshness = freshness ?? StationFreshnessTracker.Shared;
        _stationSinks = stationSinks?.ToList() ?? new List<IStationTelemetrySink>();
    }

    public bool ValidateCallerAuthentication(string? callerAuthKey)
        => App.Backend.Api.Security.AgentKeyPolicy.IsAccepted(
            _configuration[App.Contracts.Security.AgentCredentials.KeyEnvironmentVariable],
            callerAuthKey,
            App.Backend.Api.Security.HostEnvironmentSecurityExtensions.IsDevelopmentOrTest(_environment));

    public async Task<SystemInfoResponse> ProcessSystemInfoAsync(SystemInfoRequest request, string? callerAuthKey = null)
    {
        if (!ValidateCallerAuthentication(callerAuthKey))
        {
            _logger.LogWarning("Rejecting unauthenticated MQTT telemetry report from {Hostname}", request.Hostname);
            return new SystemInfoResponse
            {
                Success = false,
                Message = "Authentication required to submit telemetry."
            };
        }

        _logger.LogInformation("Processing MQTT system info from {Hostname} ({MachineIdentifier})",
            request.Hostname, request.MachineIdentifier);

        try
        {
            // 1. Prepare ClientPc entity from request
            var clientPc = new ClientPc
            {
                Name = request.Hostname,
                Hostname = request.Hostname,
                MachineIdentifier = request.MachineIdentifier,
                MacAddress = request.MacAddress,
                LastOnline = request.LastOnline != null ? request.LastOnline.ToDateTimeOffset() : DateTimeOffset.UtcNow,
                FreeDiskSpace = request.DiskInfo != null ? new DiskSpaceInfo
                {
                    TotalFreeGB = request.DiskInfo.TotalFreeGb,
                    OsDriveFreeGB = request.DiskInfo.OsDriveFreeGb,
                    Drives = request.DiskInfo.Drives.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
                } : null
            };

            var items = new List<BaseInventoryItem>();
            var parentResolutions = new List<(BaseInventoryItem Item, string? ParentName, Guid? ParentId)>();

            foreach (var c in request.Components.Where(c => c.Name != ComponentNames.Events && c.Name != ComponentNames.OsEnvironment && c.Name != ComponentNames.LiveTelemetry))
            {
                var item = new PcHardware
                {
                    Id = Guid.NewGuid(),
                    Name = c.Name,
                    Type = c.Type,
                    Technology = c.Technology
                };

                string? parentName = null;
                Guid? parentId = null;

                if (!string.IsNullOrEmpty(c.DataJson))
                {
                    try
                    {
                        var doc = JsonSerializer.Deserialize<JsonDocument>(c.DataJson);
                        item.Metadata = doc;

                        if (doc != null && doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (doc.RootElement.TryGetProperty("ParentComponentName", out var pn) && pn.ValueKind == JsonValueKind.String)
                                parentName = pn.GetString();
                            if (doc.RootElement.TryGetProperty("ParentComponentId", out var pid) && pid.TryGetGuid(out var pGuid))
                                parentId = pGuid;
                        }
                    }
                    catch (JsonException ex)
                    {
                        // Agent-supplied payload: keep the item without metadata.
                        _logger.LogDebug(ex, "Component {Component} has unreadable DataJson", c.Name);
                    }
                }

                items.Add(item);
                if (!string.IsNullOrEmpty(parentName) || parentId.HasValue)
                {
                    parentResolutions.Add((item, parentName, parentId));
                }
            }

            // Link parent-child hierarchy across components
            foreach (var (childItem, parentName, parentId) in parentResolutions)
            {
                if (parentId.HasValue)
                {
                    childItem.ParentId = parentId.Value;
                }
                else if (!string.IsNullOrEmpty(parentName))
                {
                    var matchingParent = items.FirstOrDefault(i => string.Equals(i.Name, parentName, StringComparison.OrdinalIgnoreCase) && i.Id != childItem.Id);
                    if (matchingParent != null)
                    {
                        childItem.ParentId = matchingParent.Id;
                    }
                }
            }

            clientPc.InventoryItems = items;

            // Map abstract components to properties
            var osComp = request.Components.FirstOrDefault(c =>
                c.Name == ComponentNames.OsEnvironment ||
                c.Name == ComponentNames.OsDriverTelemetry ||
                c.Name == ComponentNames.OperatingSystemAndCmi ||
                c.Name == ComponentNames.Software);
            var industrialOtComp = request.Components.FirstOrDefault(c => c.Name == ComponentNames.IndustrialOt);

            if (osComp != null && !string.IsNullOrEmpty(osComp.DataJson))
            {
                try
                {
                    var metaNode = JsonNode.Parse(osComp.DataJson)?.AsObject() ?? new JsonObject();
                    if (industrialOtComp != null && !string.IsNullOrEmpty(industrialOtComp.DataJson))
                    {
                        using var otDoc = JsonDocument.Parse(industrialOtComp.DataJson);
                        var otRoot = otDoc.RootElement;
                        if (otRoot.TryGetProperty("AdsState", out var adsState))
                            metaNode["TwinCAT_ADS_State"] = adsState.GetString();
                        if (otRoot.TryGetProperty("AdsAmsNetId", out var netId))
                            metaNode["AdsAmsNetId"] = netId.GetString();
                        if (otRoot.TryGetProperty("OpcEndpoint", out var opcEp))
                            metaNode["OpcEndpoint"] = opcEp.GetString();
                        if (otRoot.TryGetProperty("OpcConnected", out var opcConn))
                            metaNode["OpcConnected"] = opcConn.GetBoolean();
                        // Per-driver health of the agent's PLC connections (state, last read, error counts).
                        if (otRoot.TryGetProperty("PlcDrivers", out var plcDrivers) && plcDrivers.ValueKind == JsonValueKind.Array)
                            metaNode["PlcDrivers"] = JsonNode.Parse(plcDrivers.GetRawText());
                    }
                    clientPc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(metaNode.ToJsonString());
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Industrial-OT block unreadable or of the wrong shape: store the OS block alone.
                    _logger.LogDebug(ex, "Could not merge the industrial OT component of {Hostname}", request.Hostname);
                    clientPc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(osComp.DataJson);
                }

                try
                {
                    if (clientPc.SystemMetadata != null && clientPc.SystemMetadata.RootElement.TryGetProperty("IPAddress", out var ipProp) && ipProp.ValueKind == JsonValueKind.String)
                    {
                        clientPc.IpAddress = ipProp.GetString();
                    }
                    else if (clientPc.SystemMetadata != null && clientPc.SystemMetadata.RootElement.TryGetProperty("ipAddress", out var ipProp2) && ipProp2.ValueKind == JsonValueKind.String)
                    {
                        clientPc.IpAddress = ipProp2.GetString();
                    }
                }
                catch (InvalidOperationException)
                {
                    // SystemMetadata root is not an object: the components below may still carry the address.
                }
            }

            if (string.IsNullOrEmpty(clientPc.IpAddress))
            {
                foreach (var c in request.Components)
                {
                    if (string.IsNullOrEmpty(c.DataJson)) continue;
                    try
                    {
                        using var cDoc = JsonDocument.Parse(c.DataJson);
                        if (cDoc.RootElement.TryGetProperty("IPAddress", out var p) && p.ValueKind == JsonValueKind.String)
                        {
                            clientPc.IpAddress = p.GetString();
                            break;
                        }
                        if (cDoc.RootElement.TryGetProperty("ipAddress", out var p2) && p2.ValueKind == JsonValueKind.String)
                        {
                            clientPc.IpAddress = p2.GetString();
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                    {
                        // Agent-supplied payload: a malformed component is skipped, the next may carry the address.
                        _logger.LogDebug(ex, "Component {Component} has unreadable DataJson", c.Name);
                    }
                }
            }

            var telemetryComp = request.Components.FirstOrDefault(c => c.Name == ComponentNames.LiveTelemetry || c.Name == ComponentNames.RealTimeMetrics);
            if (telemetryComp != null && !string.IsNullOrEmpty(telemetryComp.DataJson))
            {
                clientPc.ResourceAverages = new ResourceAverages();
                try
                {
                    using var doc = JsonDocument.Parse(telemetryComp.DataJson);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("CpuLoad", out var cpuProp))
                    {
                        var str = cpuProp.GetString()?.Replace("%", "").Trim();
                        if (double.TryParse(str, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var cpu))
                            clientPc.ResourceAverages.CpuUsageAverage = cpu;
                    }
                    else if (root.TryGetProperty("CpuUsagePercent", out var cpuPct) && cpuPct.TryGetDouble(out var cpuVal))
                    {
                        clientPc.ResourceAverages.CpuUsageAverage = cpuVal;
                    }

                    if (root.TryGetProperty("RamUsage", out var ramProp))
                    {
                        var str = ramProp.GetString()?.Replace("%", "").Trim();
                        if (double.TryParse(str, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ram))
                            clientPc.ResourceAverages.RamUsageAverage = ram;
                    }
                    else if (root.TryGetProperty("RamUsagePercent", out var ramPct) && ramPct.TryGetDouble(out var ramVal))
                    {
                        clientPc.ResourceAverages.RamUsageAverage = ramVal;
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Agent-supplied payload: keep the empty averages initialised above.
                    _logger.LogDebug(ex, "Live telemetry component of {Hostname} is unreadable", request.Hostname);
                }
            }

            // 2. Perform Upsert
            var upsert = await _repository.UpsertByMacAddressAsync(clientPc);
            var dbClientPc = upsert.ClientPc;

            // Invalidate the inventory namespace only when something the cached lists show beyond the
            // live values changed: invalidating on every report (every few seconds per agent) made the
            // inventory caches useless and cost a cache round trip per report.
            if (_cache != null && upsert.InventoryChanged)
            {
                try
                {
                    // Tenant-scoped entries: a plain RemoveAsync of the unscoped key never matched them.
                    await _cache.InvalidateNamespaceAsync(App.Contracts.Caching.CacheKeyFactory.Inventory.Namespace);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to evict inventory cache on telemetry ingestion");
                }
            }

            // Broadcast real-time inventory and telemetry event via SignalR
            if (_hubContext != null)
            {
                try
                {
                    var tenantClients = MaintenanceHubGroups.ForOrganization(_hubContext.Clients, dbClientPc.OrganizationId);
                    // Clients refetch their inventory lists on InventoryUpdated, so it follows the cache
                    // invalidation; the live values travel in TelemetryReceived with every report.
                    if (upsert.InventoryChanged)
                    {
                        await tenantClients.InventoryUpdated("MQTT_Telemetry", request.Hostname, request.MacAddress);
                    }
                    await tenantClients.TelemetryReceived(request.Hostname, request.MacAddress, new TelemetryBroadcastDto
                    {
                        Hostname = request.Hostname,
                        MacAddress = request.MacAddress,
                        MachineIdentifier = request.MachineIdentifier,
                        LastOnline = clientPc.LastOnline,
                        FreeDiskSpace = clientPc.FreeDiskSpace,
                        ResourceAverages = clientPc.ResourceAverages,
                        ComponentsCount = request.Components.Count
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to broadcast telemetry update to SignalR clients");
                }
            }

            // 3. Handle Events and Commands in DB context scope
            var response = new SystemInfoResponse
            {
                Success = true,
                Message = $"Information for {request.Hostname} updated successfully."
            };

            await using var dbContext = await _dbContextFactory.CreateDbContextAsync();

            // Handle Agent Events
            var eventsJson = request.Components.FirstOrDefault(c => c.Name == ComponentNames.Events)?.DataJson;
            bool dataChanged = false;

            if (!string.IsNullOrEmpty(eventsJson))
            {
                try
                {
                    var agentEvents = JsonSerializer.Deserialize<List<AgentEvent>>(eventsJson);
                    if (agentEvents != null && agentEvents.Any())
                    {
                        foreach (var e in agentEvents)
                        {
                            e.ClientPcId = dbClientPc.Id;
                            e.Id = Guid.NewGuid();
                            e.OrganizationId = dbClientPc.OrganizationId;
                            // Lifecycle columns are set only from validated lifecycle reports (PayloadJson is jsonb).
                            e.Phase = null;
                            e.SessionId = null;
                            e.PayloadJson = null;
                            if (e.EventId is { Length: > 200 }) e.EventId = null;
                        }
                        dbContext.AgentEvents.AddRange(agentEvents);
                        dataChanged = true;
                        _logger.LogInformation("Queued {Count} events for {Hostname}", agentEvents.Count, request.Hostname);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to parse agent events for {Hostname}. Quarantining malformed payload.", request.Hostname);
                    dbContext.MalformedTelemetryRecords.Add(new MalformedTelemetryRecord
                    {
                        SourceIdentifier = request.Hostname,
                        IngestionChannel = "MQTT_SystemInfo_Events",
                        ErrorReason = ex.Message,
                        RawPayload = eventsJson ?? string.Empty,
                        OrganizationId = dbClientPc.OrganizationId,
                        QuarantinedAt = DateTimeOffset.UtcNow
                    });
                    dataChanged = true;
                }
            }

            // Check for pending commands
            var pendingCommands = await dbContext.QueuedAgentCommands
                .Where(c => c.ClientPcId == dbClientPc.Id && !c.IsProcessed)
                .ToListAsync();

            if (pendingCommands.Any())
            {
                var now = DateTimeOffset.UtcNow;
                var attached = 0;
                foreach (var cmd in pendingCommands)
                {
                    cmd.IsProcessed = true;
                    if (cmd.ExpiresAt is { } expiresAt && expiresAt <= now)
                    {
                        _logger.LogWarning("Dropping expired {Type} command {CommandId} for {Hostname} (expired {ExpiresAt:O})",
                            cmd.Type, cmd.Id, request.Hostname, expiresAt);
                        continue;
                    }
                    response.Commands.Add(ToServerCommand(cmd));
                    attached++;
                }
                dataChanged = true;
                _logger.LogInformation("Attached {Count} pending commands for {Hostname}", attached, request.Hostname);
            }

            if (dataChanged)
            {
                await dbContext.SaveChangesAsync();
            }

            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Internal error processing system info report from {Hostname}", request.Hostname);
            return new SystemInfoResponse
            {
                Success = false,
                Message = "An internal error occurred while processing the telemetry report."
            };
        }
    }

    /// <summary>The wire form of a queued command: payload, legacy signature and the signed envelope fields.</summary>
    public static ServerCommand ToServerCommand(QueuedAgentCommand command) => new()
    {
        Type = command.Type,
        Payload = command.Payload,
        Signature = command.Signature ?? string.Empty,
        EnvelopeSignature = command.EnvelopeSignature ?? string.Empty,
        Nonce = command.Nonce ?? string.Empty,
        IssuedAtUnixMs = command.CreatedAt.ToUnixTimeMilliseconds(),
        ExpiresAtUnixMs = command.ExpiresAt?.ToUnixTimeMilliseconds() ?? 0,
        TargetMachineIdentifier = command.TargetMachineIdentifier ?? string.Empty
    };

    public async Task<bool> ProcessPlcMemoryAsync(string machineIdentifier, AdsPlcMemoryBlock memoryBlock, string? callerAuthKey = null, DateTimeOffset? receivedAt = null)
    {
        if (!ValidateCallerAuthentication(callerAuthKey))
        {
            _logger.LogWarning("Rejecting unauthenticated MQTT ADS PLC memory update from machine {MachineId}", machineIdentifier);
            return false;
        }

        // Change gate: agents publish every PLC block at their sample rate whether or not the memory
        // moved. Re-processing identical blocks cost a DB write, a log line and up to three SignalR
        // broadcasts each, so an unchanged block is dropped here and only let through as a keep-alive.
        var now = receivedAt ?? DateTimeOffset.UtcNow;
        var gateKey = PlcMemoryChangeGate.Key(machineIdentifier, memoryBlock);
        var contentHash = PlcMemoryChangeGate.ContentHash(memoryBlock);
        var metaSignature = PlcMemoryChangeGate.MetaSignature(memoryBlock);
        var previous = await ReadPlcGateStateAsync(gateKey);

        if (previous != null && previous.ContentHash == contentHash && now - previous.ForwardedAt < PlcKeepAlive)
        {
            // Still a sample: it proves the station is reporting. Recorded in memory only (no cache
            // write, no broadcast), attributed through the station the gate state remembers.
            if (previous.StationId is { } droppedStation) _freshness.RecordArrival(droppedStation, now);
            return true;
        }

        // The persisted ClientPc metadata and the PlcMemoryReceived event only describe the block
        // (type, quality, size), not its values, so they follow the descriptor rather than the content.
        var metaChanged = previous == null || previous.MetaSignature != metaSignature;
        var persistDue = metaChanged || now - previous!.PersistedAt >= PlcPersistInterval;

        _logger.LogDebug("Processing ADS PLC memory block from {MachineId} [Symbol={Symbol}, Group=0x{Group:X}, Offset={Offset}]",
            machineIdentifier, memoryBlock.SymbolName, memoryBlock.IndexGroup, memoryBlock.IndexOffset);

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var pc = await db.ClientPcs.FirstOrDefaultAsync(p => p.MachineIdentifier == machineIdentifier);
            if (pc == null)
            {
                // Auto-provision basic ClientPc if not yet registered
                pc = new ClientPc
                {
                    Id = Guid.NewGuid(),
                    Name = machineIdentifier,
                    Hostname = machineIdentifier,
                    MachineIdentifier = machineIdentifier,
                    MacAddress = "00:00:00:00:00:00",
                    LastOnline = DateTimeOffset.UtcNow
                };
                db.ClientPcs.Add(pc);
                await db.SaveChangesAsync();
            }

            if (persistDue)
            {
                if (pc.LastOnline is not { } lastOnline || now > lastOnline) pc.LastOnline = now;

                // Update PLC metadata on ClientPc
                var metaObj = pc.SystemMetadata != null
                    ? JsonNode.Parse(pc.SystemMetadata.RootElement.GetRawText())?.AsObject() ?? new JsonObject()
                    : new JsonObject();

                var plcNode = metaObj["AdsPlcMemory"]?.AsObject() ?? new JsonObject();
                plcNode["AmsNetId"] = memoryBlock.AmsNetId;
                plcNode["AmsPort"] = memoryBlock.AmsPort;
                plcNode["IndexGroup"] = $"0x{memoryBlock.IndexGroup:X4}";
                plcNode["IndexOffset"] = memoryBlock.IndexOffset;
                plcNode["SymbolName"] = memoryBlock.SymbolName;
                plcNode["PlcTypeName"] = memoryBlock.PlcTypeName;
                plcNode["Quality"] = memoryBlock.Quality.ToString();
                plcNode["LastUpdated"] = (memoryBlock.Timestamp != null ? memoryBlock.Timestamp.ToDateTimeOffset() : DateTimeOffset.UtcNow).ToString("o");
                plcNode["RawBytesLength"] = memoryBlock.RawMemory.Length;

                metaObj["AdsPlcMemory"] = plcNode;
                pc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(metaObj.ToJsonString());

                await db.SaveChangesAsync();

            }

            // Broadcast real-time SignalR event (descriptor only, so only when the descriptor changed)
            if (metaChanged && _hubContext != null)
            {
                try
                {
                    var summary = new
                    {
                        AmsNetId = memoryBlock.AmsNetId,
                        AmsPort = memoryBlock.AmsPort,
                        SymbolName = memoryBlock.SymbolName,
                        PlcTypeName = memoryBlock.PlcTypeName,
                        Quality = memoryBlock.Quality.ToString(),
                        Timestamp = memoryBlock.Timestamp != null ? memoryBlock.Timestamp.ToDateTimeOffset() : DateTimeOffset.UtcNow,
                        RawBytesCount = memoryBlock.RawMemory.Length
                    };

                    await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, pc.OrganizationId).PlcMemoryReceived(
                        pc.Hostname ?? machineIdentifier,
                        machineIdentifier,
                        memoryBlock.AmsNetId,
                        memoryBlock.SymbolName,
                        summary);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to broadcast PLC memory update over SignalR");
                }
            }

            var stationId = await PublishStationTelemetryAsync(db, pc, memoryBlock);
            if (stationId is { } station) _freshness.RecordArrival(station, now);

            await WritePlcGateStateAsync(gateKey, new PlcMemoryGateState
            {
                ContentHash = contentHash,
                MetaSignature = metaSignature,
                ForwardedAt = now,
                PersistedAt = persistDue ? now : previous!.PersistedAt,
                StationId = stationId
            });

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing ADS PLC memory block for {MachineId}", machineIdentifier);
            return false;
        }
    }

    /// <summary>An unchanged block is still forwarded this often, so "live" indicators do not go stale.</summary>
    private TimeSpan PlcKeepAlive =>
        TimeSpan.FromSeconds(_configuration.GetValue<double?>("Telemetry:PlcMemory:KeepAliveSeconds") ?? 10);

    /// <summary>How often ClientPc.LastOnline / AdsPlcMemory metadata is refreshed while the descriptor is stable.</summary>
    private TimeSpan PlcPersistInterval =>
        TimeSpan.FromSeconds(_configuration.GetValue<double?>("Telemetry:PlcMemory:PersistIntervalSeconds") ?? 30);

    private async Task<PlcMemoryGateState?> ReadPlcGateStateAsync(string key)
    {
        if (_cache == null) return null; // no cache: nothing to compare against, forward everything
        try
        {
            return await _cache.GetAsync<PlcMemoryGateState>(key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read PLC memory change state; forwarding the block");
            return null;
        }
    }

    private async Task WritePlcGateStateAsync(string key, PlcMemoryGateState state)
    {
        if (_cache == null) return;
        try
        {
            await _cache.SetAsync(key, state, PlcMemoryChangeGate.StateRetention);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to store PLC memory change state");
        }
    }

    public async Task<bool> ProcessPlcMemoryBatchAsync(AdsPlcMemoryBatch memoryBatch, string? callerAuthKey = null, DateTimeOffset? receivedAt = null)
    {
        if (!ValidateCallerAuthentication(callerAuthKey)) return false;

        bool allOk = true;
        foreach (var block in memoryBatch.Blocks)
        {
            var ok = await ProcessPlcMemoryAsync(memoryBatch.MachineIdentifier, block, callerAuthKey, receivedAt);
            if (!ok) allOk = false;
        }
        return allOk;
    }

    public async Task<bool> ProcessAgentEventAsync(AgentEventMessage eventMessage, string? callerAuthKey = null)
    {
        if (!ValidateCallerAuthentication(callerAuthKey)) return false;

        if (AgentLifecycleIngestor.IsLifecycleEvent(eventMessage))
        {
            return await ProcessAgentLifecycleEventAsync(eventMessage);
        }

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var pc = await db.ClientPcs.FirstOrDefaultAsync(p => p.MachineIdentifier == eventMessage.MachineIdentifier);

            var agentEvent = new AgentEvent
            {
                Id = Guid.NewGuid(),
                ClientPcId = pc?.Id ?? Guid.Empty,
                OrganizationId = pc?.OrganizationId ?? string.Empty,
                Source = eventMessage.Source,
                Level = eventMessage.Level,
                Message = !string.IsNullOrEmpty(eventMessage.Message) ? eventMessage.Message : eventMessage.PayloadJson,
                EventId = string.IsNullOrWhiteSpace(eventMessage.EventId) || eventMessage.EventId.Length > 200 ? null : eventMessage.EventId.Trim(),
                Timestamp = eventMessage.Timestamp != null ? eventMessage.Timestamp.ToDateTime() : DateTime.UtcNow
            };

            db.AgentEvents.Add(agentEvent);
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing AgentEventMessage from {MachineId}", eventMessage.MachineIdentifier);
            return false;
        }
    }

    /// <summary>
    /// Agent lifecycle / power report (start with previous-run classification, graceful stop, MQTT last
    /// will, reconnect): one agent_events row per report (source "AgentLifecycle") plus the folded state
    /// under <c>client_pcs.system_metadata.AgentLifecycle</c>. Duplicates (same event_id) are ignored;
    /// invalid reports and reports for unknown devices go to the malformed-telemetry quarantine.
    /// </summary>
    private async Task<bool> ProcessAgentLifecycleEventAsync(AgentEventMessage eventMessage)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();

            if (!AgentLifecycleIngestor.TryParse(eventMessage, now, out var report, out var error))
            {
                _logger.LogWarning("Quarantining invalid lifecycle report from {MachineId}: {Error}", eventMessage.MachineIdentifier, error);
                await QuarantineLifecycleAsync(db, eventMessage, error!, null);
                return false;
            }

            var pc = await db.ClientPcs.FirstOrDefaultAsync(p => p.MachineIdentifier == eventMessage.MachineIdentifier);
            if (pc == null)
            {
                _logger.LogWarning("Quarantining lifecycle report {EventId} for unknown device {MachineId}", report!.EventId, eventMessage.MachineIdentifier);
                await QuarantineLifecycleAsync(db, eventMessage, $"lifecycle report for unknown device '{eventMessage.MachineIdentifier}'", null);
                return false;
            }

            var metadata = pc.SystemMetadata != null
                ? JsonNode.Parse(pc.SystemMetadata.RootElement.GetRawText()) as JsonObject ?? new JsonObject()
                : new JsonObject();
            var lifecycle = metadata[AgentLifecycleIngestor.MetadataKey] as JsonObject;

            if (AgentLifecycleIngestor.AlreadyApplied(lifecycle, report!.EventId))
            {
                _logger.LogDebug("Ignoring duplicate lifecycle report {EventId} from {MachineId}", report.EventId, eventMessage.MachineIdentifier);
                return true;
            }

            var newState = AgentLifecycleIngestor.Apply(lifecycle, report, now);
            metadata[AgentLifecycleIngestor.MetadataKey] = newState;
            pc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(metadata.ToJsonString());

            db.AgentEvents.Add(new AgentEvent
            {
                Id = Guid.NewGuid(),
                ClientPcId = pc.Id,
                OrganizationId = pc.OrganizationId,
                Source = AgentLifecycleIngestor.Source,
                Level = report.Level,
                Message = report.Message,
                EventId = report.EventId,
                Phase = report.Phase,
                SessionId = report.SessionId,
                PayloadJson = report.Payload.ToJsonString(),
                // A last will is stamped when its connection opened; it happened when it was delivered.
                Timestamp = (report.Phase == "connection_lost" ? now : report.At).UtcDateTime
            });

            await db.SaveChangesAsync();
            _logger.LogInformation("Agent lifecycle {Phase} from {MachineId}: {Message}", report.Phase, eventMessage.MachineIdentifier, report.Message);

            if (_hubContext != null)
            {
                try
                {
                    var audience = MaintenanceHubGroups.ForOrganization(_hubContext.Clients, pc.OrganizationId);
                    await audience.AgentLifecycleChanged(AgentLifecycleIngestor.ToBroadcast(
                        report, newState, pc.Id, eventMessage.MachineIdentifier, pc.Hostname ?? eventMessage.Hostname, now));
                    await audience.InventoryUpdated("MQTT_AgentLifecycle", pc.Hostname ?? eventMessage.Hostname, pc.MacAddress);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to broadcast lifecycle update over SignalR");
                }
            }

            if (_cache != null)
            {
                try
                {
                    await _cache.InvalidateNamespaceAsync(App.Contracts.Caching.CacheKeyFactory.Inventory.Namespace);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to evict the client PC cache after a lifecycle report");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing lifecycle report from {MachineId}", eventMessage.MachineIdentifier);
            return false;
        }
    }

    private static async Task QuarantineLifecycleAsync(AppDbContext db, AgentEventMessage eventMessage, string reason, string? organizationId)
    {
        db.MalformedTelemetryRecords.Add(new MalformedTelemetryRecord
        {
            SourceIdentifier = string.IsNullOrWhiteSpace(eventMessage.MachineIdentifier) ? eventMessage.Hostname : eventMessage.MachineIdentifier,
            IngestionChannel = AgentLifecycleIngestor.QuarantineChannel,
            ErrorReason = reason,
            RawPayload = Convert.ToBase64String(Google.Protobuf.MessageExtensions.ToByteArray(eventMessage)),
            OrganizationId = organizationId ?? string.Empty,
            QuarantinedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    public async Task<TelemetryBatchResponse> ProcessTelemetryBatchAsync(TelemetryBatchRequest batchRequest, string? callerAuthKey = null)
    {
        if (!ValidateCallerAuthentication(callerAuthKey))
        {
            return new TelemetryBatchResponse
            {
                Success = false,
                ProcessedCount = 0,
                Message = "Authentication required."
            };
        }

        // Unpack the points (a payload that does not decode throws, and the MQTT ingestor quarantines it),
        // then route numeric points to the controller's stations: they feed the same consumers as PLC-block
        // station telemetry (alert rules, minute history, Lua TelemetryChange). See TelemetryDataPointRouter.
        var points = TelemetryBatchDecoder.Decode(
            batchRequest.PayloadBytes.ToByteArray(), batchRequest.IsCompressed, batchRequest.CompressionAlgorithm);

        RoutedDataPoints routed;
        await using (var db = await _dbContextFactory.CreateDbContextAsync())
        {
            var pc = await db.ClientPcs.AsNoTracking().FirstOrDefaultAsync(p => p.MachineIdentifier == batchRequest.MachineIdentifier);
            var stations = pc == null
                ? new List<DataPointStation>()
                : (await db.Machines.AsNoTracking()
                    .Where(m => m.StationControllers.Any(sc => sc.ClientPcId == pc.Id))
                    .Select(m => new { m.Id, m.OrganizationId, m.CustomIdentifier, m.PinnedObjectHandle, m.Name })
                    .ToListAsync())
                  .Select(m => new DataPointStation(m.Id, m.OrganizationId,
                      new[] { m.Id.ToString(), m.CustomIdentifier, m.PinnedObjectHandle, m.Name }
                          .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList()))
                  .ToList();
            routed = TelemetryDataPointRouter.Route(points, stations, DateTimeOffset.UtcNow);
        }

        foreach (var station in routed.Stations)
        {
            var snapshot = new StationTelemetrySnapshot { MachineId = station.Station.Id, OrganizationId = station.Station.OrganizationId };
            await DispatchStationMetricsAsync(new StationTelemetrySample(station.Station.Id, station.Station.OrganizationId,
                station.Metrics, station.SampledAt, snapshot));
        }

        var routedCount = routed.Stations.Sum(s => s.Metrics.Count);
        _logger.LogDebug("Telemetry batch from {MachineId} ({Hostname}): {Count} points decoded, {Routed} metrics routed to {Stations} stations, {Unattributed} unattributed, {Skipped} skipped, {Dropped} over the cap",
            batchRequest.MachineIdentifier, batchRequest.Hostname, points.Count, routedCount, routed.Stations.Count, routed.Unattributed, routed.Skipped, routed.Dropped);

        return new TelemetryBatchResponse
        {
            Success = true,
            ProcessedCount = points.Count,
            Message = $"Decoded {points.Count} data points from {batchRequest.Hostname}; {routedCount} metrics routed to {routed.Stations.Count} stations " +
                      $"({routed.Unattributed} unattributed, {routed.Skipped} not numeric or bad quality, {routed.Dropped} over the per-batch cap)."
        };
    }

    /// <summary>
    /// Hands a station sample to the station sinks (alert rules, telemetry history) and to Lua TelemetryChange
    /// scripts; every consumer is failure-isolated.
    /// </summary>
    private async Task DispatchStationMetricsAsync(StationTelemetrySample sample)
    {
        foreach (var sink in _stationSinks)
        {
            try
            {
                await sink.OnSampleAsync(sample);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Station telemetry sink {Sink} failed for {Machine}", sink.GetType().Name, sample.MachineId);
            }
        }

        if (_luaAutomation != null)
        {
            var machineKey = sample.MachineId.ToString();
            foreach (var (metric, value) in sample.Metrics)
            {
                try
                {
                    // Feeds the Lua telemetry ring buffer and runs TelemetryChange-triggered scripts.
                    await _luaAutomation.EvaluateTelemetryChangeAsync(machineKey, metric, value);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Lua telemetry evaluation failed for {Machine}/{Metric}", sample.MachineId, metric);
                }
            }
        }
    }

    /// <summary>Striped per-station locks for the snapshot read-merge-write (this process only).</summary>
    private static readonly SemaphoreSlim[] StationSnapshotLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Station telemetry path: PLC block with station fields → merged snapshot in the distributed
    /// cache (read by GET /api/v1/analytics/station-kpis) → SignalR StationOscillationReceived /
    /// StationTelemetryReceived to the station's organization group → station telemetry sinks
    /// (alert rules, telemetry history) → Lua TelemetryChange scripts.
    /// Every stage is failure-isolated: none of them can fail the ingestion itself. Returns the
    /// station the block was attributed to (null when it carries no station telemetry or no unique
    /// station is bound), so the change gate can attribute later unchanged copies of the block.
    /// </summary>
    private async Task<Guid?> PublishStationTelemetryAsync(AppDbContext db, ClientPc pc, AdsPlcMemoryBlock block)
    {
        StationTelemetrySnapshot? sample;
        List<(string Metric, double Value)> metrics;
        try
        {
            sample = StationTelemetryExtractor.Extract(block, out metrics);
            if (sample == null) return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract station telemetry from {Symbol}", block.SymbolName);
            return null;
        }

        Machine? machine;
        try
        {
            machine = await ResolveStationAsync(db, pc, block);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve station for PLC block {Symbol} on {Pc}", block.SymbolName, pc.MachineIdentifier);
            return null;
        }
        if (machine == null)
        {
            _logger.LogDebug("PLC block {Symbol} on {Pc} carries station telemetry but no unique station is bound", block.SymbolName, pc.MachineIdentifier);
            return null;
        }

        var handle = StationHandle(machine);
        // Read-merge-write of the shared snapshot. MQTT ingestion runs devices in parallel, so two
        // controllers bound to one station could otherwise overwrite each other's fields.
        var stationLock = StationSnapshotLocks[(machine.Id.GetHashCode() & int.MaxValue) % StationSnapshotLocks.Length];
        StationTelemetrySnapshot snapshot;
        await stationLock.WaitAsync();
        try
        {
            snapshot = new StationTelemetrySnapshot { MachineId = machine.Id };
            if (_cache != null)
            {
                try
                {
                    snapshot = await _cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)) ?? snapshot;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to read station telemetry snapshot for {Machine}", machine.Id);
                }
            }
            snapshot.MachineId = machine.Id;
            snapshot.OrganizationId = machine.OrganizationId;
            snapshot.MergeFrom(sample);

            if (_cache != null)
            {
                try
                {
                    await _cache.SetAsync(StationTelemetryStore.Key(machine.Id), snapshot, StationTelemetryStore.Retention);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to store station telemetry snapshot for {Machine}", machine.Id);
                }
            }
        }
        finally
        {
            stationLock.Release();
        }

        if (_hubContext != null)
        {
            try
            {
                var clients = MaintenanceHubGroups.ForStation(_hubContext.Clients, machine.OrganizationId, machine.Id);
                var stationId = machine.Id.ToString();
                var sampleTime = sample.LastTelemetryAt ?? DateTimeOffset.UtcNow;
                if (sample.HasDynamics)
                {
                    await clients.StationOscillationReceived(stationId, new StationOscillationBroadcastDto
                    {
                        StationId = stationId,
                        Handle = handle,
                        VibrationMmS = sample.VibrationMmS,
                        SpindleRpm = sample.SpindleRpm,
                        CycleTimeMs = sample.CycleTimeMs,
                        PowerKw = sample.PowerKw,
                        TemperatureC = sample.TemperatureC,
                        FrequencyHz = sample.FrequencyHz,
                        OperationalStatus = sample.OperationalStatus,
                        Timestamp = sampleTime.ToUnixTimeMilliseconds()
                    });
                }
                if (sample.HasProduction)
                {
                    await clients.StationTelemetryReceived(stationId, new StationTelemetryBroadcastDto
                    {
                        StationId = stationId,
                        Handle = handle,
                        Name = machine.DisplayName ?? machine.Name,
                        Oee = snapshot.EffectiveOee,
                        Availability = snapshot.Availability,
                        Performance = snapshot.Performance,
                        Quality = snapshot.EffectiveQuality,
                        Yield = snapshot.Yield,
                        PartsPerHour = snapshot.PartsPerHour,
                        TargetPartsPerHour = snapshot.TargetPartsPerHour,
                        CycleTimeSeconds = snapshot.EffectiveCycleTimeSeconds,
                        TargetCycleTimeSeconds = snapshot.TargetCycleTimeSeconds,
                        TotalPartsProduced = snapshot.TotalPartsProduced,
                        ScrapParts = snapshot.ScrapParts,
                        OperationalStatus = snapshot.OperationalStatus,
                        LastTelemetryAt = snapshot.LastTelemetryAt
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to broadcast station telemetry for {Machine}", machine.Id);
            }
        }

        await DispatchStationMetricsAsync(new StationTelemetrySample(machine.Id, machine.OrganizationId, metrics,
            sample.LastTelemetryAt ?? DateTimeOffset.UtcNow, snapshot));
        return machine.Id;
    }

    /// <summary>
    /// The station a PLC block belongs to: the controlled machine named by the block's
    /// <c>StationId</c>/<c>MachineId</c> metadata, otherwise the PC's only controlled machine.
    /// Ambiguous blocks (several machines, no metadata) are not attributed.
    /// </summary>
    private static async Task<Machine?> ResolveStationAsync(AppDbContext db, ClientPc pc, AdsPlcMemoryBlock block)
    {
        var machines = await db.Machines
            .Where(m => m.StationControllers.Any(sc => sc.ClientPcId == pc.Id))
            .ToListAsync();
        if (machines.Count == 0) return null;

        string? requested = null;
        foreach (var key in new[] { "StationId", "MachineId", "Station", "stationId", "machineId" })
        {
            if (block.Metadata.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) { requested = v.Trim(); break; }
        }

        if (requested != null)
        {
            return machines.FirstOrDefault(m =>
                string.Equals(m.Id.ToString(), requested, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.CustomIdentifier, requested, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.PinnedObjectHandle, requested, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Name, requested, StringComparison.OrdinalIgnoreCase));
        }

        return machines.Count == 1 ? machines[0] : null;
    }

    /// <summary>Identity the plant map uses for a station: floor-plan handle, else custom identifier, else name.</summary>
    public static string StationHandle(Machine machine) =>
        !string.IsNullOrWhiteSpace(machine.PinnedObjectHandle) ? machine.PinnedObjectHandle!
        : !string.IsNullOrWhiteSpace(machine.CustomIdentifier) ? machine.CustomIdentifier
        : machine.Name;
}
