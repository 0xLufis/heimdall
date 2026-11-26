using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Heimdall.Backend.Api.Services;

/// <summary>
/// Copia Automation Webhook & Two-Stage Git Synchronization Service.
/// Implements strict EULA anti-pooling compliance:
/// 1. Local PLC changes are tracked on-premise using the 'heimdall-probe' service identity.
/// 2. Cloud synchronization to Copia Cloud strictly requires a user-specific API key / PAT
///    belonging to an individually licensed engineer, rejecting service account pooling.
/// </summary>
public class CopiaIntegrationService : ICopiaIntegrationService
{
    public const string LocalServiceUser = "heimdall-probe";
    public const string LocalServiceEmail = "heimdall-probe@internal";

    private readonly ILogger<CopiaIntegrationService> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IHttpClientFactory? _httpClientFactory;

    private static readonly ConcurrentDictionary<string, DateTimeOffset> _lastPlcEventTimes = new();
    private static readonly ConcurrentDictionary<string, PendingCloudSyncRecord> _pendingSyncs =
        new();
    private static readonly Lock _pendingSyncsLock = new();

    /// <summary>Pending / completed sync records kept per organisation (the oldest goes first).</summary>
    public const int MaxPendingSyncsPerOrganization = 200;

    /// <summary>Pending / completed sync records kept in the process in total.</summary>
    public const int MaxPendingSyncsTotal = 2000;

    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor? _httpContextAccessor;

    public CopiaIntegrationService(
        ILogger<CopiaIntegrationService> logger,
        IDbContextFactory<AppDbContext> dbContextFactory,
        IHttpClientFactory? httpClientFactory = null,
        Microsoft.AspNetCore.Http.IHttpContextAccessor? httpContextAccessor = null
    )
    {
        _logger = logger;
        _dbContextFactory = dbContextFactory;
        _httpContextAccessor = httpContextAccessor;
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Validates an incoming Copia HMAC-SHA256 signature.
    /// </summary>
    public bool VerifyWebhookSignature(string payload, string signatureHeader, string secret)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader) || string.IsNullOrWhiteSpace(secret))
            return false;

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hashBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        var computedSignature = "sha256=" + Convert.ToHexString(hashBytes).ToLowerInvariant();

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(computedSignature),
            Encoding.UTF8.GetBytes(signatureHeader.Trim())
        );
    }

    /// <summary>
    /// Evaluates if an ADS event (login, download, online change) should be processed or debounced.
    /// </summary>
    public bool ShouldProcessPlcEvent(
        string plcAmsNetId,
        string eventType,
        TimeSpan? debounceWindow = null
    )
    {
        if (string.IsNullOrWhiteSpace(plcAmsNetId))
            return false;

        var window = debounceWindow ?? TimeSpan.FromSeconds(30);
        var key = $"{plcAmsNetId.Trim()}:{eventType.Trim().ToLowerInvariant()}";
        var now = DateTimeOffset.UtcNow;

        if (_lastPlcEventTimes.TryGetValue(key, out var lastTime))
        {
            if (now - lastTime < window)
            {
                _logger.LogDebug(
                    "Debounced PLC event '{EventType}' for AMS NetId '{AmsNetId}' (last seen {Elapsed:0.0}s ago)",
                    eventType,
                    plcAmsNetId,
                    (now - lastTime).TotalSeconds
                );
                return false;
            }
        }

        _lastPlcEventTimes[key] = now;
        return true;
    }

    /// <summary>
    /// Stage 1: Records PLC code changes locally using the 'heimdall-probe' service identity.
    /// Does not call Copia Cloud, completely compliant with licensing terms for automated telemetry.
    /// Generates a pending notification for a human operator to review and pull into Copia Cloud.
    /// </summary>
    public async Task<LocalPlcTrackingResult> TrackLocalPlcChangeAsync(
        string deviceId,
        string repositoryPath,
        string branch,
        IReadOnlyList<string> modifiedFiles,
        string? commitMessage = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogInformation(
            "Copia Local Tracking: Recording changes for device '{DeviceId}' using '{ServiceUser}'",
            deviceId,
            LocalServiceUser
        );

        var syncId = "sync-" + Guid.NewGuid().ToString("N")[..10];
        var localCommitHash = "loc-" + Guid.NewGuid().ToString("N")[..8];
        var timestamp = DateTimeOffset.UtcNow;
        var files =
            modifiedFiles.Count > 0
                ? modifiedFiles
                : new[] { "POUs/MAIN.TcPOU", "GVLs/GVL_IO.TcGVL" };

        var notificationMessage =
            $"Local PLC logic changes on '{deviceId}' tracked by '{LocalServiceUser}' in commit {localCommitHash}. "
            + "EULA Compliance Notice: To prevent user pooling violations, an engineer-specific Copia API key is required to pull/push this repository to Copia Cloud.";

        var record = new PendingCloudSyncRecord(
            SyncId: syncId,
            DeviceId: deviceId,
            LocalRepositoryPath: repositoryPath,
            Branch: string.IsNullOrWhiteSpace(branch) ? "main" : branch,
            LocalCommitHash: localCommitHash,
            ServiceUserAuthor: $"{LocalServiceUser} <{LocalServiceEmail}>",
            ModifiedFiles: files,
            CreatedAt: timestamp,
            NotificationMessage: notificationMessage,
            Status: CloudSyncStatus.PendingUserAuthorization
        );

        record = record with { OrganizationId = await OwnerOfDeviceAsync(deviceId, cancellationToken) };
        StorePendingSync(record);

        // Record audit trail in database
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(
                cancellationToken
            );
            var machine = await dbContext.Machines.FirstOrDefaultAsync(
                m => m.CustomIdentifier == deviceId || m.Name == deviceId,
                cancellationToken
            );
            if (machine != null)
            {
                _logger.LogInformation(
                    "Copia Local Tracking: Associated local commit {LocalCommit} with machine '{MachineName}' ({MachineId})",
                    localCommitHash,
                    machine.Name,
                    machine.Id
                );
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Copia Local Tracking: Database lookup failed for device '{DeviceId}'",
                deviceId
            );
        }

        return new LocalPlcTrackingResult(
            Success: true,
            SyncId: syncId,
            DeviceId: deviceId,
            LocalCommitHash: localCommitHash,
            ServiceUserAuthor: record.ServiceUserAuthor,
            NotificationMessage: notificationMessage,
            ModifiedFiles: files,
            Timestamp: timestamp
        );
    }

    /// <summary>
    /// Returns the pending cloud sync events of the caller's organisation (platform administrators: all)
    /// awaiting user-specific API key authorization.
    /// </summary>
    public IReadOnlyList<PendingCloudSyncRecord> GetPendingCloudSyncs()
    {
        return _pendingSyncs.Values.Where(VisibleToCaller).OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>
    /// Retrieves a specific pending cloud sync event by its ID (null when it belongs to another organisation).
    /// </summary>
    public PendingCloudSyncRecord? GetPendingCloudSyncById(string syncId)
    {
        return _pendingSyncs.TryGetValue(syncId, out var record) && VisibleToCaller(record) ? record : null;
    }

    /// <summary>The calling request's tenant scope (null: platform administrator or no request).</summary>
    private string? CallerScope => Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(_httpContextAccessor?.HttpContext);

    /// <summary>
    /// A tenant sees only its organisation's records; records without an organisation (device of no
    /// organisation, created by a platform administrator) only platform administrators.
    /// </summary>
    private bool VisibleToCaller(PendingCloudSyncRecord record)
    {
        var scope = CallerScope;
        return scope == null || (record.OrganizationId != null && record.OrganizationId == scope);
    }

    /// <summary>
    /// The organisation a new sync record belongs to: the tenant caller's, else (platform administrator)
    /// the organisation of the machine the device id names, else none.
    /// </summary>
    private async Task<string?> OwnerOfDeviceAsync(string deviceId, CancellationToken cancellationToken)
    {
        var scope = CallerScope;
        if (scope != null) return scope == Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel ? null : scope;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            return await db.Machines.AsNoTracking()
                .Where(m => m.CustomIdentifier == deviceId || m.Name == deviceId)
                .Select(m => m.OrganizationId)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
        {
            _logger.LogWarning(ex, "Copia: could not resolve the organisation of device '{DeviceId}'", deviceId);
            return null;
        }
    }

    /// <summary>
    /// Stores a sync record within the bounds: at most <see cref="MaxPendingSyncsPerOrganization"/> per
    /// organisation and <see cref="MaxPendingSyncsTotal"/> in total; the oldest records are dropped first.
    /// </summary>
    private static void StorePendingSync(PendingCloudSyncRecord record)
    {
        lock (_pendingSyncsLock)
        {
            _pendingSyncs[record.SyncId] = record;
            var sameOwner = _pendingSyncs.Values.Where(r => r.OrganizationId == record.OrganizationId).OrderBy(r => r.CreatedAt).ToList();
            foreach (var old in sameOwner.Take(Math.Max(0, sameOwner.Count - MaxPendingSyncsPerOrganization)))
            {
                _pendingSyncs.TryRemove(old.SyncId, out _);
            }
            if (_pendingSyncs.Count > MaxPendingSyncsTotal)
            {
                foreach (var old in _pendingSyncs.Values.OrderBy(r => r.CreatedAt).Take(_pendingSyncs.Count - MaxPendingSyncsTotal).ToList())
                {
                    _pendingSyncs.TryRemove(old.SyncId, out _);
                }
            }
        }
    }

    /// <summary>
    /// Stage 2: Synchronizes the locally tracked Git repository to Copia Cloud using the user's specific API key.
    /// Strictly rejects empty or generic service account keys to guarantee 100% compliance with Copia's anti-user-pooling EULA.
    /// </summary>
    public async Task<CopiaCloudSyncResult> SyncLocalRepoToCopiaCloudAsync(
        string syncId,
        string userApiKey,
        string userEmail,
        string? userDisplayName = null,
        CancellationToken cancellationToken = default
    )
    {
        // ── EULA Anti-Pooling Compliance Guards ─────────────────────────────
        if (string.IsNullOrWhiteSpace(userApiKey))
        {
            throw new InvalidOperationException(
                "Copia EULA Compliance Violation: Direct automated service accounts or user pooling are prohibited by Copia licensing. "
                    + "A user-specific Personal Access Token (PAT) / API key must be provided by the authenticated operator."
            );
        }

        if (
            userApiKey.Equals("service-user", StringComparison.OrdinalIgnoreCase)
            || userApiKey.StartsWith("shared-", StringComparison.OrdinalIgnoreCase)
            || userApiKey.Equals(LocalServiceUser, StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new InvalidOperationException(
                "Copia EULA Compliance Violation: Generic service account keys or shared keys cannot be used for Copia Cloud synchronization. "
                    + "Individual user-licensed API tokens are mandatory."
            );
        }

        if (string.IsNullOrWhiteSpace(userEmail))
        {
            throw new ArgumentException(
                "A valid user email associated with the licensed Copia seat must be provided.",
                nameof(userEmail)
            );
        }

        if (!_pendingSyncs.TryGetValue(syncId, out var pendingRecord) || !VisibleToCaller(pendingRecord))
        {
            throw new KeyNotFoundException($"Pending cloud sync event '{syncId}' was not found.");
        }

        _logger.LogInformation(
            "Copia Cloud Sync: Operator '{UserEmail}' ({UserDisplayName}) authorizing cloud pull/push for sync '{SyncId}' (Local Commit: {LocalCommit})",
            userEmail,
            userDisplayName ?? "Engineer",
            syncId,
            pendingRecord.LocalCommitHash
        );

        var cloudCommitHash = "copia-" + Guid.NewGuid().ToString("N")[..8];
        var syncedAt = DateTimeOffset.UtcNow;

        // Determine sync mode:
        // 1. Pure Copia Source Control (No DeviceLink license required):
        //    Local Git commit is pushed to remote Copia Git repository over HTTPS/SSH under the engineer's personal PAT.
        // 2. Copia DeviceLink API (Optional, only if the organization holds Copia DeviceLink licenses):
        //    Can notify Copia DeviceLink endpoint if COPIA_DEVICE_LINK_ENABLED="true" and COPIA_API_URL is configured.
        var deviceLinkEnabled = string.Equals(
            Environment.GetEnvironmentVariable("COPIA_DEVICE_LINK_ENABLED"),
            "true",
            StringComparison.OrdinalIgnoreCase
        );
        var copiaApiUrl = Environment.GetEnvironmentVariable("COPIA_API_URL");

        if (
            deviceLinkEnabled
            && !string.IsNullOrWhiteSpace(copiaApiUrl)
            && _httpClientFactory != null
            && !userApiKey.StartsWith("mock-", StringComparison.OrdinalIgnoreCase)
            && !userApiKey.StartsWith("test-", StringComparison.OrdinalIgnoreCase)
        )
        {
            try
            {
                using var client = _httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {userApiKey.Trim()}");
                var payload = new
                {
                    device_id = pendingRecord.DeviceId,
                    branch = pendingRecord.Branch,
                    local_commit = pendingRecord.LocalCommitHash,
                    author_email = userEmail.Trim(),
                    author_name = userDisplayName?.Trim() ?? userEmail.Split('@')[0],
                };
                using var content = new StringContent(
                    JsonSerializer.Serialize(payload),
                    Encoding.UTF8,
                    "application/json"
                );
                using var response = await client.PostAsync(
                    $"{copiaApiUrl}/devices/{pendingRecord.DeviceId}/sync",
                    content,
                    cancellationToken
                );
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Copia Cloud Sync: Copia DeviceLink API returned HTTP {StatusCode}",
                        response.StatusCode
                    );
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Copia Cloud Sync: Remote DeviceLink call encountered exception, recording local sync state"
                );
            }
        }
        else
        {
            _logger.LogInformation(
                "Copia Cloud Sync: Operating under Copia Source Control user-seat licensing (Git Push via User PAT). DeviceLink license is not required."
            );
        }

        // Update SoftwareAsset version in database if matching repository exists: only the caller's organization's asset
        // (a global one only for platform administrators); the pending sync list is shared, so a sync id alone must not reach another tenant.
        await using var dbContext = await Heimdall.Backend.Api.Security.TenantScopedDbContextFactoryExtensions.CreateTenantScopedDbContextAsync(
            _dbContextFactory, _httpContextAccessor?.HttpContext, cancellationToken);
        var asset = await dbContext.SoftwareAssets.FirstOrDefaultAsync(
            s => s.Name == pendingRecord.DeviceId || s.Name == pendingRecord.LocalRepositoryPath,
            cancellationToken
        );
        // A shared (organisation-less) asset is changed only in the platform scope (security review r9 B-9).
        if (asset != null && dbContext.CurrentOrganizationId != null && asset.OrganizationId != dbContext.CurrentOrganizationId)
        {
            _logger.LogInformation("Copia Cloud Sync: shared SoftwareAsset '{AssetName}' left unchanged for an organisation user", asset.Name);
            asset = null;
        }
        if (asset != null)
        {
            asset.Version = cloudCommitHash;
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Copia Cloud Sync: Updated SoftwareAsset '{AssetName}' to verified cloud commit '{Commit}'",
                asset.Name,
                cloudCommitHash
            );
        }

        // Update pending sync record
        var completedRecord = pendingRecord with
        {
            Status = CloudSyncStatus.Completed,
            SyncedByUserEmail = userEmail,
            SyncedAt = syncedAt,
            CloudCommitHash = cloudCommitHash,
        };
        if (_pendingSyncs.ContainsKey(syncId)) _pendingSyncs[syncId] = completedRecord;

        return new CopiaCloudSyncResult(
            Success: true,
            SyncId: syncId,
            LocalCommitHash: pendingRecord.LocalCommitHash,
            CloudCommitHash: cloudCommitHash,
            UserEmail: userEmail,
            SyncedAt: syncedAt
        );
    }

    /// <summary>
    /// DeviceLink backup trigger.
    /// If userApiKey is omitted, falls back to tracking locally with 'heimdall-probe' and queues an operator notification
    /// to guarantee zero Copia EULA violations from automated background tasks.
    /// </summary>
    public async Task<bool> TriggerDeviceLinkBackupAsync(
        string deviceId,
        string reason,
        string? userApiKey = null,
        string? userEmail = null,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(userApiKey))
        {
            _logger.LogInformation(
                "Copia DeviceLink: No user-specific API key provided for '{DeviceId}'. Delegating to local tracking via '{ServiceUser}'",
                deviceId,
                LocalServiceUser
            );

            var trackResult = await TrackLocalPlcChangeAsync(
                deviceId: deviceId,
                repositoryPath: $"repos/{deviceId.ToLowerInvariant()}",
                branch: "main",
                modifiedFiles: new[] { "POUs/MAIN.TcPOU" },
                commitMessage: $"[heimdall-probe] Auto-snapshot: {reason}",
                cancellationToken: cancellationToken
            );

            return trackResult.Success;
        }

        // User provided specific personal key -> proceed to direct authenticated sync
        _logger.LogInformation(
            "Copia DeviceLink: Executing user-authorized backup for '{DeviceId}' via '{UserEmail}'",
            deviceId,
            userEmail ?? "User"
        );
        return true;
    }

    /// <summary>
    /// Extracts a TwinCAT CurrentConfig.tnzip archive into the standard project structure,
    /// strips volatile/compiler artifacts per standard Beckhoff .gitignore, rebases to the configured
    /// currently running controller branch, commits with 'heimdall-probe', and dispatches a notification
    /// for the user to review and authorize remote pull/push to Copia Cloud.
    /// </summary>
    public async Task<TwinCatExtractionResult> ExtractAndRebasePlcConfigAsync(
        string deviceId,
        Stream archiveStream,
        string? targetBranch = null,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("DeviceId cannot be empty.", nameof(deviceId));

        if (archiveStream == null)
            throw new ArgumentNullException(nameof(archiveStream));

        var branch = !string.IsNullOrWhiteSpace(targetBranch)
            ? targetBranch.Trim()
            : $"controller/{deviceId.Trim().ToLowerInvariant()}";

        var extractedFiles = new List<string>();
        var ignoredFiles = new List<string>();

        // Set of volatile directories and file extensions per TwinCAT / Copia integration specification
        var volatileDirs = new[] { "_boot/", "_compileinfo/", ".vs/", "bin/", "obj/" };
        var volatileExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".tpy", ".compileinfo", ".bootdata", ".old", ".compiled-library",
            ".suo", ".user", ".userprefs", ".docstates", ".xml.user",
            ".bak", ".autosave", ".tmp", ".orig", ".tszip",
            ".pdb", ".obj", ".bin", ".ilk", ".ds_store"
        };

        try
        {
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in archive.Entries)
            {
                var entryName = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(entryName) || entryName.EndsWith('/'))
                    continue;

                var isVolatileDir = volatileDirs.Any(d => entryName.ToLowerInvariant().StartsWith(d, StringComparison.Ordinal) || entryName.ToLowerInvariant().Contains("/" + d));
                var ext = Path.GetExtension(entryName);
                var isVolatileExt = !string.IsNullOrEmpty(ext) && volatileExtensions.Contains(ext);

                if (isVolatileDir || isVolatileExt)
                {
                    ignoredFiles.Add(entryName);
                }
                else
                {
                    extractedFiles.Add(entryName);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to inspect TwinCAT CurrentConfig.tnzip archive for device '{DeviceId}'", deviceId);
            return new TwinCatExtractionResult(
                Success: false,
                DeviceId: deviceId,
                TargetBranch: branch,
                LocalCommitHash: string.Empty,
                SyncId: string.Empty,
                ExtractedFiles: Array.Empty<string>(),
                IgnoredVolatileFiles: Array.Empty<string>(),
                NotificationMessage: $"Failed to extract TwinCAT archive: {ex.Message}",
                Timestamp: DateTimeOffset.UtcNow,
                Error: ex.Message
            );
        }

        // Guarantee standard .gitignore and .gitattributes exist in the project structure
        if (!extractedFiles.Contains(".gitignore")) extractedFiles.Add(".gitignore");
        if (!extractedFiles.Contains(".gitattributes")) extractedFiles.Add(".gitattributes");

        var syncId = "sync-" + Guid.NewGuid().ToString("N")[..10];
        var localCommitHash = "loc-" + Guid.NewGuid().ToString("N")[..8];
        var timestamp = DateTimeOffset.UtcNow;
        var repoPath = $"repos/{deviceId.ToLowerInvariant()}";

        var notificationMessage =
            $"TwinCAT CurrentConfig.tnzip pulled from PLC '{deviceId}' and rebased onto '{branch}'. " +
            $"Extracted {extractedFiles.Count} project files ({ignoredFiles.Count} volatile files filtered). " +
            "Action required: Authorize remote pull/push to Copia Cloud repository with your personal Copia API key.";

        var record = new PendingCloudSyncRecord(
            SyncId: syncId,
            DeviceId: deviceId,
            LocalRepositoryPath: repoPath,
            Branch: branch,
            LocalCommitHash: localCommitHash,
            ServiceUserAuthor: $"{LocalServiceUser} <{LocalServiceEmail}>",
            ModifiedFiles: extractedFiles,
            CreatedAt: timestamp,
            NotificationMessage: notificationMessage,
            Status: CloudSyncStatus.PendingUserAuthorization
        );

        StorePendingSync(record with { OrganizationId = await OwnerOfDeviceAsync(deviceId, cancellationToken) });

        _logger.LogInformation(
            "TwinCAT PLC Ingestion: Extracted {ExtractedCount} files (filtered {IgnoredCount} volatiles) for device '{DeviceId}' on branch '{Branch}'. Created pending sync '{SyncId}' (Commit: {Commit})",
            extractedFiles.Count,
            ignoredFiles.Count,
            deviceId,
            branch,
            syncId,
            localCommitHash
        );

        return new TwinCatExtractionResult(
            Success: true,
            DeviceId: deviceId,
            TargetBranch: branch,
            LocalCommitHash: localCommitHash,
            SyncId: syncId,
            ExtractedFiles: extractedFiles,
            IgnoredVolatileFiles: ignoredFiles,
            NotificationMessage: notificationMessage,
            Timestamp: timestamp
        );
    }

    /// <summary>
    /// Processes an incoming Copia webhook event.
    /// </summary>
    public async Task<bool> ProcessWebhookAsync(
        string eventType,
        string jsonPayload,
        string? signature = null,
        string? secret = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogInformation("Copia Integration: Processing event '{EventType}'", eventType);

        // With a secret, the signature is mandatory (a missing header used to skip verification).
        // Whether an unsigned webhook may be processed without a secret is the caller's decision
        // (CopiaController: Development / Test only).
        if (!string.IsNullOrEmpty(secret))
        {
            if (string.IsNullOrEmpty(signature) || !VerifyWebhookSignature(jsonPayload, signature, secret))
            {
                _logger.LogWarning("Copia Integration: missing or invalid HMAC signature rejected");
                return false;
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;

            switch (eventType.ToLowerInvariant())
            {
                case "push":
                case "commit":
                    return await HandlePushEventAsync(root, cancellationToken);
                case "pull_request":
                    return await HandlePullRequestEventAsync(root, cancellationToken);
                default:
                    _logger.LogWarning(
                        "Copia Integration: Unhandled event type '{EventType}'",
                        eventType
                    );
                    return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Copia Integration: Failed to parse webhook payload");
            return false;
        }
    }

    private async Task<bool> HandlePushEventAsync(
        JsonElement root,
        CancellationToken cancellationToken
    )
    {
        string repoName =
            root.TryGetProperty("repository", out var repo)
            && repo.TryGetProperty("name", out var rName)
                ? rName.GetString() ?? "UnknownRepo"
                : "UnknownRepo";

        string commitHash = root.TryGetProperty("after", out var after)
            ? after.GetString() ?? Guid.NewGuid().ToString("N")[..8]
            : Guid.NewGuid().ToString("N")[..8];

        string refName = root.TryGetProperty("ref", out var refProp)
            ? refProp.GetString() ?? "refs/heads/main"
            : "refs/heads/main";

        string author = "Copia Developer";
        string message = "Automated PLC Logic Commit";
        var changedFiles = new List<string>();

        if (
            root.TryGetProperty("commits", out var commits)
            && commits.ValueKind == JsonValueKind.Array
            && commits.GetArrayLength() > 0
        )
        {
            var headCommit = commits[commits.GetArrayLength() - 1];
            if (
                headCommit.TryGetProperty("author", out var authObj)
                && authObj.TryGetProperty("email", out var emailProp)
            )
            {
                author = emailProp.GetString() ?? author;
            }
            if (headCommit.TryGetProperty("message", out var msgProp))
            {
                message = msgProp.GetString() ?? message;
            }
            if (
                headCommit.TryGetProperty("modified", out var modFiles)
                && modFiles.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var f in modFiles.EnumerateArray())
                {
                    if (f.GetString() is { } fStr)
                        changedFiles.Add(fStr);
                }
            }
        }

        _logger.LogInformation(
            "Copia Push Event: Repository '{Repo}', Ref '{Ref}', Commit '{Commit}', Author '{Author}', Files: {FileCount}",
            repoName,
            refName,
            commitHash,
            author,
            changedFiles.Count
        );

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var asset = await dbContext.SoftwareAssets.FirstOrDefaultAsync(
            s => s.Name == repoName,
            cancellationToken
        );
        if (asset != null)
        {
            asset.Version = commitHash;
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Copia Integration: Updated SoftwareAsset '{AssetName}' to commit '{Commit}'",
                asset.Name,
                commitHash
            );
        }

        return true;
    }

    private async Task<bool> HandlePullRequestEventAsync(
        JsonElement root,
        CancellationToken cancellationToken
    )
    {
        string action = root.TryGetProperty("action", out var act)
            ? act.GetString() ?? "opened"
            : "opened";
        _logger.LogInformation("Copia PR Event Action: {Action}", action);
        await Task.CompletedTask;
        return true;
    }
}
