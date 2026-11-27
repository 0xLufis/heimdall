namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services.Telemetry;
using Heimdall.Contracts.Telemetry;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ComponentNames = Heimdall.Backend.Api.Services.SystemInfoReportMapper.ComponentNames;

/// <summary>
/// Core implementation of industrial telemetry ingestion, inventory merging,
/// ADS PLC memory unmarshalling, and real-time SignalR dissemination.
/// </summary>
public class TelemetryIngestionService : ITelemetryIngestionService
{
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
    private readonly UnassignedClientPcGate _autoRegistration;
    private readonly ClientPcMetrics.IClientPcMetricsSink? _clientPcMetrics;
    private readonly StationSourceRegistry _sourceRegistry;
    private readonly Mqtt.IMqttBrokerService? _broker;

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
        IEnumerable<IStationTelemetrySink>? stationSinks = null,
        UnassignedClientPcGate? autoRegistration = null,
        ClientPcMetrics.IClientPcMetricsSink? clientPcMetrics = null,
        StationSourceRegistry? sourceRegistry = null,
        Mqtt.IMqttBrokerService? broker = null)
    {
        _broker = broker;
        _clientPcMetrics = clientPcMetrics;
        _sourceRegistry = sourceRegistry ?? StationSourceRegistry.Shared;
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
        _autoRegistration = autoRegistration ?? new UnassignedClientPcGate(new DeviceAutoRegistrationOptions(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UnassignedClientPcGate>.Instance);
    }

    /// <summary>
    /// Whether the caller of an ingestion call is an authenticated agent: it presented the shared agent key, or the message
    /// arrived through the embedded broker, which authenticated the publishing connection itself (device certificate or
    /// shared key) and vouches with its per-process secret (<see cref="Mqtt.IMqttBrokerService.InternalClientPassword"/>). An
    /// agent with a device certificate need not hold the shared key.
    /// </summary>
    public bool ValidateCallerAuthentication(string? callerAuthKey)
        => IsEmbeddedBrokerAttestation(callerAuthKey) || Heimdall.Backend.Api.Security.AgentKeyPolicy.IsAccepted(
            _configuration[Heimdall.Contracts.Security.AgentCredentials.KeyEnvironmentVariable],
            callerAuthKey,
            Heimdall.Backend.Api.Security.HostEnvironmentSecurityExtensions.IsDevelopmentOrTest(_environment));

    private bool IsEmbeddedBrokerAttestation(string? callerAuthKey) =>
        !string.IsNullOrEmpty(callerAuthKey) && _broker?.InternalClientPassword is { Length: > 0 } attestation
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(callerAuthKey), System.Text.Encoding.UTF8.GetBytes(attestation));

    public async Task<SystemInfoResponse> ProcessSystemInfoAsync(SystemInfoRequest request, string? callerAuthKey = null, DateTimeOffset? receivedAt = null,
        Func<SystemInfoResponse, Task<bool>>? deliverCommands = null, CancellationToken cancellationToken = default)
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
            // 1. Prepare ClientPc entity from request, and what the report carries in full. A report the agent replays
            // from its spool after an outage changes nothing of the current state (see AgentReportReplay).
            var arrival = receivedAt ?? DateTimeOffset.UtcNow;
            var mapped = SystemInfoReportMapper.Map(request, _logger, arrival);
            var clientPc = mapped.ClientPc;
            var timing = AgentReportReplay.Classify(request, arrival);
            var scope = timing.IsReplay ? mapped.Scope with { IsReplay = true } : mapped.Scope;
            // A live report tells how far the agent's clock is off; beyond the command tolerance it rejects every command.
            bool? clockSkewChanged = !timing.IsReplay && AgentReportReplay.AgentTime(request) is { } agentTime && !string.IsNullOrWhiteSpace(request.MachineIdentifier)
                ? AgentClock.Observe(request.MachineIdentifier.Trim(), agentTime, arrival)
                : null;
            if (timing.IsReplay)
            {
                _logger.LogDebug("System info from {Hostname} is replayed from the agent's spool (collected {CollectedAt:O})",
                    request.Hostname, timing.SampledAt);
            }

            // 2. Perform Upsert (matched by machine identifier; never another device's PC)
            var admitted = false;
            ClientPcUpsertResult upsert;
            try
            {
                upsert = await _repository.UpsertReportedDeviceAsync(clientPc, async () =>
                {
                    await using var countDb = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
                    admitted = await _autoRegistration.TryAdmitAsync(countDb, request.MachineIdentifier, cancellationToken);
                    return admitted;
                }, scope);
            }
            catch (DbUpdateException) when (admitted)
            {
                // The new client PC was not inserted (a concurrent registration took its MAC address or identifier).
                _autoRegistration.ReleaseAdmission();
                throw;
            }
            if (upsert.Rejected)
            {
                _logger.LogWarning("Rejecting system info from {Hostname} ({MachineIdentifier}): {Reason}",
                    request.Hostname, request.MachineIdentifier, upsert.Rejection);
                return new SystemInfoResponse
                {
                    Success = false,
                    Message = "The report was not applied: it conflicts with another registered device (MAC address), or unknown devices are not being registered right now."
                };
            }
            var dbClientPc = upsert.ClientPc;
            if (upsert.PendingOrganizationClaim != null)
            {
                _logger.LogWarning("Client PC {ClientPcId} ({MachineIdentifier}) reported for the first time on a registration of organisation {OrganizationId}: adopted without an organisation until a system administrator confirms the claim",
                    dbClientPc.Id, request.MachineIdentifier, upsert.PendingOrganizationClaim);
            }

            // Per-minute resource history (in memory here, written in batches); the minute of a live report is the
            // backend's receive time, so an agent with a wrong clock cannot write into the past or the future. A
            // replayed report goes under the minute it was collected (on the backend's clock), never under "now".
            if (timing.SampledAt is { } sampledAt)
            {
                _clientPcMetrics?.Record(dbClientPc.Id, dbClientPc.OrganizationId, sampledAt,
                    ClientPcMetrics.ClientPcResourceSample.FromReport(request, _logger));
            }

            // Invalidate the inventory namespace only when something the cached lists show beyond the
            // live values changed: invalidating on every report (every few seconds per agent) made the
            // inventory caches useless and cost a cache round trip per report.
            if (_cache != null && upsert.InventoryChanged)
            {
                try
                {
                    // Tenant-scoped entries: a plain RemoveAsync of the unscoped key never matched them.
                    await _cache.InvalidateNamespaceAsync(Heimdall.Contracts.Caching.CacheKeyFactory.Inventory.Namespace);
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
                    // A replayed report's values are not live.
                    if (!timing.IsReplay)
                    {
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

            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

            var eventsJson = request.Components.FirstOrDefault(c => c.Name == ComponentNames.Events)?.DataJson;
            bool dataChanged = QueueReportedAgentEvents(dbContext, eventsJson, dbClientPc, request.Hostname);
            if (clockSkewChanged is { } skewed)
            {
                dbContext.AgentEvents.Add(ClockSkewEvent(dbClientPc, request, skewed, arrival));
                dataChanged = true;
            }
            var attached = await AttachPendingCommandsAsync(dbContext, dbClientPc, request.MachineIdentifier, response, request.Hostname, cancellationToken);
            dataChanged |= attached.AnyPending;
            if (attached.Deliverable.Count > 0)
            {
                // Delivered means sent: a command is marked only once the response carrying it went out. When the
                // publish fails (backend's MQTT client reconnecting) it stays queued, with its full payload, for the
                // next report. A publish that succeeded but whose save fails below is sent again (the agent's nonce
                // ledger drops the repeat).
                if (await DeliverAsync(deliverCommands, response, request.Hostname))
                {
                    MarkDelivered(attached.Deliverable, request.Hostname);
                }
                else
                {
                    _logger.LogWarning("{Count} commands for {Hostname} could not be sent; they stay queued for its next report",
                        attached.Deliverable.Count, request.Hostname);
                    response.Commands.Clear();
                }
            }

            if (dataChanged)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Internal error processing system info report from {Hostname}", request.Hostname);
            return new SystemInfoResponse
            {
                Success = false,
                Message = "An internal error occurred while processing the telemetry report."
            };
        }
    }

    /// <summary>
    /// The agent event (source <c>AgentClock</c>) recorded when a device's clock goes beyond, or comes back within,
    /// <see cref="AgentClock.Tolerance"/> of the backend's clock; also logged as a warning.
    /// </summary>
    private AgentEvent ClockSkewEvent(ClientPc pc, SystemInfoRequest request, bool beyondTolerance, DateTimeOffset receivedAt)
    {
        long offset = AgentClock.OffsetSeconds(request.MachineIdentifier) ?? 0;
        string relation = AgentClock.Describe(TimeSpan.FromSeconds(offset));
        string message = beyondTolerance
            ? $"The agent's clock is {relation} the backend's (tolerance {AgentClock.Tolerance.TotalMinutes:0} min): it rejects signed commands" +
              (offset > 0 ? " as issued in the future" : " once they look expired") + ". Synchronise the PC's clock (NTP)."
            : $"The agent's clock is back within {AgentClock.Tolerance.TotalMinutes:0} min of the backend's ({relation}).";
        if (beyondTolerance)
        {
            _logger.LogWarning("Clock of {Hostname} ({MachineId}) is {Relation} the backend's: commands to it are rejected until it is synchronised",
                request.Hostname, request.MachineIdentifier, relation);
        }
        else
        {
            _logger.LogInformation("Clock of {Hostname} ({MachineId}) is back within tolerance ({Relation})", request.Hostname, request.MachineIdentifier, relation);
        }
        return new AgentEvent
        {
            Id = Guid.NewGuid(),
            ClientPcId = pc.Id,
            OrganizationId = pc.OrganizationId,
            Source = "AgentClock",
            Level = beyondTolerance ? "Warning" : "Info",
            Message = message,
            Timestamp = receivedAt.UtcDateTime
        };
    }

    /// <summary>
    /// Adds the agent events of a system-info report, or quarantines an unreadable payload. Returns whether
    /// anything was added to <paramref name="dbContext"/>.
    /// </summary>
    private bool QueueReportedAgentEvents(AppDbContext dbContext, string? eventsJson, ClientPc dbClientPc, string hostname)
    {
        if (string.IsNullOrEmpty(eventsJson)) return false;
        try
        {
            var agentEvents = JsonSerializer.Deserialize<List<AgentEvent>>(eventsJson);
            if (agentEvents == null || !agentEvents.Any()) return false;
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
            _logger.LogInformation("Queued {Count} events for {Hostname}", agentEvents.Count, hostname);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse agent events for {Hostname}. Quarantining malformed payload.", hostname);
            dbContext.MalformedTelemetryRecords.Add(new MalformedTelemetryRecord
            {
                SourceIdentifier = hostname,
                IngestionChannel = "MQTT_SystemInfo_Events",
                ErrorReason = ex.Message,
                RawPayload = MalformedTelemetryRecord.CapPayload(eventsJson),
                OrganizationId = dbClientPc.OrganizationId,
                QuarantinedAt = DateTimeOffset.UtcNow
            });
            return true;
        }
    }

    /// <summary>
    /// Attaches the agent's unexpired queued commands to <paramref name="response"/> (not yet marked: see
    /// <see cref="MarkDelivered"/>) and marks the expired ones processed. Only commands addressed to the reporting device's
    /// machine identifier are attached (a command queued before the PC changed hands stays queued).
    /// </summary>
    private async Task<(bool AnyPending, List<QueuedAgentCommand> Deliverable)> AttachPendingCommandsAsync(AppDbContext dbContext, ClientPc dbClientPc, string reportedMachineIdentifier, SystemInfoResponse response, string hostname, CancellationToken cancellationToken)
    {
        var deliverable = new List<QueuedAgentCommand>();
        if (string.IsNullOrWhiteSpace(reportedMachineIdentifier)) return (false, deliverable);
        var target = reportedMachineIdentifier.Trim();
        var pendingCommands = await dbContext.QueuedAgentCommands
            .Where(c => c.ClientPcId == dbClientPc.Id && !c.IsProcessed && c.TargetMachineIdentifier == target)
            .ToListAsync(cancellationToken);
        if (!pendingCommands.Any()) return (false, deliverable);

        var now = DateTimeOffset.UtcNow;
        foreach (var cmd in pendingCommands)
        {
            if (cmd.ExpiresAt is { } expiresAt && expiresAt <= now)
            {
                cmd.IsProcessed = true;
                cmd.Result = QueuedAgentCommand.ExpiredResult;
                _logger.LogWarning("Dropping expired {Type} command {CommandId} for {Hostname} (expired {ExpiresAt:O})",
                    cmd.Type, cmd.Id, hostname, expiresAt);
                AgentCommandSummaries.PrunePayload(cmd);
                continue;
            }
            response.Commands.Add(ToServerCommand(cmd));
            deliverable.Add(cmd);
        }
        return (true, deliverable);
    }

    /// <summary>Sends <paramref name="response"/> through <paramref name="deliverCommands"/> (none: the response itself is the delivery).</summary>
    private async Task<bool> DeliverAsync(Func<SystemInfoResponse, Task<bool>>? deliverCommands, SystemInfoResponse response, string hostname)
    {
        if (deliverCommands == null) return true;
        try
        {
            return await deliverCommands(response);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sending the queued commands to {Hostname} failed", hostname);
            return false;
        }
    }

    /// <summary>Marks commands that went out with a response delivered; the stored row keeps a stub of a large payload.</summary>
    private void MarkDelivered(List<QueuedAgentCommand> commands, string hostname)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var cmd in commands)
        {
            cmd.IsProcessed = true;
            cmd.DeliveredAt = now;
            // The response held the signed payload; the stored row keeps a stub of a large one (a plugin bundle per PC).
            AgentCommandSummaries.PrunePayload(cmd);
        }
        _logger.LogInformation("Delivered {Count} pending commands to {Hostname}", commands.Count, hostname);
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

    public async Task<bool> ProcessPlcMemoryAsync(string machineIdentifier, AdsPlcMemoryBlock memoryBlock, string? callerAuthKey = null, DateTimeOffset? receivedAt = null, CancellationToken cancellationToken = default)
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
        // The periodic refresh is per device: SystemMetadata.AdsPlcMemory is one descriptor per PC, so a
        // refresh per symbol rewrote the row once per symbol and interval, each time with another symbol.
        var metaChanged = previous == null || previous.MetaSignature != metaSignature;
        var devicePersistKey = PlcDevicePersistKey(machineIdentifier);
        var persistDue = metaChanged || now - await ReadPlcDevicePersistedAtAsync(devicePersistKey) >= PlcPersistInterval;

        _logger.LogDebug("Processing ADS PLC memory block from {MachineId} [Symbol={Symbol}, Group=0x{Group:X}, Offset={Offset}]",
            machineIdentifier, memoryBlock.SymbolName, memoryBlock.IndexGroup, memoryBlock.IndexOffset);
        // The block's own time is the PLC's (or a PubSub publisher's) clock: never later than its arrival here.
        var dataTime = StationTelemetryExtractor.DataTime(memoryBlock, now);
        if (StationTelemetryExtractor.IsAheadOfArrival(memoryBlock, now) && ClockWarnings.ShouldLog(machineIdentifier, now))
        {
            _logger.LogWarning("PLC block {Symbol} from {MachineId} is stamped {Stamped:O}, more than {Lead} after its arrival: the PLC's (or publisher's) clock is ahead. Its data counts as current at arrival.",
                memoryBlock.SymbolName, machineIdentifier, memoryBlock.Timestamp.ToDateTimeOffset(), StationTelemetryExtractor.MaxClockLead);
        }

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var pc = await db.ClientPcs.WithMachineIdentifier(machineIdentifier).FirstOrDefaultAsync(cancellationToken);
            await AdoptPendingClaimAsync(db, pc, cancellationToken);
            if (pc == null)
            {
                // Auto-provision basic ClientPc if not yet registered (bounded: rate and unassigned count)
                if (!await _autoRegistration.TryAdmitAsync(db, machineIdentifier, cancellationToken)) return false;
                pc = new ClientPc
                {
                    Id = Guid.NewGuid(),
                    Name = machineIdentifier,
                    // A host name only when the identifier is one (security review r10 A3-2); the system report fills it in.
                    Hostname = Heimdall.Contracts.Sanitization.HostNames.NormalizeOrNull(machineIdentifier),
                    MachineIdentifier = machineIdentifier,
                    // Not known until the agent's system info arrives (which then fills it in): no invented placeholder,
                    // which every other PLC-first device would collide with on the unique MAC index.
                    MacAddress = string.Empty,
                    LastOnline = DateTimeOffset.UtcNow
                };
                db.ClientPcs.Add(pc);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    _autoRegistration.ReleaseAdmission();
                    throw;
                }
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
                plcNode["LastUpdated"] = dataTime.ToString("o");
                plcNode["RawBytesLength"] = memoryBlock.RawMemory.Length;

                metaObj["AdsPlcMemory"] = plcNode;
                pc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(metaObj.ToJsonString());

                await db.SaveChangesAsync(cancellationToken);
                await WritePlcDevicePersistedAtAsync(devicePersistKey, now);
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
                        Timestamp = dataTime,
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

            var stationId = await PublishStationTelemetryAsync(db, pc, memoryBlock, now, PlcMemoryChangeGate.Source(machineIdentifier, memoryBlock), previous?.StationId);
            if (stationId is { } station) _freshness.RecordArrival(station, now);

            await WritePlcGateStateAsync(gateKey, new PlcMemoryGateState
            {
                ContentHash = contentHash,
                MetaSignature = metaSignature,
                ForwardedAt = now,
                StationId = stationId
            });

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error processing ADS PLC memory block for {MachineId}", machineIdentifier);
            return false;
        }
    }

    /// <summary>Rate limit of the "PLC clock ahead" warning: once per device every ten minutes.</summary>
    private static class ClockWarnings
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> LastWarned = new(StringComparer.Ordinal);

        public static bool ShouldLog(string machineIdentifier, DateTimeOffset now)
        {
            if (LastWarned.TryGetValue(machineIdentifier, out var last) && now - last < TimeSpan.FromMinutes(10)) return false;
            if (LastWarned.Count > 10_000) LastWarned.Clear();
            LastWarned[machineIdentifier] = now;
            return true;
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

    /// <summary>Cache key of the time the PC's PLC metadata (<c>SystemMetadata.AdsPlcMemory</c>, LastOnline) was last written.</summary>
    private static string PlcDevicePersistKey(string machineIdentifier) => "plc-memory-persisted:" + machineIdentifier;

    /// <summary>When the device's PLC metadata was last written; <see cref="DateTimeOffset.MinValue"/> when unknown (write now).</summary>
    private async Task<DateTimeOffset> ReadPlcDevicePersistedAtAsync(string key)
    {
        if (_cache == null) return DateTimeOffset.MinValue;
        try
        {
            return await _cache.GetAsync<DateTimeOffset>(key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read the PLC metadata write time; writing it now");
            return DateTimeOffset.MinValue;
        }
    }

    private async Task WritePlcDevicePersistedAtAsync(string key, DateTimeOffset at)
    {
        if (_cache == null) return;
        try
        {
            await _cache.SetAsync(key, at, PlcMemoryChangeGate.StateRetention);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to store the PLC metadata write time");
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

    public async Task<bool> ProcessPlcMemoryBatchAsync(AdsPlcMemoryBatch memoryBatch, string? callerAuthKey = null, DateTimeOffset? receivedAt = null, CancellationToken cancellationToken = default)
    {
        if (!ValidateCallerAuthentication(callerAuthKey)) return false;

        bool allOk = true;
        foreach (var block in memoryBatch.Blocks)
        {
            var ok = await ProcessPlcMemoryAsync(memoryBatch.MachineIdentifier, block, callerAuthKey, receivedAt, cancellationToken);
            if (!ok) allOk = false;
        }
        return allOk;
    }

    /// <summary>
    /// Adopts a pre-registered PC on the device's first message, whatever its kind (<see cref="PendingOrganizationClaim"/>,
    /// security review r10 A3-5), and saves it at once so that rows the message writes are not the claimant's.
    /// </summary>
    private async Task AdoptPendingClaimAsync(AppDbContext db, ClientPc? pc, CancellationToken cancellationToken)
    {
        if (PendingOrganizationClaim.Adopt(pc) is not { } claimed) return;
        await db.SaveChangesAsync(cancellationToken);
        _logger.LogWarning("Client PC {ClientPcId} ({MachineIdentifier}) sent its first message on a registration of organisation {OrganizationId}: adopted without an organisation until a system administrator confirms the claim",
            pc!.Id, Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(pc.MachineIdentifier), claimed);
    }

    public async Task<bool> ProcessAgentEventAsync(AgentEventMessage eventMessage, string? callerAuthKey = null, CancellationToken cancellationToken = default)
    {
        if (!ValidateCallerAuthentication(callerAuthKey)) return false;

        if (AgentLifecycleIngestor.IsLifecycleEvent(eventMessage))
        {
            return await ProcessAgentLifecycleEventAsync(eventMessage, cancellationToken);
        }

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var pc = await db.ClientPcs.WithMachineIdentifier(eventMessage.MachineIdentifier).FirstOrDefaultAsync(cancellationToken);
            await AdoptPendingClaimAsync(db, pc, cancellationToken);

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
            if (pc != null && eventMessage.Source == AgentCommandResults.Source)
            {
                await AgentCommandResults.ApplyAsync(db, pc.Id, eventMessage.PayloadJson, DateTimeOffset.UtcNow, _logger, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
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
    private async Task<bool> ProcessAgentLifecycleEventAsync(AgentEventMessage eventMessage, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

            if (!AgentLifecycleIngestor.TryParse(eventMessage, now, out var report, out var error))
            {
                _logger.LogWarning("Quarantining invalid lifecycle report from {MachineId}: {Error}", eventMessage.MachineIdentifier, error);
                await QuarantineLifecycleAsync(db, eventMessage, error!, null, cancellationToken);
                return false;
            }

            var pc = await db.ClientPcs.WithMachineIdentifier(eventMessage.MachineIdentifier).FirstOrDefaultAsync(cancellationToken);
            if (pc == null)
            {
                _logger.LogWarning("Quarantining lifecycle report {EventId} for unknown device {MachineId}", report!.EventId, eventMessage.MachineIdentifier);
                await QuarantineLifecycleAsync(db, eventMessage, $"lifecycle report for unknown device '{eventMessage.MachineIdentifier}'", null, cancellationToken);
                return false;
            }
            await AdoptPendingClaimAsync(db, pc, cancellationToken);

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

            await db.SaveChangesAsync(cancellationToken);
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
                    await _cache.InvalidateNamespaceAsync(Heimdall.Contracts.Caching.CacheKeyFactory.Inventory.Namespace);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to evict the client PC cache after a lifecycle report");
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error processing lifecycle report from {MachineId}", eventMessage.MachineIdentifier);
            return false;
        }
    }

    private static async Task QuarantineLifecycleAsync(AppDbContext db, AgentEventMessage eventMessage, string reason, string? organizationId, CancellationToken cancellationToken)
    {
        db.MalformedTelemetryRecords.Add(new MalformedTelemetryRecord
        {
            SourceIdentifier = string.IsNullOrWhiteSpace(eventMessage.MachineIdentifier) ? eventMessage.Hostname : eventMessage.MachineIdentifier,
            IngestionChannel = AgentLifecycleIngestor.QuarantineChannel,
            ErrorReason = reason,
            RawPayload = MalformedTelemetryRecord.CapPayload(Google.Protobuf.MessageExtensions.ToByteArray(eventMessage)),
            OrganizationId = organizationId ?? string.Empty,
            QuarantinedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<TelemetryBatchResponse> ProcessTelemetryBatchAsync(TelemetryBatchRequest batchRequest, string? callerAuthKey = null, CancellationToken cancellationToken = default)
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
        await using (var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var pc = await db.ClientPcs.WithMachineIdentifier(batchRequest.MachineIdentifier).FirstOrDefaultAsync(cancellationToken);
            await AdoptPendingClaimAsync(db, pc, cancellationToken);
            var stations = pc == null
                ? new List<DataPointStation>()
                : (await db.Machines.AsNoTracking()
                    .Where(m => m.StationControllers.Any(sc => sc.ClientPcId == pc.Id))
                    .Select(m => new { m.Id, m.OrganizationId, m.CustomIdentifier, m.PinnedObjectHandle, m.Name })
                    .ToListAsync(cancellationToken))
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
    /// Hands a station sample to the station sinks (alert rules, telemetry history) and queues it for Lua TelemetryChange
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
            try
            {
                // Feeds the Lua telemetry ring buffer and queues the TelemetryChange scripts (the machine's organisation's
                // and the global ones, each in its owner's scope); the scripts run on the Lua workers, not on this one.
                await _luaAutomation.QueueTelemetryChangeForMachineAsync(sample.MachineId.ToString(), sample.OrganizationId, sample.Metrics);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lua telemetry evaluation failed for {Machine}", sample.MachineId);
            }
        }
    }

    /// <summary>
    /// Station telemetry path: PLC block with station fields → merged snapshot in the distributed
    /// cache (read by GET /api/v1/analytics/station-kpis) → SignalR StationOscillationReceived /
    /// StationTelemetryReceived to the station's organization group → station telemetry sinks
    /// (alert rules, telemetry history) → Lua TelemetryChange queue (the scripts run on the Lua workers).
    /// Every stage is failure-isolated: none of them can fail the ingestion itself. Returns the
    /// station the block was attributed to (null when it carries no station telemetry or no unique
    /// station is bound), so the change gate can attribute later unchanged copies of the block.
    /// The sample's time is never later than <paramref name="receivedAt"/>; fields the block's
    /// <paramref name="source"/> reported before and now leaves out (bad quality) become no data, and a
    /// cleared field is broadcast even when the block has none of its kind left, so open pages clear it at once.
    /// A block of <paramref name="previousStation"/> that carries no station field any more removes its source
    /// from that station (<see cref="ClearSourceAsync"/>).
    /// </summary>
    private async Task<Guid?> PublishStationTelemetryAsync(AppDbContext db, ClientPc pc, AdsPlcMemoryBlock block, DateTimeOffset receivedAt, string source,
        Guid? previousStation = null)
    {
        StationTelemetrySnapshot? sample;
        List<(string Metric, double Value)> metrics;
        try
        {
            sample = StationTelemetryExtractor.Extract(block, out metrics, receivedAt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract station telemetry from {Symbol}", block.SymbolName);
            return null;
        }
        if (sample == null)
        {
            if (previousStation is { } station) await ClearSourceAsync(db, station, source, receivedAt);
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

        var identity = Identity(machine);
        // Read-merge-write of the shared snapshot. MQTT ingestion runs devices in parallel, so two
        // controllers bound to one station could otherwise overwrite each other's fields.
        var stationLock = StationSnapshotLocks.For(machine.Id);
        StationTelemetrySnapshot snapshot;
        List<string> cleared;
        await stationLock.WaitAsync();
        try
        {
            snapshot = await ReadSnapshotAsync(machine.Id) ?? new StationTelemetrySnapshot { MachineId = machine.Id };
            snapshot.MachineId = machine.Id;
            snapshot.OrganizationId = machine.OrganizationId;
            cleared = snapshot.MergeFrom(sample, source, receivedAt);
            if (cleared.Count > 0)
            {
                _logger.LogDebug("Station {Machine}: {Source} no longer reports {Fields} (bad quality); shown as no data",
                    machine.Id, block.SymbolName, string.Join(", ", cleared));
            }
            await WriteSnapshotAsync(snapshot);
        }
        finally
        {
            stationLock.Release();
        }
        _sourceRegistry.Track(identity);

        if (_hubContext != null)
        {
            try
            {
                var clients = MaintenanceHubGroups.ForStation(_hubContext.Clients, machine.OrganizationId, machine.Id);
                // Also when this block lost its last dynamics or production field, or open pages keep it until reload.
                if (sample.HasDynamics || cleared.Exists(StationTelemetrySnapshot.IsDynamicsField))
                {
                    await StationTelemetryBroadcasts.OscillationAsync(clients, identity, sample, source, sample.LastTelemetryAt ?? DateTimeOffset.UtcNow);
                }
                if (sample.HasProduction || cleared.Exists(StationTelemetrySnapshot.IsProductionField))
                {
                    await StationTelemetryBroadcasts.KpiAsync(clients, identity, snapshot);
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
    /// A block that carried station fields for <paramref name="stationId"/> now carries none (every point bad, or the fields
    /// removed): its <paramref name="source"/>'s fields become no data (unless another source reports them) and the clear is
    /// broadcast. Failure-isolated.
    /// </summary>
    private async Task ClearSourceAsync(AppDbContext db, Guid stationId, string source, DateTimeOffset receivedAt)
    {
        if (_cache == null) return;
        try
        {
            var machine = await db.Machines.FirstOrDefaultAsync(m => m.Id == stationId);
            if (machine == null) return;
            StationTelemetrySnapshot? snapshot;
            ExpiredStationSource? removed;
            var stationLock = StationSnapshotLocks.For(stationId);
            await stationLock.WaitAsync();
            try
            {
                snapshot = await ReadSnapshotAsync(stationId);
                removed = snapshot?.RemoveSource(source);
                if (snapshot == null || removed == null) return;
                await WriteSnapshotAsync(snapshot);
            }
            finally
            {
                stationLock.Release();
            }
            _logger.LogDebug("Station {Machine}: {Source} reports no station field any more; {Fields} shown as no data",
                stationId, source, string.Join(", ", removed.Cleared));
            if (_hubContext != null) await StationTelemetryBroadcasts.SourceGoneAsync(_hubContext, Identity(machine), snapshot, removed, receivedAt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear the station fields of {Source} for {Machine}", source, stationId);
        }
    }

    private static StationIdentity Identity(Machine machine) =>
        new(machine.Id, machine.OrganizationId, StationHandle(machine), machine.DisplayName ?? machine.Name);

    private async Task<StationTelemetrySnapshot?> ReadSnapshotAsync(Guid machineId)
    {
        if (_cache == null) return null;
        try
        {
            return await _cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machineId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read station telemetry snapshot for {Machine}", machineId);
            return null;
        }
    }

    private async Task WriteSnapshotAsync(StationTelemetrySnapshot snapshot)
    {
        if (_cache == null) return;
        try
        {
            await _cache.SetAsync(StationTelemetryStore.Key(snapshot.MachineId), snapshot, StationTelemetryStore.Retention);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to store station telemetry snapshot for {Machine}", snapshot.MachineId);
        }
    }

    /// <summary>
    /// The station a PLC block belongs to: the controlled machine named by the block's
    /// <c>StationId</c>/<c>MachineId</c> metadata, otherwise the PC's only controlled machine.
    /// Ambiguous blocks (several machines, no metadata) are not attributed.
    /// </summary>
    private static async Task<Machine?> ResolveStationAsync(AppDbContext db, ClientPc pc, AdsPlcMemoryBlock block)
    {
        var machines = await db.Machines.AsNoTracking()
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
