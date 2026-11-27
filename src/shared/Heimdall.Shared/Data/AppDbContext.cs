using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Heimdall.Shared.Data;

/// <summary>
/// Represents the database context for the Heimdall application, providing access to all entities.
/// Configures entity mappings, relationships, graph-relational edges, encrypted fields, and EF Core GIN indexes for JSONB columns.
/// </summary>
public class AppDbContext : DbContext
{
    /// <summary>
    /// Active organization identifier for multi-tenant query filtering.
    /// When populated, automatically filters tenant-scoped entities.
    /// </summary>
    public string? CurrentOrganizationId { get; set; }

    /// <summary>
    /// When true, <see cref="SaveChangesAsync(bool, CancellationToken)"/> refuses to add, change or delete a row
    /// with an <c>OrganizationId</c> other than <see cref="CurrentOrganizationId"/> (null scope: only rows without
    /// an organisation). Set for automated runs on someone else's behalf (Lua trigger scripts), whose writes must
    /// stay inside the owner's scope even where the read filters show shared rows.
    /// </summary>
    public bool EnforceWriteScope { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="AppDbContext"/> class.
    /// </summary>
    /// <param name="options">The options to be used by this context.</param>
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    /// <inheritdoc />
    /// <remarks>Assigns ticket numbers to new tickets first (<see cref="TicketNumberAllocator"/>).</remarks>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (EnforceWriteScope) EnsureWritesInScope();
        await TicketNumberAllocator.AssignAsync(this, cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>Throws <see cref="WriteScopeViolationException"/> for a pending write outside <see cref="CurrentOrganizationId"/>.</summary>
    private void EnsureWritesInScope()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            if (entry.Metadata.FindProperty("OrganizationId") == null) continue;
            var property = entry.Property("OrganizationId");
            var current = property.CurrentValue as string;
            var original = entry.State == EntityState.Added ? current : property.OriginalValue as string;
            if (!InWriteScope(current) || !InWriteScope(original))
            {
                throw new WriteScopeViolationException(
                    $"{entry.Metadata.ClrType.Name} of organisation '{original ?? current}' is outside the write scope '{CurrentOrganizationId ?? "(platform)"}'.");
            }
        }
    }

    /// <summary>Whether a row of <paramref name="organizationId"/> is inside the write scope <see cref="EnforceWriteScope"/> applies.</summary>
    public bool InWriteScope(string? organizationId) =>
        string.IsNullOrEmpty(organizationId) ? CurrentOrganizationId == null : organizationId == CurrentOrganizationId;

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        // Deliberately blocking: the synchronous EF API has to stay synchronous, and the allocator only
        // exists as async. ASP.NET Core has no synchronization context, so this cannot deadlock; request
        // code uses SaveChangesAsync.
        if (EnforceWriteScope) EnsureWritesInScope();
        TicketNumberAllocator.AssignAsync(this, CancellationToken.None).GetAwaiter().GetResult();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    // Domain Sets
    public DbSet<BaseInventoryItem> InventoryItems { get; set; }
    public DbSet<InventoryUsageRecord> InventoryUsageRecords { get; set; }
    public DbSet<AlertRule> AlertRules { get; set; }
    public DbSet<AlertEvent> AlertEvents { get; set; }
    public DbSet<StationTelemetryMinute> StationTelemetryMinutes { get; set; }
    public DbSet<ClientPcMetricMinute> ClientPcMetricMinutes { get; set; }
    public DbSet<ClientPc> ClientPcs { get; set; }
    public DbSet<Machine> Machines { get; set; }
    public DbSet<StationController> StationControllers { get; set; }
    public DbSet<HardwareComponent> HardwareComponents { get; set; }
    public DbSet<SoftwareAsset> SoftwareAssets { get; set; }
    public DbSet<SoftwareComponent> SoftwareComponents { get; set; }
    public DbSet<PcHardware> PcHardwares { get; set; }
    public DbSet<EquipmentInterconnect> EquipmentInterconnects { get; set; }
    public DbSet<MaintenanceTicket> MaintenanceTickets { get; set; }
    public DbSet<TicketComment> TicketComments { get; set; }
    public DbSet<TicketAttachment> TicketAttachments { get; set; }
    public DbSet<ResponsibleTeam> ResponsibleTeams { get; set; }

    public DbSet<FloorPlan> FloorPlans { get; set; }
    public DbSet<UserRole> UserRoles { get; set; }
    public DbSet<Manufacturer> Manufacturers { get; set; }
    public DbSet<Supplier> Suppliers { get; set; }
    public DbSet<KnownTag> KnownTags { get; set; }
    public DbSet<InventoryItemTag> InventoryItemTags { get; set; }
    public DbSet<QueuedAgentCommand> QueuedAgentCommands { get; set; }
    public DbSet<AgentEvent> AgentEvents { get; set; }
    public DbSet<AgentCrashReport> AgentCrashReports { get; set; }
    public DbSet<MachineGroup> MachineGroups { get; set; }
    public DbSet<TechnicianRule> TechnicianRules { get; set; }
    public DbSet<ShiftAbsence> ShiftAbsences { get; set; }

    // Machine Components, Recipes & Assets
    public DbSet<GenericTemplate> GenericTemplates { get; set; }
    public DbSet<ComponentRecipe> ComponentRecipes { get; set; }
    public DbSet<MachineComponent> MachineComponents { get; set; }
    public DbSet<ComponentPartHistory> ComponentPartHistories { get; set; }
    public DbSet<MachineServiceLog> MachineServiceLogs { get; set; }
    public DbSet<LicenseAsset> LicenseAssets { get; set; }
    public DbSet<MachineDocument> MachineDocuments { get; set; }

    // Delegations, Skills & Personnel
    public DbSet<MachineDelegationBinding> MachineDelegationBindings { get; set; }
    public DbSet<DelegationRecipe> DelegationRecipes { get; set; }
    public DbSet<SkillDefinition> SkillDefinitions { get; set; }
    public DbSet<PersonnelSkill> PersonnelSkills { get; set; }
    public DbSet<PersonnelGroup> PersonnelGroups { get; set; }
    public DbSet<PersonnelGroupMember> PersonnelGroupMembers { get; set; }
    public DbSet<SecurityGroup> SecurityGroups { get; set; }
    public DbSet<SecurityGroupMember> SecurityGroupMembers { get; set; }
    public DbSet<FunctionalSetting> FunctionalSettings { get; set; }
    public DbSet<MachineGroupMembership> MachineGroupMemberships { get; set; }
    public DbSet<DelegationMaintenanceGroup> DelegationMaintenanceGroups { get; set; }
    public DbSet<DelegationMachineGroup> DelegationMachineGroups { get; set; }

    // System Governance, Identity & PKI Sets
    public DbSet<SecurityGroupMapping> SecurityGroupMappings { get; set; }
    public DbSet<AutomationApiKey> AutomationApiKeys { get; set; }
    public DbSet<SystemSetting> SystemSettings { get; set; }
    public DbSet<ClientCertificateRecord> ClientCertificates { get; set; }
    public DbSet<PluginPackageRecord> PluginPackages { get; set; }
    public DbSet<TicketNumberCounter> TicketNumberCounters { get; set; }
    public DbSet<StoredFile> StoredFiles { get; set; }
    public DbSet<TicketErrorTemplate> TicketErrorTemplates { get; set; }
    public DbSet<TicketErrorTemplateVersion> TicketErrorTemplateVersions { get; set; }
    public DbSet<ErrorCatalogRevision> ErrorCatalogRevisions { get; set; }
    public DbSet<TaskTrackerConnection> TaskTrackerConnections { get; set; }
    public DbSet<TaskBoardTask> TaskBoardTasks { get; set; }
    public DbSet<TicketTaskLink> TicketTaskLinks { get; set; }
    public DbSet<TaskBoardTaskDependency> TaskBoardTaskDependencies { get; set; }
    public DbSet<TaskBoardComment> TaskBoardComments { get; set; }
    public DbSet<TaskBoardMention> TaskBoardMentions { get; set; }
    public DbSet<ComponentTelemetryBinding> ComponentTelemetryBindings { get; set; }
    public DbSet<OuCertificateRule> OuCertificateRules { get; set; }
    public DbSet<TrustedCaCertificate> TrustedCaCertificates { get; set; }
    public DbSet<MqttDevicePin> MqttDevicePins { get; set; }
    public DbSet<SchemaVersionManifest> SchemaVersionManifests { get; set; }
    public DbSet<AuditLog> AuditLogs { get; set; }
    public DbSet<MalformedTelemetryRecord> MalformedTelemetryRecords { get; set; }
    public DbSet<AdOuGovernance> AdOuGovernances { get; set; }

    // Parts-inventory catalogues (formerly BFF in-process stores)
    public DbSet<InventorySupplier> InventorySuppliers { get; set; }
    public DbSet<InventoryAssetTemplate> InventoryAssetTemplates { get; set; }
    public DbSet<SparePartPolicy> SparePartPolicies { get; set; }
    public DbSet<DiagnosticSnapshot> DiagnosticSnapshots { get; set; }

    // Lua automation scripts (Heimdall.Shared.Lua sandbox)
    public DbSet<LuaScriptRecord> LuaScripts { get; set; }
    public DbSet<LuaScriptSchedule> LuaScriptSchedules { get; set; }
    public DbSet<LuaScriptRun> LuaScriptRuns { get; set; }
    /// <summary>Requests for a right a script's run-as user lacks, and the grants they became.</summary>
    public DbSet<LuaAccessRequest> LuaAccessRequests { get; set; }

    // Ticket escalation matrix (versions), escalation history and the runner's lease
    public DbSet<EscalationMatrixVersion> EscalationMatrixVersions { get; set; }
    public DbSet<TicketEscalationEvent> TicketEscalationEvents { get; set; }
    public DbSet<EscalationRunnerLease> EscalationRunnerLeases { get; set; }

    // Backend-owned organisation settings (time zone)
    public DbSet<OrganizationSettings> OrganizationSettings { get; set; }

    // Auth Sets (Managed by Better-Auth, excluded from migrations)
    public DbSet<AuthUser> AuthUsers { get; set; }
    public DbSet<AuthSession> AuthSessions { get; set; }
    public DbSet<AuthOrganization> AuthOrganizations { get; set; }
    public DbSet<AuthMember> AuthMembers { get; set; }

    /// <summary>
    /// Configures the schema needed for the model.
    /// </summary>
    /// <param name="modelBuilder">The builder being used to construct the model for this context.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Set default schema for backend entities
        modelBuilder.HasDefaultSchema("backend");

        bool isInMemory = Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory";

        // Entity mappings: one IEntityTypeConfiguration<T> per entity under Data/Configurations.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        if (isInMemory)
        {
            ApplyInMemoryOverrides(modelBuilder);
        }

        // Tenant filters reference this context instance (CurrentOrganizationId), so they stay here:
        // a filter built in a configuration class would capture a value instead of the per-context parameter.
        ApplyTenantQueryFilters(modelBuilder);
    }

    /// <summary>
    /// The InMemory provider (tests) has no jsonb: JsonDocument and JSON POCO columns are stored as strings
    /// and the jsonb-only <see cref="FloorPlan.Anchors"/> is not mapped. Column types and index methods set by
    /// the configurations are relational annotations the InMemory provider ignores.
    /// </summary>
    private static void ApplyInMemoryOverrides(ModelBuilder modelBuilder)
    {
        var jsonConverter = new ValueConverter<System.Text.Json.JsonDocument?, string?>(
            v => v == null ? null : v.RootElement.GetRawText(),
            v => v == null ? null : System.Text.Json.JsonDocument.Parse(v, default));

        var stringListConverter = new ValueConverter<List<string>, string>(
            v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
            v => SafeDeserializeJson<List<string>>(v) ?? new List<string>());

        modelBuilder.Entity<BaseInventoryItem>()
            .Property(e => e.Metadata)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<UserRole>()
            .Property(e => e.Privileges)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<ClientPc>()
            .Property(e => e.SystemMetadata)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<ClientPc>()
            .Property(e => e.OuTags)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<ComponentRecipe>()
            .Property(e => e.AutoTags)
            .HasConversion(stringListConverter);

        modelBuilder.Entity<MachineComponent>()
            .Property(e => e.Tags)
            .HasConversion(stringListConverter);

        // Converters for ClientPc POCOs with safe deserialization
        modelBuilder.Entity<ClientPc>().Property(e => e.FreeDiskSpace)
            .HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => SafeDeserializeJson<DiskSpaceInfo>(v));

        modelBuilder.Entity<ClientPc>().Property(e => e.MonitoringConfig)
            .HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => SafeDeserializeJson<ResourceMonitoringConfig>(v));

        modelBuilder.Entity<ClientPc>().Property(e => e.ResourceAverages)
            .HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => SafeDeserializeJson<ResourceAverages>(v));

        modelBuilder.Entity<ClientPc>().Property(e => e.AlertingLimits)
            .HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => SafeDeserializeJson<AlertingLimits>(v));

        modelBuilder.Entity<StationController>()
            .Property(e => e.Metadata)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<EquipmentInterconnect>()
            .Property(e => e.Metadata)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<MaintenanceTicket>()
            .Property(e => e.Metadata)
            .HasConversion(jsonConverter);

        modelBuilder.Entity<FloorPlan>().Ignore(e => e.Anchors);
    }

    private void ApplyTenantQueryFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BaseInventoryItem>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<ClientPc>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<SkillDefinition>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<PersonnelSkill>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<ComponentTelemetryBinding>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<TicketErrorTemplate>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<TicketErrorTemplateVersion>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<ErrorCatalogRevision>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationKey == string.Empty || e.OrganizationKey == CurrentOrganizationId);

        modelBuilder.Entity<StoredFile>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<MaintenanceTicket>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Links follow their ticket's visibility. The closure gate reads them without filters (TicketClosureGate).
        modelBuilder.Entity<TicketTaskLink>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Connections hold credentials: never shared with tenants (platform rows without an organization stay
        // with platform administrators).
        modelBuilder.Entity<TaskTrackerConnection>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        // Board tasks follow the ticket rule: tasks without an organization are shared.
        modelBuilder.Entity<TaskBoardTask>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        // Dependencies, comments and mentions carry their task's organization and follow the task's rule.
        modelBuilder.Entity<TaskBoardTaskDependency>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<TaskBoardComment>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<TaskBoardMention>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<PersonnelGroup>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<SecurityGroup>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<StationTelemetryMinute>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<ClientPcMetricMinute>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<AlertRule>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<AlertEvent>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<InventoryUsageRecord>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<AgentCrashReport>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<AgentEvent>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<QueuedAgentCommand>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<AuditLog>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<InventorySupplier>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<InventoryAssetTemplate>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<SparePartPolicy>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Plugin packages: platform plugins (no organisation) are shared and read-only for tenants; an organisation's
        // plugins (bundle and files) stay private to it.
        modelBuilder.Entity<PluginPackageRecord>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Certificates without an organization are platform certificates (the server's countersigning identity,
        // issuance by platform administrators): unlike shared catalogue rows they stay hidden from tenants.
        modelBuilder.Entity<ClientCertificateRecord>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Global (null-organization) OU rules and approvals apply to every tenant; tenants add their own.
        modelBuilder.Entity<OuCertificateRule>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        modelBuilder.Entity<AdOuGovernance>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Global (organization-less) templates are shared; organization templates stay tenant-private.
        modelBuilder.Entity<GenericTemplate>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Catalogues: global rows (no organisation) are shared and read-only for tenants (TenantWriteScope);
        // each organisation's own rows stay private.
        modelBuilder.Entity<DelegationRecipe>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<ComponentRecipe>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<TechnicianRule>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<ShiftAbsence>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Global (platform-owned) Lua scripts are visible to every tenant (read-only); tenant scripts stay private.
        modelBuilder.Entity<LuaScriptRecord>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        // A script's schedule and run history follow its owner and are deleted with it.
        modelBuilder.Entity<LuaScriptSchedule>()
            .HasOne<LuaScriptRecord>().WithOne().HasForeignKey<LuaScriptSchedule>(e => e.ScriptId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<LuaScriptSchedule>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<LuaScriptRun>()
            .HasOne<LuaScriptRecord>().WithMany().HasForeignKey(e => e.ScriptId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<LuaScriptRun>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Access requests of a script follow its owner and are deleted with it.
        modelBuilder.Entity<LuaAccessRequest>()
            .HasOne<LuaScriptRecord>().WithMany().HasForeignKey(e => e.ScriptId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<LuaAccessRequest>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);

        // Escalation history follows its ticket's visibility. Matrix versions are keyed by OrganizationKey and
        // scoped by the escalation service (own key, else the platform default).
        modelBuilder.Entity<TicketEscalationEvent>()
            .HasQueryFilter(e => CurrentOrganizationId == null || e.OrganizationId == null || e.OrganizationId == CurrentOrganizationId);
    }

    private static T? SafeDeserializeJson<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(json, (System.Text.Json.JsonSerializerOptions?)null);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
