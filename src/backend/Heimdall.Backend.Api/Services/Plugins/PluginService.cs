namespace Heimdall.Backend.Api.Services.Plugins;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Sanitization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>The user signature of an uploaded plugin is not acceptable (403).</summary>
public class PluginSignatureException : Exception
{
    public PluginSignatureException(string message) : base(message) { }
}

public class PluginService : IPluginService
{
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly AppDbContext? _directDbContext;
    private readonly ILogger<PluginService> _logger;
    /// <summary>The backend's signing key (shared with every other queued agent command).</summary>
    private readonly ICommandSigner _signer;
    private readonly Heimdall.Backend.Api.Services.Pki.PkiService? _pki;

    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor? _httpContextAccessor;

    [ActivatorUtilitiesConstructor]
    public PluginService(IServiceScopeFactory scopeFactory, ILogger<PluginService> logger, ICommandSigner signer, Heimdall.Backend.Api.Services.Pki.PkiService? pki = null,
        Microsoft.AspNetCore.Http.IHttpContextAccessor? httpContextAccessor = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _signer = signer;
        _pki = pki;
        _httpContextAccessor = httpContextAccessor;
    }

    /// <summary>Direct-context constructor (tests); without a signer it uses <c>HEIMDALL_MASTER_PRIVATE_KEY</c> or a temporary key.</summary>
    public PluginService(AppDbContext dbContext, ILogger<PluginService> logger, Heimdall.Backend.Api.Services.Pki.PkiService? pki = null, ICommandSigner? signer = null)
    {
        _directDbContext = dbContext;
        _logger = logger;
        _pki = pki;
        _signer = signer ?? CommandSigner.FromEnvironment(allowTemporaryKey: true, logger);
    }

    private (AppDbContext Db, IDisposable? Scope) GetDbContext()
    {
        if (_directDbContext != null)
        {
            return (_directDbContext, null);
        }
        if (_scopeFactory != null)
        {
            var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // This singleton's own scope bypasses TenantScopeMiddleware: apply the calling request's tenant
            // scope, so a tenant can push plugins only to its own client PCs and machines.
            db.CurrentOrganizationId = Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(_httpContextAccessor?.HttpContext);
            return (db, scope);
        }
        throw new InvalidOperationException("Neither AppDbContext nor IServiceScopeFactory was provided to PluginService.");
    }

    private (Heimdall.Backend.Api.Services.Pki.PkiService Pki, IDisposable? Scope) GetPki()
    {
        if (_pki != null) return (_pki, null);
        if (_scopeFactory != null)
        {
            var scope = _scopeFactory.CreateScope();
            return (scope.ServiceProvider.GetRequiredService<Heimdall.Backend.Api.Services.Pki.PkiService>(), scope);
        }
        throw new InvalidOperationException("PKI service is not available.");
    }

    public string GetMasterPublicKeyPem() => _signer.PublicKeyPem;

    /// <summary>Lower-case hex SHA-256 of a stored bundle's JSON (integrity check when it is loaded).</summary>
    public static string BundleHash(string bundleJson) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bundleJson))).ToLowerInvariant();

    /// <summary>
    /// Inserts or replaces the plugin's row in <c>plugin_packages</c>. A new row belongs to the caller's organisation
    /// (none in the platform scope). Plugin ids are one namespace across organisations, so the existing row is looked up
    /// past the tenant filter: a tenant replaces only its own organisation's plugin, never a platform plugin or another
    /// organisation's (<see cref="TenantWriteDeniedException"/>, 403), whose next push would otherwise install the
    /// replacing tenant's code. The organisation of a replaced row is kept.
    /// </summary>
    private async Task StoreAsync(PluginPackageBundle bundle, string? registeredBy = null)
    {
        var bundleJson = JsonSerializer.Serialize(bundle);
        var (db, scope) = GetDbContext();
        try
        {
            var row = await db.PluginPackages.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.PluginId == bundle.Manifest.PluginId);
            var now = DateTimeOffset.UtcNow;
            if (row == null)
            {
                row = new PluginPackageRecord { PluginId = bundle.Manifest.PluginId, CreatedAt = now, OrganizationId = TenantWriteScope.OwnerForNewRow(db) };
                db.PluginPackages.Add(row);
            }
            else
            {
                TenantWriteScope.EnsureMayChange(db, row.OrganizationId);
            }
            row.Name = bundle.Manifest.Name;
            row.Version = bundle.Manifest.Version;
            row.ManifestJson = JsonSerializer.Serialize(bundle.Manifest);
            row.BundleJson = bundleJson;
            row.BundleSha256 = BundleHash(bundleJson);
            row.IsDoubleSigned = bundle.UserSignature != null && bundle.ServerSignature != null;
            row.RegisteredBy = registeredBy ?? row.RegisteredBy;
            row.UpdatedAt = now;
            await db.SaveChangesAsync();
        }
        finally
        {
            scope?.Dispose();
        }
    }

    public async Task<PluginManifest> RegisterAndSignPluginAsync(PluginManifest manifest, Dictionary<string, string> files, bool sign = true)
    {
        var finalizedManifest = BuildManifest(manifest, files, sign);
        await StoreAsync(new PluginPackageBundle { Manifest = finalizedManifest, Files = files });
        _logger.LogInformation("Registered plugin {PluginId} v{Version} (Signed: {IsSigned})",
            finalizedManifest.PluginId, finalizedManifest.Version, finalizedManifest.IsSigned);
        return finalizedManifest;
    }

    /// <summary>
    /// The manifest as it is registered (nothing is stored): sanitised plugin id and entry point, the SHA-256 payload
    /// hash over the files and, with <paramref name="sign"/>, the backend's signature over it.
    /// </summary>
    private PluginManifest BuildManifest(PluginManifest manifest, Dictionary<string, string> files, bool sign)
    {
        if (string.IsNullOrWhiteSpace(manifest.PluginId))
            throw new ArgumentException("PluginId must not be empty.", nameof(manifest));
        // Agents name the plugin's directories and systemd unit after the id and refuse anything else (PluginIds).
        if (PluginIds.Problem(manifest.PluginId) is { } idProblem)
            throw new ArgumentException(idProblem, nameof(manifest));
        if (string.IsNullOrWhiteSpace(manifest.Name))
            throw new ArgumentException("Plugin Name must not be empty.", nameof(manifest));
        if (string.IsNullOrWhiteSpace(manifest.Entrypoint))
            throw new ArgumentException("Plugin Entrypoint must not be empty.", nameof(manifest));

        // Sanitize PluginId and Entrypoint
        string safePluginId = StringSanitizer.ToSafeToken(manifest.PluginId);
        string safeEntrypoint = StringSanitizer.StripCrlf(manifest.Entrypoint);

        // Deterministically hash all files to produce PayloadHash
        var sortedFiles = files.OrderBy(kv => kv.Key, StringComparer.Ordinal);
        using var sha256 = SHA256.Create();
        var contentBuilder = new StringBuilder();
        foreach (var kvp in sortedFiles)
        {
            contentBuilder.Append(kvp.Key);
            contentBuilder.Append(':');
            contentBuilder.Append(kvp.Value);
            contentBuilder.Append(';');
        }

        byte[] payloadBytes = Encoding.UTF8.GetBytes(contentBuilder.ToString());
        byte[] hashBytes = sha256.ComputeHash(payloadBytes);
        string payloadHash = Convert.ToHexString(hashBytes).ToLowerInvariant();

        string signature = string.Empty;
        bool isSigned = false;

        if (sign)
        {
            signature = Convert.ToBase64String(_signer.SignData(Encoding.UTF8.GetBytes(payloadHash)));
            isSigned = true;
        }

        return manifest with
        {
            PluginId = safePluginId,
            Entrypoint = safeEntrypoint,
            PayloadHash = payloadHash,
            Signature = signature,
            SignatureAlgorithm = "RSA-SHA256",
            IsSigned = isSigned,
            CreatedUtc = DateTimeOffset.UtcNow
        };
    }

    /// <summary>
    /// Refuses (<see cref="TenantWriteDeniedException"/>) a registration that <see cref="StoreAsync"/> would refuse, before
    /// any signing work: a tenant replacing a platform or another organisation's plugin id, or a user without an organisation.
    /// </summary>
    private async Task EnsureMayRegisterAsync(string pluginId)
    {
        var (db, scope) = GetDbContext();
        try
        {
            var owner = await db.PluginPackages.IgnoreQueryFilters().Where(p => p.PluginId == pluginId).Select(p => new { p.OrganizationId }).FirstOrDefaultAsync();
            if (owner == null) TenantWriteScope.OwnerForNewRow(db);
            else TenantWriteScope.EnsureMayChange(db, owner.OrganizationId);
        }
        finally
        {
            scope?.Dispose();
        }
    }

    /// <summary>
    /// Registers a double-signed plugin: verifies the installing user's detached signature over the
    /// package (hash, signature, chain to a trusted CA, Heimdall revocation, certificate maps to the
    /// calling user), then countersigns (package hash + user signature) with the server's computer
    /// certificate. Throws <see cref="PluginSignatureException"/> when the user signature is not acceptable.
    /// </summary>
    public async Task<PluginPackageBundle> RegisterSignedPluginAsync(byte[] packageBytes, PluginSignatureEnvelope userSignature, string callerUserId)
    {
        var (pki, pkiScope) = GetPki();
        using var pkiScopeGuard = pkiScope;
        if (userSignature.Format != PluginSignatures.UserFormat)
            throw new PluginSignatureException($"Unknown signature format '{userSignature.Format}'.");

        var packageSha256 = PluginSignatures.Sha256Hex(packageBytes);
        if (!string.Equals(packageSha256, userSignature.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new PluginSignatureException("The signature was made for a different package (SHA-256 mismatch).");
        if (!PluginSignatures.VerifySignature(userSignature, Convert.FromHexString(packageSha256), out _))
            throw new PluginSignatureException("The user signature does not verify against the signer certificate.");

        var validation = await pki.ValidateAsync(userSignature.CertificateChainPem);
        if (!validation.Valid)
            throw new PluginSignatureException($"The signer certificate is not trusted: {validation.Status} - {validation.Reason}");
        if (validation.User == null)
            throw new PluginSignatureException("The signer certificate does not map to a Heimdall user (UPN / e-mail).");
        if (!string.Equals(validation.User.UserId, callerUserId, StringComparison.Ordinal))
            throw new PluginSignatureException("The plugin must be signed with the uploading user's own certificate.");

        PluginPackageFile package;
        try { package = PluginSignatures.ParsePackage(packageBytes); }
        catch (Exception ex) when (ex is JsonException or FormatException) { throw new ArgumentException($"Invalid plugin package: {ex.Message}"); }
        if (package.Files == null || package.Files.Count == 0) throw new ArgumentException("The plugin package has no files.");
        // Nothing is countersigned that an agent would refuse as malformed (unknown capability, confinement level ...).
        var problems = PluginManifestRules.Validate(package.Manifest);
        if (problems.Count > 0) throw new ArgumentException("Invalid plugin manifest: " + string.Join(" ", problems));

        // Everything is built and countersigned in memory and stored once: a failure on the way (no signing key, the server
        // certificate cannot be issued or loaded) leaves the previously registered version untouched.
        var manifest = BuildManifest(package.Manifest, package.Files, sign: true);
        await EnsureMayRegisterAsync(manifest.PluginId);

        using var serverCert = await pki.GetOrCreateServerSigningCertificateAsync();
        var serverChain = await pki.BuildChainPemAsync(serverCert);
        var countersignature = PluginSignatures.Sign(serverCert, serverChain,
            PluginSignatures.CountersignedHash(packageSha256, userSignature.Signature), packageSha256, PluginSignatures.ServerFormat);

        var bundle = new PluginPackageBundle
        {
            Manifest = manifest,
            Files = package.Files,
            PayloadBase64 = Convert.ToBase64String(packageBytes),
            UserSignature = userSignature,
            ServerSignature = countersignature
        };
        await StoreAsync(bundle, callerUserId);
        _logger.LogInformation("Registered double-signed plugin {PluginId} v{Version}: user {User} ({UserCert}), countersigned by {ServerCert}",
            manifest.PluginId, manifest.Version, validation.User.Email, validation.Thumbprint, serverCert.Thumbprint);
        return bundle;
    }

    /// <summary>
    /// The stored bundle, or null when unknown or when its JSON no longer matches the recorded SHA-256
    /// (altered outside Heimdall: never pushed to an agent).
    /// </summary>
    public async Task<PluginPackageBundle?> GetPluginBundleAsync(string pluginId) => (await LoadBundleAsync(pluginId))?.Bundle;

    /// <summary>
    /// The stored bundle visible in the caller's scope (own and platform plugins for a tenant) with its owning
    /// organisation; null when unknown, not visible, or altered outside Heimdall (see <see cref="GetPluginBundleAsync"/>).
    /// </summary>
    private async Task<(PluginPackageBundle Bundle, string? OrganizationId)?> LoadBundleAsync(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return null;
        var (db, scope) = GetDbContext();
        try
        {
            var row = await db.PluginPackages.AsNoTracking().FirstOrDefaultAsync(p => p.PluginId == pluginId);
            if (row == null) return null;
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(BundleHash(row.BundleJson)), Encoding.ASCII.GetBytes(row.BundleSha256)))
            {
                _logger.LogError("Plugin {PluginId}: the stored package does not match its SHA-256; refusing to use it.", pluginId);
                return null;
            }
            return JsonSerializer.Deserialize<PluginPackageBundle>(row.BundleJson) is { } bundle ? (bundle, row.OrganizationId) : null;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    public async Task<List<PluginManifest>> ListPluginsAsync()
    {
        var (db, scope) = GetDbContext();
        try
        {
            var manifests = await db.PluginPackages.AsNoTracking().OrderBy(p => p.PluginId).Select(p => p.ManifestJson).ToListAsync();
            return manifests.Select(m => JsonSerializer.Deserialize<PluginManifest>(m)).OfType<PluginManifest>().ToList();
        }
        finally
        {
            scope?.Dispose();
        }
    }

    public bool VerifyPluginSignature(PluginManifest manifest)
    {
        if (!manifest.IsSigned || string.IsNullOrEmpty(manifest.Signature) || string.IsNullOrEmpty(manifest.PayloadHash))
            return false;

        try
        {
            byte[] hashBytes = Encoding.UTF8.GetBytes(manifest.PayloadHash);
            byte[] sigBytes = Convert.FromBase64String(manifest.Signature);
            return _signer.VerifyData(hashBytes, sigBytes);
        }
        catch (FormatException)
        {
            // Signature is not Base64: not a valid signature.
            return false;
        }
    }

    public async Task<Guid?> PushPluginToAgentAsync(string pluginId, Guid clientPcId, string? createdBy = null)
    {
        if (await LoadBundleAsync(pluginId) is not { } loaded) return null;
        var bundle = loaded.Bundle;
        // A row registered before plugin ids were checked: agents refuse it, so it is not sent.
        if (PluginIds.Problem(bundle.Manifest.PluginId) is { } idProblem)
        {
            _logger.LogWarning("Not queuing INSTALL_PLUGIN for client PC {ClientPcId}: {Problem}", clientPcId, idProblem);
            return null;
        }

        var (db, scope) = GetDbContext();
        try
        {
            var clientPc = await db.ClientPcs.FindAsync(clientPcId);
            // The rule of AgentCommandController: a tenant targets only its own organisation's PCs. The query filter
            // also shows shared (organisation-less) PCs to tenants, which may belong to any organisation: platform only.
            var callerScope = db.CurrentOrganizationId;
            if (clientPc == null || (callerScope != null && clientPc.OrganizationId != callerScope)) return null;
            // A PC without an organisation may belong to any organisation: only system administrators install code on it.
            var caller = _httpContextAccessor?.HttpContext;
            if (!await Heimdall.Backend.Api.Security.OrganizationlessClientPcControl.MayControlAsync(caller?.User,
                    caller?.RequestServices?.GetService<Microsoft.AspNetCore.Authorization.IAuthorizationService>(), clientPc.OrganizationId))
            {
                _logger.LogWarning("Not queuing INSTALL_PLUGIN {PluginId} for client PC {ClientPcId}: it has no organisation and the caller is not a system administrator.", pluginId, clientPcId);
                return null;
            }
            // An organisation's plugin goes only to that organisation's PCs, whoever pushes it; platform plugins anywhere.
            if (loaded.OrganizationId != null && clientPc.OrganizationId != loaded.OrganizationId)
            {
                _logger.LogWarning("Not queuing INSTALL_PLUGIN {PluginId} for client PC {ClientPcId}: the plugin belongs to another organisation.", pluginId, clientPcId);
                return null;
            }

            if (string.IsNullOrWhiteSpace(clientPc.MachineIdentifier))
            {
                _logger.LogWarning("Not queuing INSTALL_PLUGIN for client PC {ClientPcId}: it has not reported a machine identifier yet.", clientPcId);
                return null;
            }

            string payloadJson = JsonSerializer.Serialize(bundle);
            var command = _signer.Sign(new QueuedAgentCommand
            {
                Id = Guid.NewGuid(),
                ClientPcId = clientPc.Id,
                OrganizationId = clientPc.OrganizationId,
                Type = "INSTALL_PLUGIN",
                Payload = payloadJson,
                IsProcessed = false,
                CreatedBy = createdBy,
                CreatedAt = DateTimeOffset.UtcNow
            }, clientPc.MachineIdentifier);

            db.QueuedAgentCommands.Add(command);
            await db.SaveChangesAsync();

            _logger.LogInformation("Queued INSTALL_PLUGIN command for {PluginId} targeting client PC {ClientPcId} ({Hostname})",
                pluginId, clientPcId, clientPc.Hostname);

            return command.Id;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    public async Task<IReadOnlyList<Guid>> PushPluginToMachineAsync(string pluginId, Guid machineId, string? createdBy = null)
    {
        var (db, scope) = GetDbContext();
        try
        {
            var machine = await db.Machines
                .Include(m => m.Controllers)
                .FirstOrDefaultAsync(m => m.Id == machineId);

            var commandIds = new List<Guid>();
            if (machine == null) return commandIds;

            foreach (var ctrl in machine.Controllers)
            {
                if (await PushPluginToAgentAsync(pluginId, ctrl.Id, createdBy) is { } commandId) commandIds.Add(commandId);
            }

            return commandIds;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    public async Task<bool> DeletePluginAsync(string pluginId)
    {
        var (db, scope) = GetDbContext();
        try
        {
            // Another organisation's plugin is not found; a platform plugin is read-only for tenants (403).
            var row = await db.PluginPackages.FirstOrDefaultAsync(p => p.PluginId == pluginId);
            if (row == null) return false;
            TenantWriteScope.EnsureMayChange(db, row.OrganizationId);
            db.PluginPackages.Remove(row);
            await db.SaveChangesAsync();
            return true;
        }
        finally
        {
            scope?.Dispose();
        }
    }
}
