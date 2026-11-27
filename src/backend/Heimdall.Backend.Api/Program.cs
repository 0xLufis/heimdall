using Heimdall.Backend.Api.Configuration;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Npgsql;
using Heimdall.Backend.Api.Security.RateLimiting;

#if HEIMDALL_DEV
// Development only: a .env file in the working directory. A release build takes its environment from the service
// manager or the container (systemd EnvironmentFile=/etc/heimdall/backend.env, compose env_file), never from a file
// that anything with write access to the working directory could drop and that DotNetEnv lets override the real
// environment (review r10 B-3).
DotNetEnv.Env.Load();
#endif

var builder = WebApplication.CreateBuilder(args);

// --- Connection String and DataSource declaration ---
var connectionString = builder.Configuration["DATABASE_URL"]
    ?? builder.Configuration.GetConnectionString("DefaultConnection");

if (string.IsNullOrEmpty(connectionString))
{
    if (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Test"))
    {
        connectionString = "Host=localhost;Port=5432;Database=heimdall_dev_db;Username=dotnet_backend;Password=your_backend_pw";
    }
    else
    {
        throw new InvalidOperationException("CRITICAL SECURITY CONFIGURATION ERROR: DATABASE_URL or ConnectionStrings:DefaultConnection must be specified via environment variables.");
    }
}

NpgsqlDataSource? dataSource = null;

// Kestrel bindings (Heimdall.Backend.Api.Configuration.KestrelBindings): Development listens on 5099 and 5001;
// elsewhere the configured URLs decide (ASPNETCORE_URLS, e.g. http://+:5001 in docker-compose.prod.yml), and
// only without any the built-in 5099 (plus HTTPS 7158 with a configured certificate) applies.
var kestrelEndpoints = Heimdall.Backend.Api.Configuration.KestrelBindings.Resolve(builder.Configuration, builder.Environment.IsDevelopment());
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.ConfigureEndpointDefaults(listenOptions =>
        listenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2);
    foreach (var endpoint in kestrelEndpoints)
    {
        serverOptions.ListenAnyIP(endpoint.Port, listenOptions =>
        {
            if (endpoint.Https) listenOptions.UseHttps();
            listenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2;
        });
    }
});

if (builder.Environment.IsDevelopment())
{
    // dotnet watch restarts the backend on every save and waits for the old instance to exit (justfile):
    // lingering connections must not hold that for the default 30 s.
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
}

// Ensure Environment Variables are included in configuration
builder.Configuration.AddEnvironmentVariables();

// Rotating file log (Logging:File) and runtime log levels (api/v1/admin/logging). Added after the
// environment variables so that runtime overrides take precedence over them.
Heimdall.Backend.Api.Logging.HeimdallLoggingExtensions.AddHeimdallLogging(builder);

// Strongly-typed Backend Feature Flags
var featureFlags = builder.Configuration.ToBackendFeatureFlags(builder.Environment.EnvironmentName);
builder.Services.AddSingleton(featureFlags);

// Platform modules (ticketing, inventory, telemetry): the same environment variables and precedence as the BFF
// (src/frontend/web/app/utils/moduleFlags.ts). Endpoints of a disabled module answer 503 (ModuleGateMiddleware).
builder.Services.AddSingleton(PlatformModuleFlags.FromProvider(key => builder.Configuration[key]));

// Browser origins allowed besides the backend's own: one list for CORS and the cross-site request guard.
var browserOrigins = BrowserOrigins.Resolve(builder.Configuration, featureFlags, builder.Environment);
builder.Services.AddSingleton(browserOrigins);

// --- 1. Database ---
if (!builder.Environment.IsEnvironment("Test"))
{
    var dataSourceBuilder = new Npgsql.NpgsqlDataSourceBuilder(connectionString);
    dataSourceBuilder.EnableDynamicJson();

    if (!connectionString.Contains("Maximum Pool Size", StringComparison.OrdinalIgnoreCase))
    {
        dataSourceBuilder.ConnectionStringBuilder.MaxPoolSize = 250;
    }

    dataSource = dataSourceBuilder.Build();

    // Register DbContext and DbContextFactory
    builder.Services.AddDbContext<AppDbContext>(options =>
    {
        options.UseNpgsql(dataSource!).UseSnakeCaseNamingConvention();
    });
    builder.Services.AddDbContextFactory<AppDbContext>(options =>
    {
        options.UseNpgsql(dataSource!).UseSnakeCaseNamingConvention();
    }, ServiceLifetime.Scoped);
}

// --- 2. Repositories & Services & Caching ---
builder.Services.AddMemoryCache();

var redisPassword = builder.Configuration["REDIS_PASSWORD"] ?? "heimdall_redis_dev_secret";
var redisConnectionStr = builder.Configuration["REDIS_CONNECTION_STRING"]
    ?? builder.Configuration.GetConnectionString("Redis")
    ?? $"localhost:6379,password={redisPassword},abortConnect=false,connectTimeout=2000";

builder.Services.AddStackExchangeRedisCache(options =>
{
    options.Configuration = redisConnectionStr;
    options.InstanceName = "heimdall:";
});

builder.Services.AddSingleton<ICacheService, CacheService>();
builder.Services.AddScoped<IStationRepository, StationRepository>();
builder.Services.AddScoped<IControllerRepository, ControllerRepository>();
builder.Services.AddScoped<IAssetRepository, AssetRepository>();
builder.Services.AddScoped<IMaintenanceTicketRepository, MaintenanceTicketRepository>();
builder.Services.AddScoped<IMachineGroupRepository, MachineGroupRepository>();
builder.Services.AddScoped<ITechnicianRepository, TechnicianRepository>();
builder.Services.AddScoped<ICopiaIntegrationService, CopiaIntegrationService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IReportExportService, ReportExportService>();
builder.Services.AddScoped<IPredictiveMaintenanceService, PredictiveMaintenanceService>();
builder.Services.AddScoped<IComponentInventoryBridge, ComponentInventoryBridge>();
builder.Services.AddScoped<IAssetTemplateNumbering, AssetTemplateNumbering>();
builder.Services.AddScoped<IInventoryStockService, InventoryStockService>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Inventory.IMachineImportService, Heimdall.Backend.Api.Services.Inventory.MachineImportService>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Inventory.IInventoryRegistryService, Heimdall.Backend.Api.Services.Inventory.InventoryRegistryService>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Tickets.ITicketListService, Heimdall.Backend.Api.Services.Tickets.TicketListService>();
builder.Services.AddScoped<IDelegationRecipeService, DelegationRecipeService>();
builder.Services.AddScoped<IMachineRaisedTicketService, MachineRaisedTicketService>();
// Closing-note structurer (free text to the four fields): none is configured, so the null one answers "unavailable".
// A real converter replaces this registration (docs/architecture/SYSTEM_ARCHITECTURE.md, "Ticket closing notes").
builder.Services.AddSingleton<Heimdall.Infrastructure.Services.ClosingNotes.IClosingNoteStructurer, Heimdall.Infrastructure.Services.ClosingNotes.NullClosingNoteStructurer>();
// Task tracker integration: ticket <-> task links, the closure gate's status sync, the native board, Jira, generic trackers.
Heimdall.Backend.Api.Services.TaskTracking.TaskTrackerHttp.AddTaskTrackerHttpClient(builder.Services);
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.ITaskTrackerProvider, Heimdall.Backend.Api.Services.TaskTracking.HeimdallTaskBoardProvider>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.ITaskTrackerProvider, Heimdall.Backend.Api.Services.TaskTracking.JiraTaskTrackerProvider>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.ITaskTrackerProvider, Heimdall.Backend.Api.Services.TaskTracking.GenericTaskTrackerProvider>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.TicketTaskLinkService>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.TaskBoardService>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TaskTracking.TaskBoardOverviewService>();
// The Lua `tasks` API (DbPlantDataProvider) runs through the same task board service as the REST API.
builder.Services.AddScoped<Heimdall.Shared.Lua.Bridge.ILuaTaskBoard, Heimdall.Backend.Api.Services.TaskTracking.LuaTaskBoardBridge>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.TaskTracking.TaskLinkStatusPoller>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.TaskTracking.TaskLinkStatusPoller>());
builder.Services.AddScoped<IGenericTemplateService, GenericTemplateService>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Files.IFileStorageService, Heimdall.Backend.Api.Services.Files.FileStorageService>();
// Safety net for stored files whose owner is gone (owner deletes clean up directly).
builder.Services.AddHostedService<Heimdall.Backend.Api.Services.Files.StoredFileOrphanSweeper>();
// Scoped: the DbContext factory is registered scoped. The singleton PluginService resolves it per call.
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Pki.PkiService>(sp =>
    new Heimdall.Backend.Api.Services.Pki.PkiService(
        sp.GetRequiredService<IDbContextFactory<Heimdall.Shared.Data.AppDbContext>>(),
        sp.GetRequiredService<ILogger<Heimdall.Backend.Api.Services.Pki.PkiService>>(),
        sp.GetRequiredService<IConfiguration>()));
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Pki.ITrustBundleDistributor, Heimdall.Backend.Api.Services.Pki.TrustBundleDistributor>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.Pki.CertificateRevocationService>(sp =>
    new Heimdall.Backend.Api.Services.Pki.CertificateRevocationService(
        sp.GetRequiredService<IDbContextFactory<Heimdall.Shared.Data.AppDbContext>>(),
        sp.GetRequiredService<ILogger<Heimdall.Backend.Api.Services.Pki.CertificateRevocationService>>(),
        sp.GetService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()));
// One signing key for every command an agent verifies (HEIMDALL_MASTER_PRIVATE_KEY; a temporary key
// only in Development / Test, otherwise queuing a command answers 503).
builder.Services.AddSingleton<Heimdall.Infrastructure.Security.ICommandSigner>(sp =>
    Heimdall.Infrastructure.Security.CommandSigner.FromEnvironment(
        Heimdall.Infrastructure.Security.CommandSigner.AllowsTemporaryKey(builder.Environment.EnvironmentName),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("CommandSigner")));
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.Plugins.IPluginService>(sp =>
    new Heimdall.Backend.Api.Services.Plugins.PluginService(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<ILogger<Heimdall.Backend.Api.Services.Plugins.PluginService>>(),
        sp.GetRequiredService<Heimdall.Infrastructure.Security.ICommandSigner>(),
        httpContextAccessor: sp.GetRequiredService<IHttpContextAccessor>()));
// Lua runs execute as the script's last editor: the scope's LuaRunAccess carries that user's rights, the script's
// grants and a schedule's targets into the sandbox's data provider.
builder.Services.AddScoped<Heimdall.Infrastructure.Services.LuaAccess.LuaRunAccess>();
builder.Services.AddScoped<Heimdall.Backend.Api.Services.LuaAccess.ILuaRunAccessResolver>(sp =>
    new Heimdall.Backend.Api.Services.LuaAccess.LuaRunAccessResolver(sp.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>()));
builder.Services.AddScoped<Heimdall.Backend.Api.Services.LuaAccess.LuaAccessRequestService>(sp =>
    new Heimdall.Backend.Api.Services.LuaAccess.LuaAccessRequestService(
        sp.GetRequiredService<Heimdall.Shared.Data.AppDbContext>(),
        sp.GetRequiredService<Heimdall.Backend.Api.Services.LuaAccess.ILuaRunAccessResolver>(),
        sp.GetRequiredService<ILogger<Heimdall.Backend.Api.Services.LuaAccess.LuaAccessRequestService>>(),
        sp.GetService<Microsoft.AspNetCore.SignalR.IHubContext<Heimdall.Backend.Api.Hubs.MaintenanceHub, Heimdall.Backend.Api.Hubs.IMaintenanceClient>>(),
        automation: sp.GetService<ILuaAutomationService>() as LuaAutomationService));
// Premade (seeded) scripts without a run-as user run as the built-in system user: assigned once per start.
builder.Services.AddHostedService<Heimdall.Backend.Api.Services.LuaAccess.LuaPremadeScriptBackfill>();
// Ticket status changes and escalations are announced the same way from REST and from Lua (DbPlantDataProvider).
builder.Services.AddSingleton<Heimdall.Infrastructure.Services.ITicketChangeNotifier, Heimdall.Backend.Api.Services.Tickets.TicketChangeBroadcaster>();
builder.Services.AddScoped<Heimdall.Shared.Lua.Bridge.ILuaPlantDataProvider, Heimdall.Infrastructure.Services.DbPlantDataProvider>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.ILuaAutomationService>(sp =>
    new Heimdall.Backend.Api.Services.LuaAutomationService(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<ILogger<Heimdall.Backend.Api.Services.LuaAutomationService>>(),
        httpContextAccessor: sp.GetRequiredService<IHttpContextAccessor>()));
// Scheduled Lua scripts: the hosted runner claims due schedules with an optimistic-concurrency lease (safe with
// several backend instances) and runs them through the same sandbox, in the script owner's scope.
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.ILuaScriptOwnerRunner>(sp =>
    (Heimdall.Backend.Api.Services.LuaAutomationService)sp.GetRequiredService<Heimdall.Backend.Api.Services.ILuaAutomationService>());
builder.Services.Configure<Heimdall.Backend.Api.Services.LuaScheduling.LuaScheduleOptions>(
    builder.Configuration.GetSection(Heimdall.Backend.Api.Services.LuaScheduling.LuaScheduleOptions.SectionName));
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.LuaScheduling.LuaScheduleRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.LuaScheduling.LuaScheduleRunner>());
builder.Services.AddScoped<Heimdall.Backend.Api.Services.LuaScheduling.LuaScheduleService>();
// Ticket escalation matrix: the service (matrix versions, manual escalation, read models) and the hosted runner that
// raises open tickets to the levels their matrix row has reached (lease-based: one instance per round).
builder.Services.AddScoped<Heimdall.Infrastructure.Services.Escalations.TicketEscalationService>(sp =>
    new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(sp.GetRequiredService<Heimdall.Shared.Data.AppDbContext>()));
builder.Services.Configure<Heimdall.Backend.Api.Services.Escalations.TicketEscalationRunnerOptions>(
    builder.Configuration.GetSection(Heimdall.Backend.Api.Services.Escalations.TicketEscalationRunnerOptions.SectionName));
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.Escalations.TicketEscalationRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.Escalations.TicketEscalationRunner>());

// --- 3. Authentication & Authorization ---
builder.Services.AddScoped<Heimdall.Infrastructure.Security.IAutomationApiKeyService, Heimdall.Infrastructure.Security.AutomationApiKeyService>();
builder.Services.AddAuthentication("BetterAuth")
    .AddScheme<BetterAuthOptions, BetterAuthHandler>("BetterAuth", options => { })
    // Outside IT automation keys (automation_api_keys); only endpoints naming the scheme accept them.
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AutomationApiKeyHandler>(AutomationApiKeyDefaults.Scheme, options => { });

builder.Services.AddScoped<Microsoft.AspNetCore.Authentication.IClaimsTransformation, DynamicSecurityGroupClaimsTransformer>();

builder.Services.AddAuthorization(options =>
{
    // Deny by default: an endpoint without [Authorize] / [AllowAnonymous] (a new controller or action
    // that forgot its attribute) needs an authenticated caller instead of being public.
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    // System administration: the god user (system_admin) and Heimdall platform administrators (heimdall_admin,
    // legacy admin). Users / roles / sessions, auth and delegation settings, PKI and trust store, system
    // settings, automation API keys, security group mappings, logging and ingestion administration.
    options.AddPolicy(AuthorizationPolicies.SystemAdministration, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin));

    // Plant data of every organisation (not tenant-scoped): platform administrators and the plant director.
    // The plant director reads and writes plant data everywhere but holds no system administration.
    options.AddPolicy(AuthorizationPolicies.PlantWideAccess, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector));

    // IT Infrastructure operations (AD, Entra, PKI, OU approvals)
    options.AddPolicy(AuthorizationPolicies.ItAdministration, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.ItAdmin, HeimdallRoles.ItSiteAdmin));

    // Engineering administration (platform-managed machine groups, Lua scripts and schedules)
    options.AddPolicy(AuthorizationPolicies.EngineeringAdministration, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager));

    // Functional endpoint configurations
    options.AddPolicy(AuthorizationPolicies.EndpointConfigManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager, HeimdallRoles.GroupLeader, HeimdallRoles.LeadEngineer, HeimdallRoles.Engineer, HeimdallRoles.ControlsEngineer));

    // Agent plugins (register / countersign, push, delete): EndpointConfigManagement without the plant director.
    options.AddPolicy(AuthorizationPolicies.PluginManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager, HeimdallRoles.GroupLeader, HeimdallRoles.LeadEngineer, HeimdallRoles.Engineer, HeimdallRoles.ControlsEngineer));

    // Remote execution & OT commands
    options.AddPolicy(AuthorizationPolicies.RemoteExecution, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager, HeimdallRoles.GroupLeader, HeimdallRoles.LeadEngineer, HeimdallRoles.Engineer));

    // Maintenance operations
    options.AddPolicy(AuthorizationPolicies.MaintenanceOperations, policy =>
        policy.RequireRole(
            HeimdallRoles.SystemAdmin,
            HeimdallRoles.HeimdallAdmin,
            HeimdallRoles.Admin,
            HeimdallRoles.PlantDirector,
            HeimdallRoles.EngineeringAdmin,
            HeimdallRoles.PlantEngineeringManager,
            HeimdallRoles.SeniorEngineeringManager,
            HeimdallRoles.GroupLeader,
            HeimdallRoles.ShiftLeader,
            HeimdallRoles.LeadEngineer,
            HeimdallRoles.ControlsEngineer,
            HeimdallRoles.Engineer,
            HeimdallRoles.Technician,
            HeimdallRoles.OperativePlanner,
            HeimdallRoles.Operator,
            HeimdallRoles.Manager,
            HeimdallRoles.User));

    // Operative line stop requests and scheduling approvals
    options.AddPolicy("LineStopRequest", policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.PlantDirector, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.OperativePlanner, HeimdallRoles.GroupLeader));

    // Functional settings management
    options.AddPolicy(AuthorizationPolicies.FunctionalSettingsManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager));

    // Delegation management
    options.AddPolicy(AuthorizationPolicies.DelegationManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.GroupLeader, HeimdallRoles.LeadEngineer));

    // Skills qualification management
    options.AddPolicy(AuthorizationPolicies.SkillsManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.GroupLeader));

    // Machine component lifecycle & part assignment
    options.AddPolicy(AuthorizationPolicies.ComponentManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.LeadEngineer, HeimdallRoles.ControlsEngineer, HeimdallRoles.Engineer, HeimdallRoles.Technician));

    // Ticket escalation matrix: maintenance / engineering management and administrators edit it.
    options.AddPolicy(AuthorizationPolicies.EscalationMatrixManagement, policy =>
        policy.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager, HeimdallRoles.Manager));

    // Organization management (create; rename, members, invitations of the caller's own
    // organizations; Heimdall admins: every organization). Heimdall admins and middle managers and up
    // by role (OrganizationManagementRules.Roles), anyone else through the explicit per-user grant.
    options.AddPolicy(AuthorizationPolicies.OrganizationManagement, policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.HasClaim(HeimdallClaimTypes.Permission, HeimdallPermissions.OrganizationsManage) ||
            OrganizationManagementRules.Roles.Any(ctx.User.IsInRole)));

    // Outside IT automation: an automation API key holding the scope (no session principal qualifies).
    AddAutomationScopePolicy(options, AuthorizationPolicies.AutomationSecurityGroupsRead, AutomationApiScopes.SecurityGroupsRead);
    AddAutomationScopePolicy(options, AuthorizationPolicies.AutomationSecurityGroupsWrite, AutomationApiScopes.SecurityGroupsWrite);
    AddAutomationScopePolicy(options, AuthorizationPolicies.AutomationSecurityGroupsEvaluate, AutomationApiScopes.SecurityGroupsEvaluate);

    static void AddAutomationScopePolicy(Microsoft.AspNetCore.Authorization.AuthorizationOptions options, string policyName, string scope) =>
        options.AddPolicy(policyName, policy => policy
            .AddAuthenticationSchemes(AutomationApiKeyDefaults.Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(AutomationApiKeyDefaults.ScopeClaimType, scope));
});

// --- 4. Controllers & SignalR & Swagger & CORS & RateLimiting ---
// Per-caller limits on the anonymous, credential and report endpoints, and per-reporter limits on ingestion
// (section RateLimiting; see Security/RateLimiting).
builder.Services.AddHeimdallRateLimiting(builder.Configuration);

builder.Services.AddCors(options =>
{
    options.AddPolicy("HeimdallCorsPolicy", policy =>
    {
        // Dev builds with dev features (and Test): the local dev servers' origins (Nuxt, Vite, Swagger UI);
        // otherwise ALLOWED_ORIGINS (BrowserOrigins). With credentials: the web app calls with the session cookie.
        if (browserOrigins.Origins.Count > 0)
        {
            policy.WithOrigins(browserOrigins.Origins.ToArray())
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
    });
});

builder.Services.AddControllers(options =>
    {
        options.Filters.Add<Heimdall.Backend.Api.Security.TenantWriteDeniedExceptionFilter>();
        options.Filters.Add<Heimdall.Backend.Api.Security.ConcurrencyConflictExceptionFilter>();
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });

// --- MQTT Telemetry Ingestion & Embedded Broker Subsystem ---
builder.Services.Configure<MqttOptions>(builder.Configuration.GetSection(MqttOptions.SectionName));
// Device certificates on the broker's TLS listener and the devices pinned to them (security review r10 C-1).
builder.Services.AddSingleton<IMqttDeviceAuthenticator, MqttDeviceAuthenticator>();
builder.Services.AddSingleton<IMqttDeviceCertificateRenewal, MqttDeviceCertificateRenewalService>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Security.DeviceRequestVerifier>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Security.AgentRequestAuthenticator>();
builder.Services.AddSingleton<IMqttBrokerService, MqttBrokerService>();
builder.Services.AddScoped<ITelemetryIngestionService, TelemetryIngestionService>();
// Bounds the client PCs created automatically for unknown devices (rate and unassigned count).
builder.Services.AddSingleton(sp => new Heimdall.Backend.Api.Services.Telemetry.UnassignedClientPcGate(
    builder.Configuration.GetSection(Heimdall.Backend.Api.Services.Telemetry.DeviceAutoRegistrationOptions.SectionName)
        .Get<Heimdall.Backend.Api.Services.Telemetry.DeviceAutoRegistrationOptions>() ?? new Heimdall.Backend.Api.Services.Telemetry.DeviceAutoRegistrationOptions(),
    sp.GetRequiredService<ILogger<Heimdall.Backend.Api.Services.Telemetry.UnassignedClientPcGate>>()));

// Alert rules: evaluated on ingestion (metric thresholds) and by a 30 s sweep (staleness, open tickets).
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.Alerts.IAlertRuleCache, Heimdall.Backend.Api.Services.Alerts.AlertRuleCache>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.Alerts.IAlertDispatcher, Heimdall.Backend.Api.Services.Alerts.AlertDispatcher>();
builder.Services.AddSingleton<IStationTelemetrySink, Heimdall.Backend.Api.Services.Alerts.AlertEvaluator>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.Alerts.AlertSweepService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.Alerts.AlertSweepService>());

// Station freshness shared across instances (changed stations published every 5 s).
builder.Services.AddSingleton<SharedStationFreshness>();
builder.Services.AddSingleton<IStationFreshnessView>(sp => sp.GetRequiredService<SharedStationFreshness>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SharedStationFreshness>());
// PLC sources that stopped reporting: their station fields become no data (Telemetry:Station:SourceStale*), swept every 5 s.
builder.Services.AddHostedService<StationSourceExpiryService>();

// Station telemetry history: per-minute aggregates in PostgreSQL (Telemetry:HistoryRetentionDays), the trend source.
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.TelemetryHistory.TelemetryHistoryRecorder>();
builder.Services.AddSingleton<IStationTelemetrySink>(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.TelemetryHistory.TelemetryHistoryRecorder>());
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.TelemetryHistory.IPendingTelemetryHistory>(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.TelemetryHistory.TelemetryHistoryRecorder>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.TelemetryHistory.TelemetryHistoryRecorder>());
builder.Services.AddScoped<Heimdall.Backend.Api.Services.TelemetryHistory.ITelemetryHistoryReader, Heimdall.Backend.Api.Services.TelemetryHistory.TelemetryHistoryReader>();
// Client PC resource history: per-minute CPU / memory / free disk from agent system info (ClientPc:MetricHistoryRetentionDays).
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.ClientPcMetrics.ClientPcMetricsRecorder>();
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.ClientPcMetrics.IClientPcMetricsSink>(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.ClientPcMetrics.ClientPcMetricsRecorder>());
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.ClientPcMetrics.IPendingClientPcMetrics>(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.ClientPcMetrics.ClientPcMetricsRecorder>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.ClientPcMetrics.ClientPcMetricsRecorder>());
// Retention of agent commands, agent events and audit rows (AgentCommands:, AgentEvents:, Audit:RetentionDays), hourly.
builder.Services.AddSingleton<Heimdall.Backend.Api.Services.Retention.RetentionSweeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Heimdall.Backend.Api.Services.Retention.RetentionSweeper>());
builder.Services.AddSingleton<MqttIngestionHostedService>();
builder.Services.AddSingleton<IMqttIngestionService>(sp => sp.GetRequiredService<MqttIngestionHostedService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttIngestionHostedService>());

// Hub connections are closed when their session ends or changes (security review r10 C-4).
builder.Services.AddSingleton<Heimdall.Backend.Api.Hubs.HubSessionRegistry>();
builder.Services.AddHostedService<Heimdall.Backend.Api.Hubs.HubSessionRevalidator>();
builder.Services.AddSignalR()
    .AddJsonProtocol(options =>
    {
        // Same cycle handling as the MVC serializer above. Ticket broadcasts carry EF entities whose
        // navigations loop (Machine → LineGroup → Parent → Children), and a payload that cannot be
        // serialized makes SignalR abort every connection it was sent to.
        options.PayloadSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Heimdall API",
        Version = "v1",
        Description = "Industrial PC and Fleet Monitoring Backend API"
    });

    // HTTP bearer scheme: paste the bare Better-Auth session token, Swagger UI adds the "Bearer " prefix
    // the backend's auth handler expects.
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Better-Auth session token (without the 'Bearer ' prefix). In Development (dev builds only) an unauthenticated request runs as the dev administrator.",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "Better-Auth session token"
    });

    // The reference must be bound to the document, otherwise it serializes as an empty requirement
    // and the token entered under "Authorize" is never sent.
    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecuritySchemeReference("Bearer", document),
            new List<string>()
        }
    });
});

var app = builder.Build();
Heimdall.Backend.Api.Security.StartupSecurityPosture.EnsureEnvironmentMatchesBuild(app.Environment, HeimdallBuild.DevFeatures);
Heimdall.Backend.Api.Security.StartupSecurityPosture.EnsureNoPublishedSecrets(app.Configuration, app.Environment);

Heimdall.Backend.Api.Security.StartupSecurityPosture.Log(app);

app.UseCors("HeimdallCorsPolicy");

#if HEIMDALL_DEV
// Dev builds only (HEIMDALL_DEV): developer exception page and Swagger UI, when dev features are on at run time.
if (featureFlags.EnableDevFeatures)
{
    app.UseDeveloperExceptionPage();

    // Enable middleware to serve generated Swagger as a JSON endpoint.
    app.UseSwagger();

    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Heimdall API V1");
        c.RoutePrefix = "swagger";
    });

    // Swagger route redirects
    app.MapGet("/", () => Results.Redirect("/swagger")).AllowAnonymous();
    app.MapGet("/api-docs", () => Results.Redirect("/swagger")).AllowAnonymous();
    app.MapGet("/api-docs/{**catchall}", () => Results.Redirect("/swagger")).AllowAnonymous();
}
else
#endif
{
    app.UseExceptionHandler("/error");
    app.UseHsts();
}

// Endpoints of a disabled platform module answer 503 to every caller, before authentication (as the BFF does).
app.UseMiddleware<ModuleGateMiddleware>();

// An agent call signed with its device key (DeviceRequestSignature) is verified over the exact body bytes after model
// binding has read them: buffer such bodies so the verifier can read them again.
app.Use((context, next) =>
{
    if (Heimdall.Backend.Api.Security.DeviceRequestVerifier.IsSigned(context.Request)) context.Request.EnableBuffering();
    return next(context);
});

app.UseAuthentication();
// CSRF / cross-site WebSocket hijacking: cookie (and dev administrator) requests must come from an allowed origin.
// After authentication (it must know whether the dev administrator applies), before authorization.
app.UseMiddleware<CrossSiteRequestGuard>();
// After authentication (limits are per signed-in user where there is one), before authorization.
app.UseRateLimiter();
app.UseAuthorization();
// Activates the EF Core multi-tenant query filters (AppDbContext.CurrentOrganizationId) per request.
app.UseMiddleware<Heimdall.Backend.Api.Security.TenantScopeMiddleware>();

app.UseWebSockets();

app.MapControllers();
app.MapHub<MaintenanceHub>("/hubs/maintenance").RequireCors("HeimdallCorsPolicy");

if (!featureFlags.EnableDevFeatures)
{
    app.MapGet("/error", () => Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "An unexpected error occurred.")).AllowAnonymous();
}

if (app.Environment.IsDevelopment())
{
    // A restart can find the previous instance still releasing 5099/5001/1883 (DevelopmentPortWait).
    DevelopmentPortWait.WaitForFreePorts(DevelopmentPortWait.BackendPorts(app.Configuration), TimeSpan.FromSeconds(10), app.Logger);
}

app.Run();

namespace Heimdall.Backend.Api
{
    public partial class Program { }
}
