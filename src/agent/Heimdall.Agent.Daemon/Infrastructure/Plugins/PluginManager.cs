namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging;

/// <summary>
/// Catalogue and install lifecycle of plugins: verifies and installs signed bundles (upgrade keeps the
/// previous version for rollback, downgrades are refused), loads them back at start (re-verified), and
/// lists them together with the built-in plugins. Running service plugins is <see cref="PluginHost"/>'s job.
/// </summary>
public class PluginManager : IPluginManager
{
    private readonly IConfigurationService _configService;
    private readonly IPluginSandboxService _sandboxService;
    private readonly IExtensionRegistry _extensionRegistry;
    private readonly ILogger<PluginManager> _logger;
    private readonly IPluginStore _store;
    private readonly IReadOnlyDictionary<string, IBuiltInPlugin> _builtIns;
    private readonly Lua.ILuaPluginEngine? _luaEngine;
    private readonly PluginVersion _agentVersion;
    private readonly ConcurrentDictionary<string, StoredPlugin> _installedPlugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _installLock = new();

    public PluginManager(
        IConfigurationService configService,
        IPluginSandboxService sandboxService,
        IExtensionRegistry extensionRegistry,
        ILogger<PluginManager> logger,
        IPluginStore? store = null,
        IEnumerable<IBuiltInPlugin>? builtInPlugins = null,
        string? agentVersion = null,
        Lua.ILuaPluginEngine? luaEngine = null)
    {
        _luaEngine = luaEngine;
        _configService = configService;
        _sandboxService = sandboxService;
        _extensionRegistry = extensionRegistry;
        _logger = logger;
        _store = store ?? new InMemoryPluginStore();
        _builtIns = (builtInPlugins ?? Array.Empty<IBuiltInPlugin>())
            .ToDictionary(p => p.Manifest.PluginId, StringComparer.OrdinalIgnoreCase);
        _agentVersion = PluginVersion.TryParse(agentVersion ?? Lifecycle.AgentSession.CurrentAgentVersion(), out var v) ? v : new PluginVersion(1, 0, 0, null);
        if (UnsignedPluginsIgnoredBecause(_configService.Config) is { } ignored)
            _logger.LogWarning("AllowUnsignedPlugins is set but ignored ({Reason}): only double-signed plugins are installed and loaded.", ignored);
        LoadInstalled();
    }

    public event EventHandler<string>? PluginsChanged;

    public PluginVersion AgentVersion => _agentVersion;

    public static string CurrentOs =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows"
        : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "Linux"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "MacOS" : "Unknown";

    /// <summary>
    /// Plugin dev mode (unsigned, single-signed or legacy-signed plugins are installed, loaded and run): dev builds only,
    /// in the Development and Test environments or with the local <c>AllowUnsignedPlugins</c> switch, never in
    /// Production (<c>PluginDevMode</c>). Release builds always require the double signature (review plugins-02:
    /// every environment but Production used to be dev mode, Staging included).
    /// </summary>
    private bool IsDevMode
    {
        get
        {
#if HEIMDALL_DEV
            return PluginDevMode.IsActive(_configService.Config);
#else
            return false;
#endif
        }
    }

    /// <summary>Why a set <c>AllowUnsignedPlugins</c> has no effect in this build and environment, or null.</summary>
    public static string? UnsignedPluginsIgnoredBecause(AgentConfig config)
    {
        if (!config.AllowUnsignedPlugins) return null;
#if HEIMDALL_DEV
        return string.Equals(config.Environment?.Trim(), "Production", StringComparison.OrdinalIgnoreCase)
            ? "it is refused in the Production environment"
            : null;
#else
        return "release builds do not contain plugin dev mode";
#endif
    }

    // ---------------------------------------------------------------- signatures

    public bool VerifySignature(PluginManifest manifest)
    {
        return VerifySignature(manifest, null);
    }

    public bool VerifySignature(PluginManifest manifest, Dictionary<string, string>? files)
    {
        if (!manifest.IsSigned || string.IsNullOrWhiteSpace(manifest.Signature) || string.IsNullOrWhiteSpace(manifest.PayloadHash))
        {
            return false;
        }

        if (files != null)
        {
            string computedHash = PluginSignatures.ComputePayloadHash(files);
            if (!string.Equals(computedHash, manifest.PayloadHash, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Plugin payload hash mismatch for '{PluginId}': Expected {Expected}, Computed {Actual}",
                    manifest.PluginId, manifest.PayloadHash, computedHash);
                return false;
            }
        }

        string? publicKeyPem = _configService.Config.ServerPublicKey;
        if (string.IsNullOrEmpty(publicKeyPem))
        {
            publicKeyPem = Environment.GetEnvironmentVariable("HEIMDALL_MASTER_PUBLIC_KEY");
        }

        if (string.IsNullOrWhiteSpace(publicKeyPem))
        {
            _logger.LogWarning("Plugin verification failed: No ServerPublicKey configured on agent.");
            return false;
        }

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);

            byte[] hashBytes = Encoding.UTF8.GetBytes(manifest.PayloadHash);
            byte[] sigBytes = Convert.FromBase64String(manifest.Signature);

            return rsa.VerifyData(hashBytes, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RSA verification exception for plugin '{PluginId}'", manifest.PluginId);
            return false;
        }
    }

    /// <summary>
    /// Verifies a double-signed bundle: user signature + server countersignature over the package bytes
    /// (<see cref="PluginPackageBundle.PayloadBase64"/>), both certificates chaining to
    /// <see cref="AgentConfig.TrustedCaCertificatesPem"/>, and the bundle's manifest / files equal the signed package.
    /// </summary>
    public PluginSignatureCheck VerifyDoubleSignature(PluginPackageBundle bundle) => VerifyDoubleSignature(bundle, null, out _);

    /// <summary>
    /// As <see cref="VerifyDoubleSignature(PluginPackageBundle)"/>; <paramref name="at"/> validates the chains at that
    /// time (a stored bundle is re-checked as of its countersignature, so certificate expiry after the install
    /// does not uninstall it). <paramref name="signedPackage"/> is the signed content, which is authoritative.
    /// </summary>
    public PluginSignatureCheck VerifyDoubleSignature(PluginPackageBundle bundle, DateTimeOffset? at, out PluginPackageFile? signedPackage) =>
        VerifyDoubleSignature(bundle, at, out signedPackage, installing: true);

    /// <summary>
    /// The countersigner must be issued by a Heimdall CA of the trust bundle (review sweep-02: any CA of the bundle, an
    /// AD CS or imported one included, could vouch for a certificate with the heimdall-server identity). The agent knows
    /// which entries are Heimdall's from the bundle's source lines (<see cref="Heimdall.Contracts.Security.TrustBundle"/>). A
    /// bundle without them (written before the backend marked its CA) cannot tell: a new plugin is refused until the
    /// backend's current bundle arrives (trust-bundle push), while one installed earlier is still loaded on the check it
    /// passed at its install (<paramref name="installing"/> false), with a warning.
    /// </summary>
    private PluginSignatureCheck VerifyDoubleSignature(PluginPackageBundle bundle, DateTimeOffset? at, out PluginPackageFile? signedPackage, bool installing)
    {
        signedPackage = null;
        if (bundle.UserSignature == null || bundle.ServerSignature == null || string.IsNullOrEmpty(bundle.PayloadBase64))
            return new PluginSignatureCheck(false, "The plugin is not double-signed.");

        List<Heimdall.Contracts.Security.TrustedCa> trusted;
        try
        {
            trusted = Heimdall.Contracts.Security.TrustBundle.Parse(_configService.Config.TrustedCaCertificatesPem);
        }
        catch (CryptographicException)
        {
            return new PluginSignatureCheck(false, "TrustedCaCertificatesPem cannot be parsed.");
        }
        if (trusted.Count == 0)
            return new PluginSignatureCheck(false, "No trusted CA certificates configured (TrustedCaCertificatesPem).");
        bool knowsHeimdallCa = Heimdall.Contracts.Security.TrustBundle.MarksHeimdallCas(trusted);
        if (!knowsHeimdallCa && installing)
            return new PluginSignatureCheck(false, "The trust bundle does not say which CA is Heimdall's (TrustedCaCertificatesPem without " +
                $"'{Heimdall.Contracts.Security.TrustBundle.SourceLabel}' lines), so the countersigner cannot be checked; push the backend's trust bundle to this agent.");

        byte[] package;
        try { package = Convert.FromBase64String(bundle.PayloadBase64); }
        catch (FormatException) { return new PluginSignatureCheck(false, "The signed package is not valid Base64."); }

        var check = PluginSignatures.VerifyDoubleSigned(package, bundle.UserSignature, bundle.ServerSignature, trusted, at, serverIssuerMustBeHeimdall: knowsHeimdallCa);
        if (!check.IsValid) return check;
        if (!knowsHeimdallCa)
            _logger.LogWarning("Installed plugin '{PluginId}' is loaded without checking that a Heimdall CA issued its countersigner: the trust bundle does not mark the Heimdall CA. Push the backend's trust bundle to this agent.",
                PluginIds.Shown(bundle.Manifest.PluginId));

        // The installed content must be exactly the signed content.
        try
        {
            var signed = PluginSignatures.ParsePackage(package);
            // The id is compared as written: it names the plugin's directories, so it must be a plugin id in both copies.
            if (!PluginIds.IsValid(signed.Manifest.PluginId) ||
                !string.Equals(signed.Manifest.PluginId, bundle.Manifest.PluginId, StringComparison.Ordinal) ||
                !string.Equals(signed.Manifest.Entrypoint, bundle.Manifest.Entrypoint, StringComparison.Ordinal) ||
                PluginSignatures.ComputePayloadHash(signed.Files) != PluginSignatures.ComputePayloadHash(bundle.Files))
                return new PluginSignatureCheck(false, "The bundle's manifest or files differ from the signed package.");
            signedPackage = signed;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
        {
            return new PluginSignatureCheck(false, "The signed package cannot be parsed.");
        }
        return check;
    }

    // ---------------------------------------------------------------- install / upgrade / rollback

    public Task<PluginInstallResult> InstallPluginAsync(PluginPackageBundle bundle)
    {
        if (bundle == null || bundle.Manifest == null)
        {
            return Task.FromResult(new PluginInstallResult(false, string.Empty, false, "Bundle cannot be null", ErrorCode.InvalidInput));
        }

        var manifest = bundle.Manifest;
        // The id names the plugin's directories (stored versions, sandbox, data) and its systemd unit: anything that is
        // not a plugin id ('.', '..', separators, upper case ...) is refused before it reaches a path.
        if (PluginIds.Problem(manifest.PluginId) is { } idProblem)
        {
            _logger.LogWarning("Rejected plugin '{PluginId}': {Problem}", PluginIds.Shown(manifest.PluginId), idProblem);
            return Task.FromResult(Reject(PluginIds.Shown(manifest.PluginId), "Invalid manifest: " + idProblem, ErrorCode.InvalidInput));
        }
        string safePluginId = manifest.PluginId;

        if (_builtIns.ContainsKey(safePluginId))
        {
            return Task.FromResult(Reject(safePluginId, $"Plugin id '{safePluginId}' is reserved by a built-in plugin.", ErrorCode.InvalidInput));
        }

        string env = _configService.Config.Environment;
        bool devMode = IsDevMode;

        // Double signature (user certificate + server countersignature), both chains to the trusted CAs.
        var doubleSigned = VerifyDoubleSignature(bundle, null, out var signedPackage);
        bool signatureValid = doubleSigned.IsValid;

        if (!devMode && !signatureValid)
        {
            _logger.LogWarning("Rejected plugin '{PluginId}': {Reason}", safePluginId, doubleSigned.Reason);
            return Task.FromResult(new PluginInstallResult(
                Success: false,
                PluginId: safePluginId,
                IsSandboxed: false,
                Message: $"Signature verification failed: {doubleSigned.Reason} Unsigned, single-signed or tampered plugins are rejected outside dev mode.",
                ErrorCode: ErrorCode.PluginSignatureInvalid));
        }

        if (signatureValid && signedPackage != null)
        {
            // Everything that decides what the plugin may do (kind, capabilities, versions, schema) comes from
            // the signed manifest, not from the unsigned copy next to it in the bundle.
            manifest = signedPackage.Manifest with
            {
                PayloadHash = manifest.PayloadHash,
                Signature = manifest.Signature,
                SignatureAlgorithm = manifest.SignatureAlgorithm,
                CreatedUtc = manifest.CreatedUtc
            };
            bundle = bundle with { Files = new Dictionary<string, string>(signedPackage.Files, StringComparer.OrdinalIgnoreCase) };
        }

        // Dev mode: legacy server-key signatures still count as signed (not sandboxed).
        if (!signatureValid && devMode)
        {
            signatureValid = VerifySignature(manifest, bundle.Files);
        }

        bool isSandboxed = !signatureValid;
        var finalManifest = manifest with { PluginId = safePluginId, IsSigned = signatureValid };

        if (CheckInstallable(finalManifest) is { } problem)
        {
            _logger.LogWarning("Rejected plugin '{PluginId}' v{Version}: {Problem}", safePluginId, finalManifest.Version, problem.Message);
            return Task.FromResult(Reject(safePluginId, problem.Message, problem.Code));
        }

        var finalizedBundle = bundle with { Manifest = finalManifest };
        string? previousVersion;
        lock (_installLock)
        {
            _installedPlugins.TryGetValue(safePluginId, out var existing);
            PluginPackageBundle? previous = existing?.Previous;
            if (existing != null)
            {
                var newVersion = PluginVersion.Parse(finalManifest.Version);
                var currentVersion = PluginVersion.TryParse(existing.Current.Manifest.Version, out var cv) ? cv : default;
                if (newVersion < currentVersion)
                {
                    return Task.FromResult(Reject(safePluginId,
                        $"Version {newVersion} is older than the installed {currentVersion}; downgrades are refused (use rollback to return to {existing.Previous?.Manifest.Version ?? "the previous version"}, or uninstall first).",
                        ErrorCode.InvalidInput));
                }
                if (newVersion > currentVersion) previous = existing.Current;
            }

            var stored = new StoredPlugin(safePluginId, finalizedBundle, previous, DateTimeOffset.UtcNow);
            try
            {
                _store.Save(stored);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Plugin '{PluginId}' could not be stored.", safePluginId);
                return Task.FromResult(Reject(safePluginId, $"The plugin could not be stored: {ex.Message}", ErrorCode.InternalError));
            }
            _installedPlugins[safePluginId] = stored;
            previousVersion = previous?.Manifest.Version;
        }

        _logger.LogInformation("Installed plugin '{PluginId}' v{Version} ({Kind}; previous {Previous}; Signed: {IsSigned}, Sandboxed: {IsSandboxed}, Env: {Env})",
            safePluginId, finalManifest.Version, PluginKinds.Normalize(finalManifest.Kind), previousVersion ?? "none", signatureValid, isSandboxed, env);
        PluginsChanged?.Invoke(this, safePluginId);

        return Task.FromResult(new PluginInstallResult(
            Success: true,
            PluginId: safePluginId,
            IsSandboxed: isSandboxed,
            Message: isSandboxed ? "Installed into development sandbox (unsigned)." : "Installed and verified successfully.",
            ErrorCode: ErrorCode.None));
    }

    private static PluginInstallResult Reject(string pluginId, string message, ErrorCode code) =>
        new(false, pluginId, false, message, code);

    private sealed record InstallProblem(string Message, ErrorCode Code);

    /// <summary>
    /// Why this host and policy cannot run the manifest's declared confinement (null = it can). A Lua plugin runs inside
    /// the agent in the Lua sandbox, where no OS confinement applies; it needs the Lua runtime instead.
    /// </summary>
    private string? ConfinementRefusal(PluginManifest manifest)
    {
        if (PluginRuntimes.IsLua(manifest)) return _luaEngine == null ? "This agent has no Lua plugin runtime." : null;
        return _sandboxService.PlanConfinement(manifest).Refusal is { } refusal ? "Confinement: " + refusal : null;
    }

    /// <summary>Manifest validity, agent compatibility, dependencies and the capability policy.</summary>
    private InstallProblem? CheckInstallable(PluginManifest manifest)
    {
        var problems = PluginManifestRules.Validate(manifest);
        if (problems.Count > 0) return new InstallProblem("Invalid manifest: " + string.Join(" ", problems), ErrorCode.InvalidInput);
        if (PluginManifestRules.CheckCompatibility(manifest, _agentVersion, CurrentOs) is { } incompatible)
            return new InstallProblem("Incompatible: " + incompatible, ErrorCode.InvalidInput);
        if (MissingDependency(manifest) is { } missing) return new InstallProblem(missing, ErrorCode.InvalidInput);
        var denied = DeniedCapabilities(manifest);
        if (denied.Count > 0)
            return new InstallProblem($"Capabilities not allowed on this agent (AllowedPluginCapabilities): {string.Join(", ", denied)}.", ErrorCode.PluginExecutionDenied);
        if (ConfinementRefusal(manifest) is { } unconfinable) return new InstallProblem(unconfinable, ErrorCode.PluginExecutionDenied);
        return null;
    }

    private string? MissingDependency(PluginManifest manifest)
    {
        foreach (var dependency in manifest.Dependencies ?? new List<PluginDependency>())
        {
            var found = Find(dependency.PluginId);
            if (found == null) return $"Requires plugin '{dependency.PluginId}', which is not installed.";
            if (dependency.MinVersion != null && PluginVersion.TryParse(dependency.MinVersion, out var min) &&
                (!PluginVersion.TryParse(found.Manifest.Version, out var have) || have < min))
                return $"Requires plugin '{dependency.PluginId}' {min} or later (installed: {found.Manifest.Version}).";
        }
        return null;
    }

    private List<string> DeniedCapabilities(PluginManifest manifest) =>
        PluginCapabilityPolicy.Denied(PluginManifestRules.EffectiveCapabilities(manifest), _configService.Config.AllowedPluginCapabilities ?? new List<string>());

    public Task<PluginInstallResult> RollbackAsync(string pluginId)
    {
        if (PluginIds.Canonicalize(pluginId) is not { } safeId)
            return Task.FromResult(Reject(PluginIds.Shown(pluginId), InvalidIdMessage(pluginId), ErrorCode.InvalidInput));
        StoredPlugin rolledBack;
        lock (_installLock)
        {
            if (!_installedPlugins.TryGetValue(safeId, out var existing))
                return Task.FromResult(Reject(safeId, $"Plugin '{safeId}' is not installed.", ErrorCode.PluginNotFound));
            if (existing.Previous == null)
                return Task.FromResult(Reject(safeId, $"Plugin '{safeId}' has no previous version to roll back to.", ErrorCode.InvalidInput));
            if (CheckInstallable(existing.Previous.Manifest) is { } problem)
                return Task.FromResult(Reject(safeId, $"The previous version cannot run here: {problem.Message}", problem.Code));

            // Swap: the version rolled back from stays available, so the rollback itself can be undone. Stored under the
            // installed plugin's id, never the caller's spelling (review plugins-15).
            rolledBack = new StoredPlugin(existing.PluginId, existing.Previous, existing.Current, DateTimeOffset.UtcNow);
            try
            {
                _store.Save(rolledBack);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                return Task.FromResult(Reject(safeId, $"The rollback could not be stored: {ex.Message}", ErrorCode.InternalError));
            }
            _installedPlugins[existing.PluginId] = rolledBack;
        }

        _logger.LogInformation("Rolled plugin '{PluginId}' back from v{From} to v{To}.", safeId, rolledBack.Previous!.Manifest.Version, rolledBack.Current.Manifest.Version);
        PluginsChanged?.Invoke(this, safeId);
        return Task.FromResult(new PluginInstallResult(true, safeId, !rolledBack.Current.Manifest.IsSigned,
            $"Rolled back to v{rolledBack.Current.Manifest.Version} (v{rolledBack.Previous.Manifest.Version} kept for roll-forward)."));
    }

    private void LoadInstalled()
    {
        IReadOnlyList<StoredPlugin> stored;
        try
        {
            stored = _store.LoadAll();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Installed plugins could not be loaded.");
            return;
        }

        foreach (var plugin in stored)
        {
            if ((PluginIds.Problem(plugin.PluginId) ?? PluginIds.Problem(plugin.Current.Manifest.PluginId)) is { } idProblem)
            {
                _logger.LogWarning("Installed plugin '{PluginId}' is not loaded: {Problem}", PluginIds.Shown(plugin.PluginId), idProblem);
                continue;
            }
            if (StillTrusted(plugin.Current, out var reason) is { } current)
            {
                var previous = plugin.Previous != null ? StillTrusted(plugin.Previous, out _) : null;
                _installedPlugins[plugin.PluginId] = plugin with { Current = current, Previous = previous };
            }
            else
            {
                _logger.LogWarning("Installed plugin '{PluginId}' v{Version} is not loaded: {Reason}", plugin.PluginId, plugin.Current.Manifest.Version, reason);
            }
        }
        if (!_installedPlugins.IsEmpty) _logger.LogInformation("Loaded {Count} installed plugin(s).", _installedPlugins.Count);
    }

    /// <summary>
    /// A stored bundle is re-verified at load (signature chain as of the countersignature, or dev mode) and comes back as
    /// what was signed: its manifest and files are taken from the signed package, as at install, never from the stored
    /// copy next to it (review plugins-17: edited capabilities, kind, confinement or schema in versions/*.json survived the
    /// re-verification). Null when it is no longer trusted.
    /// </summary>
    private PluginPackageBundle? StillTrusted(PluginPackageBundle bundle, out string? reason)
    {
        reason = null;
        if (bundle.ServerSignature != null)
        {
            var check = VerifyDoubleSignature(bundle, bundle.ServerSignature.SignedAt, out var signedPackage, installing: false);
            if (check.IsValid && signedPackage != null) return AsSigned(bundle, signedPackage);
            reason = check.Reason;
        }
        if (IsDevMode) return bundle;
        reason ??= "unsigned plugins are not loaded outside dev mode";
        return null;
    }

    /// <summary>The bundle with the signed package's manifest and files (the authoritative content), as InstallPluginAsync builds it.</summary>
    private static PluginPackageBundle AsSigned(PluginPackageBundle bundle, PluginPackageFile signed) => bundle with
    {
        Manifest = signed.Manifest with
        {
            PluginId = bundle.Manifest.PluginId,
            PayloadHash = bundle.Manifest.PayloadHash,
            Signature = bundle.Manifest.Signature,
            SignatureAlgorithm = bundle.Manifest.SignatureAlgorithm,
            CreatedUtc = bundle.Manifest.CreatedUtc,
            IsSigned = true
        },
        Files = new Dictionary<string, string>(signed.Files, StringComparer.OrdinalIgnoreCase)
    };

    // ---------------------------------------------------------------- execute / uninstall / catalogue

    public async Task<PluginExecutionResult> ExecutePluginAsync(string pluginId, string[]? arguments = null)
    {
        if (PluginIds.Canonicalize(pluginId) is not { } safeId)
        {
            return new PluginExecutionResult(false, PluginIds.Shown(pluginId), -1, string.Empty, InvalidIdMessage(pluginId), false, ErrorCode.InvalidInput);
        }
        if (!_installedPlugins.TryGetValue(safeId, out var stored))
        {
            return new PluginExecutionResult(
                Success: false,
                PluginId: safeId,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: $"Plugin '{safeId}' is not installed.",
                IsSandboxed: false,
                ErrorCode: ErrorCode.PluginNotFound);
        }

        var descriptor = Describe(stored);
        if (descriptor.Manifest.Kind == PluginKinds.Service)
        {
            return new PluginExecutionResult(false, safeId, -1, string.Empty,
                $"Plugin '{safeId}' is a service plugin; it is started and stopped with PLUGIN_CONTROL, not executed.", !descriptor.IsSigned, ErrorCode.InvalidInput);
        }
        if (GetBlockingReason(descriptor) is { } blocked)
        {
            return new PluginExecutionResult(false, safeId, -1, string.Empty, blocked, !descriptor.IsSigned, ErrorCode.PluginExecutionDenied);
        }

        if (PluginRuntimes.IsLua(descriptor.Manifest))
        {
            // GetBlockingReason has checked the configuration and the runtime: neither is missing here.
            var configuration = ResolveConfiguration(descriptor, new List<string>());
            return await _luaEngine!.ExecuteCommandAsync(stored.Current, configuration, arguments);
        }
        return await _sandboxService.ExecuteSandboxedAsync(stored.Current, arguments);
    }

    public Task<bool> UninstallPluginAsync(string pluginId)
    {
        if (PluginIds.Canonicalize(pluginId) is not { } safeId)
        {
            _logger.LogWarning("Uninstall refused: {Problem}", InvalidIdMessage(pluginId));
            return Task.FromResult(false);
        }
        bool removed = _installedPlugins.TryRemove(safeId, out var uninstalled);
        if (removed)
        {
            string id = uninstalled!.PluginId;
            try { _store.Delete(id); }
            catch (Exception ex) { _logger.LogWarning(ex, "Stored files of plugin '{PluginId}' could not be removed.", id); }
            // Only the sandbox of a plugin that was installed: an id that names nothing deletes nothing.
            _sandboxService.PurgeSandbox(id);
            PluginsChanged?.Invoke(this, id);
        }
        return Task.FromResult(removed);
    }

    private static string InvalidIdMessage(string? pluginId) =>
        PluginIds.Problem(pluginId?.Trim().ToLowerInvariant()) ?? $"'{PluginIds.Shown(pluginId)}' is not a plugin id.";

    public IReadOnlyList<PluginManifest> GetInstalledPlugins()
    {
        return _installedPlugins.Values.Select(b => b.Current.Manifest).ToList();
    }

    public IReadOnlyList<PluginDescriptor> GetCatalog() =>
        _builtIns.Values.Select(DescribeBuiltIn)
            .Concat(_installedPlugins.Values.Select(Describe))
            .OrderBy(d => d.Manifest.PluginId, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public PluginDescriptor? Find(string pluginId)
    {
        if (PluginIds.Canonicalize(pluginId) is not { } safeId) return null;
        if (_builtIns.TryGetValue(safeId, out var builtIn)) return DescribeBuiltIn(builtIn);
        return _installedPlugins.TryGetValue(safeId, out var stored) ? Describe(stored) : null;
    }

    private static PluginDescriptor DescribeBuiltIn(IBuiltInPlugin plugin) =>
        new(PluginManifestRules.Normalize(plugin.Manifest with { IsSigned = true }), IsBuiltIn: true, IsSigned: true, IsSandboxed: false,
            PreviousVersion: null, InstalledUtc: null, Bundle: null, BuiltIn: plugin);

    private static PluginDescriptor Describe(StoredPlugin stored) =>
        new(PluginManifestRules.Normalize(stored.Current.Manifest), IsBuiltIn: false, IsSigned: stored.Current.Manifest.IsSigned,
            IsSandboxed: !stored.Current.Manifest.IsSigned, PreviousVersion: stored.Previous?.Manifest.Version,
            InstalledUtc: stored.InstalledUtc, Bundle: stored.Current, BuiltIn: null);

    // ---------------------------------------------------------------- settings

    public PluginSettings? GetSettings(string pluginId) =>
        _configService.Config.Plugins?.FirstOrDefault(p => string.Equals(p.Key, pluginId, StringComparison.OrdinalIgnoreCase)).Value;

    public bool IsEnabled(PluginDescriptor descriptor) =>
        GetSettings(descriptor.Manifest.PluginId)?.Enabled ?? (descriptor.BuiltIn?.EnabledByDefault ?? true);

    public JsonObject ResolveConfiguration(PluginDescriptor descriptor, List<string> problems) =>
        PluginManifestRules.ResolveConfiguration(descriptor.Manifest.ConfigurationSchema, GetSettings(descriptor.Manifest.PluginId)?.Configuration, problems);

    public string? GetBlockingReason(PluginDescriptor descriptor)
    {
        if (!IsEnabled(descriptor)) return "Disabled in the agent configuration (Plugins.<id>.Enabled).";
        if (PluginManifestRules.CheckCompatibility(descriptor.Manifest, _agentVersion, CurrentOs) is { } incompatible) return "Incompatible: " + incompatible;
        var denied = DeniedCapabilities(descriptor.Manifest);
        if (denied.Count > 0) return $"Capabilities no longer allowed (AllowedPluginCapabilities): {string.Join(", ", denied)}.";
        if (descriptor.BuiltIn == null && ConfinementRefusal(descriptor.Manifest) is { } unconfinable) return unconfinable;
        if (MissingDependency(descriptor.Manifest) is { } missing) return missing;
        var problems = new List<string>();
        ResolveConfiguration(descriptor, problems);
        if (problems.Count > 0) return "Invalid configuration: " + string.Join(" ", problems);
        return null;
    }

    public Task<PluginOperationResult> ConfigureAsync(string pluginId, bool? enabled, JsonObject? configuration)
    {
        var descriptor = Find(pluginId);
        if (descriptor == null)
            return Task.FromResult(new PluginOperationResult(false, $"Plugin '{pluginId}' is not installed.", ErrorCode: ErrorCode.PluginNotFound));
        string id = descriptor.Manifest.PluginId;

        var existing = GetSettings(id);
        var merged = (JsonObject?)existing?.Configuration?.DeepClone() ?? new JsonObject();
        if (configuration != null)
        {
            foreach (var (key, value) in configuration)
            {
                string target = merged.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) ?? key;
                if (value == null) merged.Remove(target);
                else merged[target] = value.DeepClone();
            }
        }

        var problems = new List<string>();
        var effective = PluginManifestRules.ResolveConfiguration(descriptor.Manifest.ConfigurationSchema, merged, problems);
        // A built-in plugin checks what its schema cannot express; only a changed configuration, so a plugin can always
        // be enabled or disabled.
        if (problems.Count == 0 && configuration != null && descriptor.BuiltIn is { } builtIn)
        {
            try
            {
                problems.AddRange(builtIn.ValidateConfiguration(effective));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Built-in plugin '{PluginId}' could not check a configuration.", id);
                problems.Add("The plugin could not check it: " + ex.Message);
            }
        }
        if (problems.Count > 0)
            return Task.FromResult(new PluginOperationResult(false, "Configuration rejected: " + string.Join(" ", problems), ErrorCode: ErrorCode.InvalidInput));

        void Apply(AgentConfig config)
        {
            config.Plugins ??= new Dictionary<string, PluginSettings>(StringComparer.OrdinalIgnoreCase);
            string key = config.Plugins.Keys.FirstOrDefault(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase)) ?? id;
            var settings = config.Plugins.TryGetValue(key, out var s) ? s : new PluginSettings();
            if (enabled.HasValue) settings.Enabled = enabled;
            settings.Configuration = merged.Count > 0 ? (JsonObject)merged.DeepClone() : null;
            config.Plugins[key] = settings;
        }

        if (_configService is ConfigurationService concrete)
        {
            if (!concrete.TryUpdate(Apply, out var issues))
                return Task.FromResult(new PluginOperationResult(false, "Configuration rejected: " + string.Join("; ", issues.Select(i => i.ToString())), ErrorCode: ErrorCode.InvalidInput));
        }
        else
        {
            Apply(_configService.Config);
            _configService.SaveConfig(_configService.Config);
        }

        _logger.LogInformation("Plugin '{PluginId}' settings changed (enabled: {Enabled}, configuration keys: {Keys}).",
            id, enabled?.ToString() ?? "unchanged", string.Join(", ", merged.Select(p => p.Key)));
        PluginsChanged?.Invoke(this, id);
        return Task.FromResult(new PluginOperationResult(true, $"Plugin '{id}' settings saved."));
    }
}

/// <summary>An installed or built-in plugin as the host and the APIs see it (manifest normalized).</summary>
public sealed record PluginDescriptor(
    PluginManifest Manifest,
    bool IsBuiltIn,
    bool IsSigned,
    bool IsSandboxed,
    string? PreviousVersion,
    DateTimeOffset? InstalledUtc,
    PluginPackageBundle? Bundle,
    IBuiltInPlugin? BuiltIn);
