namespace Heimdall.Contracts.Security;

/// <summary>
/// Canonical role definitions used across Heimdall authentication and authorization policies.
/// Eliminates hardcoded magic strings.
/// </summary>
public static class HeimdallRoles
{
    public const string SystemAdmin = "system_admin";
    public const string HeimdallAdmin = "heimdall_admin";
    public const string Admin = "admin";
    public const string PlantDirector = "plant_director";
    public const string ItAdmin = "it_admin";
    public const string ItSiteAdmin = "it_site_admin";
    public const string EngineeringAdmin = "engineering_admin";
    public const string PlantEngineeringManager = "plant_engineering_manager";
    public const string SeniorEngineeringManager = "senior_engineering_manager";
    public const string GroupLeader = "group_leader";
    public const string ShiftLeader = "shift_leader";
    public const string LeadEngineer = "lead_engineer";
    public const string ControlsEngineer = "controls_engineer";
    public const string Engineer = "engineer";
    public const string Technician = "technician";
    public const string OperativePlanner = "operative_planner";
    public const string Operator = "operator";
    public const string Manager = "manager";
    public const string User = "user";

    /// <summary>Every role above; mapping targets (security group mappings) must be one of them.</summary>
    public static readonly string[] All =
    {
        SystemAdmin, HeimdallAdmin, Admin, PlantDirector, ItAdmin, ItSiteAdmin, EngineeringAdmin,
        PlantEngineeringManager, SeniorEngineeringManager, GroupLeader, ShiftLeader, LeadEngineer,
        ControlsEngineer, Engineer, Technician, OperativePlanner, Operator, Manager, User
    };

    /// <summary>
    /// Roles that satisfy <see cref="AuthorizationPolicies.SystemAdministration"/>: system administration
    /// (users, roles and sessions, authentication and delegation settings, PKI and trust store, system
    /// settings, automation API keys, security group mappings, plugin signing, development tools).
    /// The plant director is not one of them.
    /// </summary>
    public static readonly string[] PlatformAdministration = { SystemAdmin, HeimdallAdmin, Admin };

    /// <summary>
    /// Roles that satisfy <see cref="AuthorizationPolicies.PlantWideAccess"/>: they read and write plant data
    /// (machines, machine groups, tickets, tasks, inventory, escalation matrix, delegations, organisations,
    /// scripts, alert rules, templates, telemetry configuration) in every organisation and are not
    /// tenant-scoped. The platform administrators plus the plant director. Outside IT automation cannot map
    /// a directory group to one of them, and only a platform administrator can.
    /// </summary>
    public static readonly string[] PlantWideAccess = { SystemAdmin, HeimdallAdmin, Admin, PlantDirector };
}

/// <summary>
/// Canonical authorization policy names declared in ASP.NET Core Program.cs.
/// </summary>
public static class AuthorizationPolicies
{
    /// <summary>System administration; see <see cref="HeimdallRoles.PlatformAdministration"/>.</summary>
    public const string SystemAdministration = "SystemAdministration";
    /// <summary>Plant data of every organisation, read and write; see <see cref="HeimdallRoles.PlantWideAccess"/>.</summary>
    public const string PlantWideAccess = "PlantWideAccess";
    /// <summary>
    /// Agent plugins: register (countersign), push and delete. The roles of
    /// <see cref="EndpointConfigManagement"/> without the plant director (plugin signing is system administration).
    /// </summary>
    public const string PluginManagement = "PluginManagement";
    public const string ItAdministration = "ItAdministration";
    public const string EngineeringAdministration = "EngineeringAdministration";
    public const string EndpointConfigManagement = "EndpointConfigManagement";
    public const string RemoteExecution = "RemoteExecution";
    public const string MaintenanceOperations = "MaintenanceOperations";
    public const string LineStopRequest = "LineStopRequest";
    public const string FunctionalSettingsManagement = "FunctionalSettingsManagement";
    public const string DelegationManagement = "DelegationManagement";
    public const string SkillsManagement = "SkillsManagement";
    public const string ComponentManagement = "ComponentManagement";
    /// <summary>Edit the ticket escalation matrix (managers and administrators); everyone with ticket access reads it.</summary>
    public const string EscalationMatrixManagement = "EscalationMatrixManagement";
    /// <summary>
    /// Create organizations and manage the ones the caller is a member of (Heimdall administrators:
    /// every organization). Met by the roles in <see cref="OrganizationManagementRules.Roles"/> or by
    /// the explicit per-user grant <see cref="HeimdallPermissions.OrganizationsManage"/>.
    /// </summary>
    public const string OrganizationManagement = "OrganizationManagement";

    /// <summary>Automation API key (<see cref="AutomationApiKeyDefaults.Scheme"/>) holding <see cref="AutomationApiScopes.SecurityGroupsRead"/>.</summary>
    public const string AutomationSecurityGroupsRead = "AutomationSecurityGroupsRead";
    /// <summary>Automation API key holding <see cref="AutomationApiScopes.SecurityGroupsWrite"/>.</summary>
    public const string AutomationSecurityGroupsWrite = "AutomationSecurityGroupsWrite";
    /// <summary>Automation API key holding <see cref="AutomationApiScopes.SecurityGroupsEvaluate"/>.</summary>
    public const string AutomationSecurityGroupsEvaluate = "AutomationSecurityGroupsEvaluate";
}

/// <summary>Authentication scheme of outside IT automation API keys (table <c>automation_api_keys</c>).</summary>
public static class AutomationApiKeyDefaults
{
    public const string Scheme = "AutomationApiKey";
    /// <summary>Header carrying the key; <c>Authorization: Bearer hmd_auto_...</c> is accepted as well.</summary>
    public const string HeaderName = "X-Api-Key";
    /// <summary>Prefix of every generated key; distinguishes keys from Better-Auth session tokens.</summary>
    public const string KeyPrefix = "hmd_auto_";
    /// <summary>One claim per granted scope.</summary>
    public const string ScopeClaimType = "heimdall:api_scope";
    /// <summary>Id of the authenticated key.</summary>
    public const string KeyIdClaimType = "heimdall:api_key_id";
    /// <summary>System type of the authenticated key (ServiceNow, Jira, ...).</summary>
    public const string SystemTypeClaimType = "heimdall:api_key_system";
}

/// <summary>Scopes an automation API key can be granted.</summary>
public static class AutomationApiScopes
{
    public const string SecurityGroupsRead = "security_groups:read";
    public const string SecurityGroupsWrite = "security_groups:write";
    public const string SecurityGroupsEvaluate = "security_groups:evaluate";
    public const string TicketsCreate = "tickets:create";

    public static readonly string[] All = { SecurityGroupsRead, SecurityGroupsWrite, SecurityGroupsEvaluate, TicketsCreate };

    /// <summary>Granted when a key is created without explicit scopes: read and evaluate only.</summary>
    public static readonly string[] Default = { SecurityGroupsRead, SecurityGroupsEvaluate };
}

/// <summary>
/// Who holds <see cref="AuthorizationPolicies.OrganizationManagement"/>. Mirrored by
/// <c>POLICY_ROLES.OrganizationManagement</c> / <c>ORGANIZATION_ADMIN_ROLES</c> in
/// src/frontend/web/app/utils/roles.ts (RoleCatalogConsistency.test.ts checks both).
/// </summary>
public static class OrganizationManagementRules
{
    /// <summary>
    /// Heimdall administrators and the plant director: manage every organization, member or not
    /// (the same roles as <see cref="HeimdallRoles.PlantWideAccess"/>).
    /// </summary>
    public static readonly string[] HeimdallAdminRoles =
    {
        HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector
    };

    /// <summary>
    /// Roles holding the right by role: Heimdall administrators plus middle managers and up.
    /// First-line supervisors (shift_leader), senior individual contributors (lead_engineer), the IT
    /// roles and everyone else need the explicit grant.
    /// </summary>
    public static readonly string[] Roles =
    {
        HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin,
        HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager,
        HeimdallRoles.SeniorEngineeringManager, HeimdallRoles.GroupLeader, HeimdallRoles.Manager
    };
}

/// <summary>Claim types Heimdall issues besides the standard ones.</summary>
public static class HeimdallClaimTypes
{
    /// <summary>One claim per explicit per-user permission grant (auth.user.permissions).</summary>
    public const string Permission = "heimdall:permission";
}

/// <summary>
/// Fine-grained permission keys used in Security Groups.
/// </summary>
public static class HeimdallPermissions
{
    public const string SystemSettingsManage = "system:settings:manage";
    public const string SystemPkiManage = "system:pki:manage";
    public const string SystemAgentsManage = "system:agents:manage";
    public const string SystemAuditRead = "system:audit:read";

    public const string FunctionalSettingsManage = "functional:settings:manage";
    public const string MachinesManage = "functional:machines:manage";
    public const string ComponentsManage = "functional:components:manage";
    public const string DelegationsManage = "functional:delegations:manage";
    public const string TicketsManage = "functional:tickets:manage";
    public const string SkillsManage = "functional:skills:manage";
    public const string LineStopApprove = "functional:linestop:approve";
    public const string InventoryManage = "functional:inventory:manage";

    /// <summary>Explicit per-user grant of <see cref="AuthorizationPolicies.OrganizationManagement"/>.</summary>
    public const string OrganizationsManage = "organizations.manage";
}

