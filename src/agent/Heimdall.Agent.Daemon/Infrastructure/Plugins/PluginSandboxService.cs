namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Sanitization;
using Microsoft.Extensions.Logging;

public class PluginSandboxService : IPluginSandboxService
{
    private readonly IConfigurationService _configService;
    private readonly ILogger<PluginSandboxService> _logger;

    private readonly PluginConfiner _confiner;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _executionGates = new(StringComparer.Ordinal);

    public PluginSandboxService(IConfigurationService configService, ILogger<PluginSandboxService> logger, PluginConfinementHost? confinementHost = null,
        IPluginFileOwnership? fileOwnership = null, IPluginUnitControl? unitControl = null, Func<int, PluginJobLimits, IDisposable>? jobAssigner = null)
    {
        _configService = configService;
        _logger = logger;
        _confiner = new PluginConfiner(() => _configService.Config.AllowUnconfinedPlugins, confinementHost, fileOwnership, unitControl, jobAssigner);
    }

    private bool UnsignedPluginsMayRun =>
#if HEIMDALL_DEV
        PluginDevMode.IsActive(_configService.Config);
#else
        false;
#endif

    public PluginConfinement Confine(PluginManifest manifest, ProcessStartInfo startInfo, string sandboxDir, string? dataDirectory) =>
        _confiner.Confine(manifest, startInfo, sandboxDir, dataDirectory);

    public PluginConfinementPlan PlanConfinement(PluginManifest manifest, string? dataDirectory = null) =>
        _confiner.Plan(manifest, GetSandboxDirectory(manifest.PluginId), dataDirectory);

    /// <summary>
    /// <c>&lt;SandboxesDirectory&gt;/&lt;id&gt;</c>, a strict child of the sandboxes directory; throws
    /// <see cref="ArgumentException"/> for anything that is not a plugin id (<see cref="PluginDirectories"/>).
    /// </summary>
    public string GetSandboxDirectory(string pluginId)
    {
        string rootSandboxDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, _configService.Config.SandboxesDirectory));
        return PluginDirectories.ChildOf(rootSandboxDir, pluginId);
    }

    public void PurgeSandbox(string pluginId)
    {
        string? sandboxDir = null;
        try
        {
            sandboxDir = GetSandboxDirectory(pluginId);
            if (Directory.Exists(sandboxDir))
            {
                Directory.Delete(sandboxDir, recursive: true);
                _logger.LogInformation("Purged sandbox directory for plugin '{PluginId}'", PluginIds.Shown(pluginId));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to completely purge the sandbox directory of plugin '{PluginId}' ({Path})", PluginIds.Shown(pluginId), sandboxDir);
        }
    }

    /// <summary>
    /// Writes the bundle's files into the plugin's sandbox directory (refusing paths that escape it) and resolves
    /// the entrypoint inside it. On failure <see cref="PluginStaging.Error"/> holds the result to return.
    /// <para>
    /// The agent writes here with its own privileges, so nothing a previous run of the plugin left in the sandbox is
    /// trusted (review plugins-03: a confined plugin replaced a staged file with a link to <c>/etc/cron.d/...</c>, and the
    /// next staging wrote the signed content through it as root). The sandbox is deleted and created again for every
    /// start and execution: <see cref="Directory.Delete(string, bool)"/> does not recurse into a linked directory, and a
    /// link in place of the sandbox itself is removed as a link. Every directory on the way to a file is checked not to
    /// be a link or reparse point, and every file is created new (<see cref="FileMode.CreateNew"/> fails on any existing
    /// path, a link included). The confinement keeps the staged code read-only for the plugin.
    /// </para>
    /// </summary>
    public async Task<PluginStaging> StageAsync(PluginPackageBundle bundle)
    {
        var manifest = bundle.Manifest;
        string safePluginId = PluginIds.Shown(manifest.PluginId);
        string sandboxDir;
        try
        {
            sandboxDir = GetSandboxDirectory(manifest.PluginId);
        }
        catch (ArgumentException ex)
        {
            return new PluginStaging(string.Empty, string.Empty,
                new PluginExecutionResult(false, safePluginId, -1, string.Empty, ex.Message, true, ErrorCode.SandboxViolation));
        }

        PluginStaging Fail(string message, ErrorCode code) => new(sandboxDir, string.Empty,
            new PluginExecutionResult(false, safePluginId, -1, string.Empty, message, true, code));

        // Extract and verify files strictly inside sandbox root
        try
        {
            RecreateDirectory(sandboxDir);
            foreach (var file in bundle.Files)
            {
                string relativePath = file.Key.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                string targetPath = Path.GetFullPath(Path.Combine(sandboxDir, relativePath));

                // Anti-Stuxnet path containment verification
                if (!PathSanitizer.IsWithinRoot(targetPath, sandboxDir))
                {
                    _logger.LogWarning("Sandbox security violation: Plugin '{PluginId}' attempted path traversal to '{Target}'",
                        safePluginId, targetPath);
                    return Fail($"Sandbox violation: File path '{file.Key}' escapes sandbox root.", ErrorCode.SandboxViolation);
                }

                string? parentDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    CreateDirectoriesBelow(sandboxDir, parentDir);
                }

                var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                await using var stream = new FileStream(targetPath, create);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                await writer.WriteAsync(file.Value);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to materialize sandbox files for plugin '{PluginId}'", safePluginId);
            return Fail($"Failed to stage sandbox files: {ex.Message}", ErrorCode.InternalError);
        }

        string entrypointPath = Path.GetFullPath(Path.Combine(sandboxDir, manifest.Entrypoint));
        // An absolute or ../ entrypoint would start any program on the host instead of the staged files.
        if (!PathSanitizer.IsWithinRoot(entrypointPath, sandboxDir))
        {
            return Fail($"Sandbox violation: Entrypoint '{manifest.Entrypoint}' escapes sandbox root.", ErrorCode.SandboxViolation);
        }
        if (!File.Exists(entrypointPath))
        {
            return Fail($"Plugin entrypoint '{manifest.Entrypoint}' not found inside sandbox.", ErrorCode.PluginNotFound);
        }
        return new PluginStaging(sandboxDir, entrypointPath, null);
    }

    /// <summary>Whether <paramref name="path"/> is a symbolic link, a junction or another reparse point (not followed).</summary>
    internal static bool IsLink(string path)
    {
        FileSystemInfo info = new FileInfo(path);
        if (info.LinkTarget != null) return true;
        if (!info.Exists)
        {
            info = new DirectoryInfo(path);
            if (!info.Exists) return false;
        }
        return info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Deletes <paramref name="directory"/> without following links in it or in its place, and creates it empty.</summary>
    private static void RecreateDirectory(string directory)
    {
        if (IsLink(directory))
        {
            // A link where the directory belongs: remove the link, never what it points to.
            if (OperatingSystem.IsWindows() && Directory.Exists(directory)) Directory.Delete(directory);
            else File.Delete(directory);
        }
        else if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
        else if (File.Exists(directory))
        {
            File.Delete(directory);
        }
        Directory.CreateDirectory(directory);
        if (IsLink(directory)) throw new IOException($"'{directory}' became a link while it was created.");
    }

    /// <summary>Creates the directories from <paramref name="root"/> down to <paramref name="directory"/>, refusing any link on the way.</summary>
    private static void CreateDirectoriesBelow(string root, string directory)
    {
        string relative = Path.GetRelativePath(root, directory);
        if (relative == ".") return;
        string current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsLink(current)) throw new IOException($"'{current}' is a link; the sandbox is never written through a link.");
            Directory.CreateDirectory(current);
            if (IsLink(current)) throw new IOException($"'{current}' became a link while it was created.");
        }
    }

    /// <summary>Environment variables never passed to a plugin process (agent and backend secrets).</summary>
    public static readonly string[] ScrubbedEnvironmentVariables =
    {
        "HEIMDALL_AGENT_KEY", "HEIMDALL_MASTER_PRIVATE_KEY", "HEIMDALL_ENCRYPTION_KEY", "HEIMDALL_LOCAL_API_KEY",
        "HEIMDALL_EXTENSION_KEY", "HEIMDALL_TERMINAL_TOKEN"
    };

    /// <summary>
    /// Whether <paramref name="name"/> is never inherited by a plugin process: the agent's own secrets
    /// (<see cref="ScrubbedEnvironmentVariables"/>) and every Lua plugin secret (<c>HEIMDALL_PLUGIN_SECRET_*</c>). A
    /// process plugin gets back only the plugin secrets its granted <c>secret:&lt;name&gt;</c> capabilities name
    /// (<see cref="GrantSecrets"/>; security review r9 N2: every process plugin read every Lua plugin's secret).
    /// </summary>
    public static bool IsScrubbed(string name) =>
        Array.Exists(ScrubbedEnvironmentVariables, v => string.Equals(v, name, StringComparison.OrdinalIgnoreCase))
        || name.StartsWith(LuaPluginSecretProvider.Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes every <see cref="IsScrubbed"/> variable from <paramref name="environment"/>.</summary>
    public static void ScrubSecrets(IDictionary<string, string?> environment)
    {
        foreach (string name in environment.Keys.Where(IsScrubbed).ToList()) environment.Remove(name);
    }

    /// <summary>
    /// Sets <c>HEIMDALL_PLUGIN_SECRET_&lt;NAME&gt;</c> in <paramref name="environment"/> for each <c>secret:&lt;name&gt;</c>
    /// in <paramref name="grantedCapabilities"/> (declared by the signed manifest and allowed by the agent's policy) whose
    /// variable is set in the agent's environment. Only explicit names count: <c>*</c> or an unscoped <c>secret</c> grants none.
    /// </summary>
    public static void GrantSecrets(IDictionary<string, string?> environment, IEnumerable<string> grantedCapabilities, Func<string, string?>? getEnvironmentVariable = null)
    {
        var read = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        foreach (string capability in grantedCapabilities)
        {
            var (name, scope) = PluginCapabilityNames.Parse(capability);
            if (name != PluginCapabilityNames.Secret || string.IsNullOrWhiteSpace(scope)) continue;
            if (LuaPluginSecretProvider.VariableFor(scope) is not { } variable) continue;
            string? value = read(variable);
            if (!string.IsNullOrWhiteSpace(value)) environment[variable] = value.Trim();
        }
    }

    /// <summary>
    /// The process start info for a staged plugin: interpreter by entrypoint type, sanitized arguments, secrets
    /// scrubbed from the environment, <c>HEIMDALL_SANDBOXED</c> / <c>HEIMDALL_PLUGIN_ID</c> set.
    /// </summary>
    public ProcessStartInfo CreateStartInfo(PluginManifest manifest, string sandboxDir, string entrypointPath, string[]? arguments)
    {
        string safePluginId = PluginIds.Canonicalize(manifest.PluginId) ?? StringSanitizer.ToSafeToken(manifest.PluginId);
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = sandboxDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (manifest.Entrypoint.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "python.exe" : "python3";
            startInfo.ArgumentList.Add(entrypointPath);
        }
        else if (manifest.Entrypoint.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = "/bin/bash";
            startInfo.ArgumentList.Add(entrypointPath);
        }
        else
        {
            startInfo.FileName = entrypointPath;
        }

        if (arguments != null)
        {
            foreach (var arg in arguments)
            {
                if (CommandSanitizer.IsSafeCommandString(arg, out _))
                {
                    startInfo.ArgumentList.Add(arg);
                }
            }
        }

        // Secret scrubbing: the agent's keys and every plugin secret; a runtime adds back what the plugin was granted.
        ScrubSecrets(startInfo.Environment);
        startInfo.Environment["HEIMDALL_SANDBOXED"] = "true";
        startInfo.Environment["HEIMDALL_PLUGIN_ID"] = safePluginId;
        return startInfo;
    }

    public async Task<PluginExecutionResult> ExecuteSandboxedAsync(PluginPackageBundle bundle, string[]? arguments = null)
    {
        var manifest = bundle.Manifest;
        string safePluginId = PluginIds.Shown(manifest.PluginId);

        // An unsigned plugin runs only in plugin dev mode: dev builds, Development / Test or the local switch, never
        // Production (review plugins-02: every environment but Production used to run them, Staging included).
        if (!manifest.IsSigned && !UnsignedPluginsMayRun)
        {
            _logger.LogWarning("Security violation: Rejected unsigned plugin '{PluginId}' outside plugin dev mode.", safePluginId);
            return new PluginExecutionResult(
                Success: false,
                PluginId: safePluginId,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: "Security violation: unsigned plugins run only in plugin dev mode (a development build in the Development or Test environment).",
                IsSandboxed: false,
                ErrorCode: ErrorCode.PluginSignatureInvalid);
        }

        // One execution of a plugin at a time: the next one rebuilds the sandbox the running one works in.
        var gate = _executionGates.GetOrAdd(PluginIds.Canonicalize(manifest.PluginId) ?? safePluginId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0))
        {
            return new PluginExecutionResult(false, safePluginId, -1, string.Empty,
                $"Plugin '{safePluginId}' is already running; run it again once that execution has finished.", false, ErrorCode.PluginExecutionDenied);
        }
        try
        {
            return await ExecuteStagedAsync(bundle, safePluginId, arguments);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Characters of each output stream of a command plugin that are kept (64 Ki); the rest is read and discarded.</summary>
    public const int MaxOutputChars = 64 * 1024;

    /// <summary>
    /// Reads <paramref name="reader"/> to its end, keeping at most <paramref name="max"/> characters (the rest is drained,
    /// so the plugin never blocks on a full pipe) and saying how much was cut.
    /// </summary>
    internal static async Task<string> ReadCappedAsync(TextReader reader, int max, CancellationToken cancellationToken)
    {
        var kept = new StringBuilder();
        var buffer = new char[8192];
        long cut = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            int keep = Math.Max(0, Math.Min(read, max - kept.Length));
            if (keep > 0) kept.Append(buffer, 0, keep);
            cut += read - keep;
        }
        if (cut > 0) kept.Append(System.Globalization.CultureInfo.InvariantCulture, $"\n[output cut: {cut} more characters were not kept]");
        return kept.ToString();
    }

    /// <summary>Kills the process tree, else the root process; never throws (it runs on the timeout's timer thread).</summary>
    private void KillTree(Process process, string pluginId) =>
        PluginProcessKill.Kill(process, ex => _logger.LogWarning(ex, "Could not stop the whole process tree of plugin '{PluginId}'", pluginId));

    private async Task<PluginExecutionResult> ExecuteStagedAsync(PluginPackageBundle bundle, string safePluginId, string[]? arguments)
    {
        var manifest = bundle.Manifest;
        var staged = await StageAsync(bundle);
        if (staged.Error != null) return staged.Error;
        var confinement = Confine(manifest, CreateStartInfo(manifest, staged.SandboxDirectory, staged.EntrypointPath, arguments), staged.SandboxDirectory, null);
        if (confinement.Plan.Refusal is { } refusal)
        {
            _logger.LogWarning("Plugin '{PluginId}' not started: {Reason}", safePluginId, refusal);
            return new PluginExecutionResult(
                Success: false,
                PluginId: safePluginId,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: "Confinement: " + refusal,
                IsSandboxed: false,
                ErrorCode: ErrorCode.PluginExecutionDenied);
        }
        if (confinement.Plan.UnconfinedByPolicy)
        {
            _logger.LogWarning("Plugin '{PluginId}' runs without its declared confinement '{Level}' (AllowUnconfinedPlugins)", safePluginId, confinement.Plan.Level);
        }
        var startInfo = confinement.StartInfo;

        int timeoutMs = _configService.Config.PluginExecutionTimeoutSeconds * 1000;
        using var cts = new CancellationTokenSource(timeoutMs);

        try
        {
            confinement.StopLeftoverUnit();
            using var process = new Process { StartInfo = startInfo };
            process.Start();
            IDisposable confinedHandle;
            try
            {
                confinedHandle = confinement.Attach(process.Id);
            }
            catch
            {
                // Review plugins-08: a process the agent could not place in its Job object must not keep running
                // outside it (no kill on close, no limits, no timeout).
                KillTree(process, safePluginId);
                throw;
            }
            using var confined = confinedHandle;
            // A timed-out plugin is stopped, not left running with the agent's privileges.
            using var killOnTimeout = cts.Token.Register(() => KillTree(process, safePluginId));

            // Review plugins-20: the whole output used to be kept, returned as the command result and logged.
            var stdoutTask = ReadCappedAsync(process.StandardOutput, MaxOutputChars, cts.Token);
            var stderrTask = ReadCappedAsync(process.StandardError, MaxOutputChars, cts.Token);

            await process.WaitForExitAsync(cts.Token);

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            _logger.LogInformation("Sandboxed plugin '{PluginId}' completed with exit code {ExitCode}",
                safePluginId, process.ExitCode);

            return new PluginExecutionResult(
                Success: process.ExitCode == 0,
                PluginId: safePluginId,
                ExitCode: process.ExitCode,
                StandardOutput: stdout,
                StandardError: stderr,
                IsSandboxed: true,
                ErrorCode: process.ExitCode == 0 ? ErrorCode.None : ErrorCode.InternalError);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Sandboxed plugin '{PluginId}' timed out after {Timeout}s",
                safePluginId, _configService.Config.PluginExecutionTimeoutSeconds);
            return new PluginExecutionResult(
                Success: false,
                PluginId: safePluginId,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: $"Plugin execution exceeded timeout of {_configService.Config.PluginExecutionTimeoutSeconds} seconds.",
                IsSandboxed: true,
                ErrorCode: ErrorCode.InternalError);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error executing sandboxed plugin '{PluginId}'", safePluginId);
            return new PluginExecutionResult(
                Success: false,
                PluginId: safePluginId,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: ex.Message,
                IsSandboxed: true,
                ErrorCode: ErrorCode.InternalError);
        }
    }
}

/// <summary>Outcome of <see cref="PluginSandboxService.StageAsync"/>.</summary>
public sealed record PluginStaging(string SandboxDirectory, string EntrypointPath, PluginExecutionResult? Error);
