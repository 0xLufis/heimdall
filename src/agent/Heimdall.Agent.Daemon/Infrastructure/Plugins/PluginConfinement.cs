namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Heimdall.Contracts.Plugins;

/// <summary>An account of this host (user database entry): confined Linux plugins run as <see cref="PluginConfinementHost.PluginAccountName"/>.</summary>
public sealed record PluginAccount(string Name, int Uid, int Gid);

/// <summary>What the host offers for confining a process (probed once; injectable for tests).</summary>
/// <param name="Account">
/// Linux: the unprivileged account confined plugins run as (<see cref="PluginAccountName"/>), or null when it does not
/// exist; confinement is then refused.
/// </param>
public sealed record PluginConfinementHost(string Os, bool IsRoot, bool HasSystemd, string? SystemdRunPath, PluginAccount? Account = null)
{
    public const string Linux = "Linux";
    public const string Windows = "Windows";

    /// <summary>
    /// The system account every confined Linux plugin runs as (<c>User=</c> / <c>Group=</c> of its transient unit). The
    /// installers create it (<c>packaging/agent/install-service.sh</c>, the package's sysusers.d entry); operators grant it
    /// the paths a plugin's <c>fs.read</c> / <c>fs.write</c> scopes name.
    /// </summary>
    public const string PluginAccountName = PluginConfinementLevels.LinuxAccount;

    public static PluginConfinementHost Detect()
    {
        if (OperatingSystem.IsWindows()) return new PluginConfinementHost(Windows, false, false, null);
        if (!OperatingSystem.IsLinux()) return new PluginConfinementHost(RuntimeInformation.OSDescription, false, false, null);
        string? systemdRun = new[] { "/usr/bin/systemd-run", "/bin/systemd-run" }.FirstOrDefault(File.Exists);
        bool root = string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
        return new PluginConfinementHost(Linux, root, Directory.Exists("/run/systemd/system"), systemdRun,
            root ? LookUpAccount(PluginAccountName) : null);
    }

    /// <summary>The account <paramref name="name"/> from the user database (<c>getent passwd</c>, else <c>/etc/passwd</c>), or null.</summary>
    public static PluginAccount? LookUpAccount(string name)
    {
        try
        {
            var getent = new ProcessStartInfo("getent") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            getent.ArgumentList.Add("passwd");
            getent.ArgumentList.Add(name);
            using var process = Process.Start(getent);
            if (process != null)
            {
                string output = process.StandardOutput.ReadToEnd();
                if (process.WaitForExit(5000) && ParsePasswd(output, name) is { } account) return account;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // No getent: fall back to the passwd file.
        }
        try
        {
            return File.Exists("/etc/passwd") ? ParsePasswd(File.ReadAllText("/etc/passwd"), name) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The entry of <paramref name="name"/> in passwd-format text (<c>name:x:uid:gid:...</c>), or null.</summary>
    public static PluginAccount? ParsePasswd(string passwd, string name)
    {
        foreach (var line in passwd.Split('\n'))
        {
            var fields = line.Trim().Split(':');
            if (fields.Length >= 4 && string.Equals(fields[0], name, StringComparison.Ordinal)
                && int.TryParse(fields[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int uid)
                && int.TryParse(fields[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int gid)
                && uid > 0)
            {
                return new PluginAccount(name, uid, gid);
            }
        }
        return null;
    }
}

/// <summary>Limits of the Windows Job object a plugin's process is placed in.</summary>
public sealed record PluginJobLimits(bool KillOnJobClose, int? ActiveProcessLimit, bool DieOnUnhandledException, bool RestrictUi);

/// <summary>
/// How one plugin process is confined on this host: the mechanism, its settings, what stays unenforced, or why the
/// plugin must not be started (<see cref="Refusal"/>).
/// </summary>
public sealed record PluginConfinementPlan
{
    /// <summary>Effective level of the manifest (<see cref="PluginConfinementLevels"/>).</summary>
    public string Level { get; init; } = PluginConfinementLevels.Default;
    /// <summary><c>systemd-run</c>, <c>job-object</c> or <c>none</c>.</summary>
    public string Mechanism { get; init; } = "none";
    /// <summary>The declared confinement is in force for the process.</summary>
    public bool Applied { get; init; }
    /// <summary>The plugin runs without (complete) confinement because the agent's policy allows it.</summary>
    public bool UnconfinedByPolicy { get; init; }
    /// <summary>Why the process must not be started; null = start it.</summary>
    public string? Refusal { get; init; }
    /// <summary>systemd unit properties (<c>Key=Value</c>), in the order they are passed.</summary>
    public IReadOnlyList<string> SystemdProperties { get; init; } = Array.Empty<string>();
    /// <summary>Transient unit name (so the unit can be stopped when the launcher is killed).</summary>
    public string? UnitName { get; init; }
    /// <summary>
    /// Linux: the unprivileged account the process runs as. Its data directory and configuration file are handed to this
    /// account before the start (<see cref="PluginConfinement.HandOverDataDirectory"/>).
    /// </summary>
    public PluginAccount? RunAs { get; init; }
    public PluginJobLimits? Job { get; init; }
    /// <summary>Parts of the declared confinement this mechanism cannot enforce.</summary>
    public IReadOnlyList<string> NotEnforced { get; init; } = Array.Empty<string>();

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["level"] = Level,
            ["mechanism"] = Mechanism,
            ["applied"] = Applied,
            ["unconfinedByPolicy"] = UnconfinedByPolicy
        };
        if (RunAs != null) json["account"] = RunAs.Name;
        if (SystemdProperties.Count > 0) json["properties"] = new JsonArray(SystemdProperties.Select(p => (JsonNode)p).ToArray());
        if (Job != null)
        {
            json["job"] = new JsonObject
            {
                ["killOnJobClose"] = Job.KillOnJobClose,
                ["activeProcessLimit"] = Job.ActiveProcessLimit,
                ["dieOnUnhandledException"] = Job.DieOnUnhandledException,
                ["restrictUi"] = Job.RestrictUi
            };
        }
        if (NotEnforced.Count > 0) json["notEnforced"] = new JsonArray(NotEnforced.Select(p => (JsonNode)p).ToArray());
        if (Refusal != null) json["refusal"] = Refusal;
        return json;
    }
}

/// <summary>
/// Turns a manifest's confinement level and capabilities into the OS settings of this host. Pure: no process is
/// started here, so every level and capability combination is unit-tested.
/// <para>
/// Linux: a transient systemd service (<c>systemd-run</c>; the agent runs as root) running as the unprivileged account
/// <see cref="PluginConfinementHost.PluginAccountName"/> (refused when the account does not exist), with an empty
/// capability bounding set; the plugin sees only its own data directory of the agent's plugin tree (an empty read-only
/// file system with that directory bound in), and its staged code read-only. <c>standard</c>: <c>NoNewPrivileges</c>,
/// <c>ProtectSystem=full</c>, <c>ProtectHome=read-only</c>, <c>PrivateTmp</c>, kernel tunables / modules / control
/// groups protected, and a system call filter refusing (EPERM) mount, privileged, clock, module, raw I/O, reboot and swap
/// calls. <c>strict</c>: <c>ProtectSystem=strict</c> with <c>ReadWritePaths</c> for its <c>fs.write</c> scopes,
/// <c>ProtectHome=tmpfs</c> with the declared paths below a home bound back in, <c>PrivateDevices</c>, restricted
/// namespaces and address families and the <c>@system-service</c> system call filter. "No further processes" is not
/// enforced on Linux (an interpreter forks to start), which the plan reports.
/// Both levels: <c>IPAddressDeny=any</c> without <c>network</c>, with <c>IPAddressAllow=localhost</c> for
/// <c>network.loopback</c> / <c>localapi</c>.
/// </para>
/// <para>
/// Windows: a Job object (kill on close, die on unhandled exception; <c>strict</c>: one process unless
/// <c>process</c> is declared, UI restrictions unless <c>display</c>). A Job object cannot restrict the network or
/// the file system: <c>strict</c>, and <c>standard</c> where it limits the network, are therefore not applicable on
/// Windows and are refused unless the agent allows unconfined plugins. Enforcing them needs the plugin to run under
/// a dedicated low-privilege account (file-system ACLs, a per-account firewall rule) or in an AppContainer
/// (capability SIDs for network, explicit ACL grants for its directories), which the agent does not set up yet.
/// </para>
/// </summary>
public static class PluginConfinementPlanner
{
    /// <param name="allowUnconfined">The agent's own policy (<c>AllowUnconfinedPlugins</c>): run <c>none</c>, and run plugins whose confinement this host cannot apply.</param>
    public static PluginConfinementPlan Plan(PluginManifest manifest, PluginConfinementHost host, bool allowUnconfined, string sandboxDirectory, string? dataDirectory)
    {
        string level = PluginConfinementLevels.Effective(manifest);
        var summary = PluginConfinementSummary.Of(manifest);

        if (level == PluginConfinementLevels.None)
        {
            return allowUnconfined
                ? new PluginConfinementPlan { Level = level, UnconfinedByPolicy = true }
                : new PluginConfinementPlan
                {
                    Level = level,
                    Refusal = "The plugin declares confinement 'none', which this agent does not allow (AllowUnconfinedPlugins is off)."
                };
        }

        PluginConfinementPlan plan = host.Os switch
        {
            PluginConfinementHost.Linux => PlanLinux(manifest, summary, host, sandboxDirectory, dataDirectory),
            PluginConfinementHost.Windows => PlanWindows(summary),
            _ => new PluginConfinementPlan { Level = level, Refusal = $"Process confinement is not implemented for {host.Os}." }
        };
        if (plan.Refusal == null || !allowUnconfined) return plan;
        // The host cannot apply it, and the agent's policy accepts that: run with what can be applied, and say so.
        return plan with
        {
            Refusal = null,
            Applied = false,
            UnconfinedByPolicy = true,
            NotEnforced = plan.NotEnforced.Append(plan.Refusal).ToList(),
            SystemdProperties = Array.Empty<string>(),
            UnitName = null,
            Mechanism = plan.Job != null ? plan.Mechanism : "none"
        };
    }

    private static PluginConfinementPlan PlanLinux(PluginManifest manifest, PluginConfinementSummary summary, PluginConfinementHost host, string sandboxDirectory, string? dataDirectory)
    {
        if (!host.HasSystemd || host.SystemdRunPath == null)
        {
            return new PluginConfinementPlan { Level = summary.Level, Refusal = $"Confinement '{summary.Level}' needs systemd-run, which this host does not have." };
        }
        if (!host.IsRoot)
        {
            return new PluginConfinementPlan
            {
                Level = summary.Level,
                Refusal = $"Confinement '{summary.Level}' needs the agent to run as root: it starts the plugin as a transient system service " +
                          $"running as the account '{PluginConfinementHost.PluginAccountName}', which an unprivileged agent (such as the packaged unit's " +
                          "'heimdall-agent') cannot create. Run the agent as root, or set AllowUnconfinedPlugins in agent.json to run plugins unconfined as the agent's account."
            };
        }
        if (host.Account is not { } account)
        {
            return new PluginConfinementPlan
            {
                Level = summary.Level,
                Refusal = $"Confinement '{summary.Level}' runs the plugin as the unprivileged account '{PluginConfinementHost.PluginAccountName}', " +
                          $"which does not exist on this host. Create it (useradd --system --no-create-home --shell /usr/sbin/nologin {PluginConfinementHost.PluginAccountName}) and restart the agent."
            };
        }

        bool strict = summary.Level == PluginConfinementLevels.Strict;
        var properties = new List<string>
        {
            // Never root (review plugins-04): as root, the plugin could undo ProtectSystem / ReadWritePaths and the cgroup
            // network filter with mount(2) or by leaving its cgroup, or ask systemd for an unconfined unit.
            $"User={account.Name}",
            $"Group={account.Name}",
            "NoNewPrivileges=yes",
            "PrivateTmp=yes",
            "ProtectKernelTunables=yes",
            "ProtectKernelModules=yes",
            "ProtectControlGroups=yes",
            "RestrictSUIDSGID=yes",
            "LockPersonality=yes"
        };

        // The plugin writes its data directory; the sandbox holds the code the agent staged, which the plugin reads and
        // runs but must not change (review plugins-03: the agent writes the sandbox with its own privileges).
        // Every plugin runs as the same account, so each one sees only its own data directory of the agent's plugin tree
        // (another plugin's configuration file holds that plugin's secrets): the tree is replaced by an empty read-only
        // file system with the plugin's data directory bound back in.
        string? dataTree = PluginDirectories.TreeOfDataDirectory(dataDirectory);
        var own = new[] { dataDirectory }.Where(p => !string.IsNullOrWhiteSpace(p) && dataTree == null).Select(p => p!).ToList();
        string? sandbox = string.IsNullOrWhiteSpace(sandboxDirectory) ? null : sandboxDirectory;
        var write = summary.WritablePaths.Where(p => p != "*" && p.StartsWith('/')).ToList();
        var read = summary.ReadOnlyPaths.Where(p => p != "*" && p.StartsWith('/')).ToList();
        bool writeAnywhere = summary.WritablePaths.Contains("*");
        bool readAnywhere = summary.ReadOnlyPaths.Contains("*");

        // systemd reads path lists split on whitespace (BindPaths also on ':'), with quotes, escapes and specifiers
        // (review plugins-22: "fs.write:/data /etc" made /etc writable). Every path is written quoted when it has a space,
        // and a path with a character a unit property cannot carry as written is not passed at all: the plugin is refused.
        string? unexpressible = own.Concat(write).Concat(read)
            .Concat(new[] { sandbox, dataTree, dataDirectory }.Where(p => p != null).Select(p => p!))
            .FirstOrDefault(p => SystemdPath(p) == null);
        if (unexpressible != null)
        {
            return new PluginConfinementPlan
            {
                Level = summary.Level,
                Refusal = $"Confinement '{summary.Level}' cannot pass the path '{unexpressible}' to systemd (quotes, backslashes, ':', '%', control characters)."
            };
        }

        if (strict && !writeAnywhere)
        {
            properties.Add("ProtectSystem=strict");
            foreach (var path in own.Concat(write).Distinct(StringComparer.Ordinal)) properties.Add($"ReadWritePaths={SystemdPath(path)}");
        }
        else
        {
            // 'standard', and 'strict' with an unscoped fs.write (anywhere the account may write): /usr, /boot, /efi and /etc stay read-only.
            properties.Add("ProtectSystem=full");
        }

        bool homesHidden = strict && !readAnywhere && !writeAnywhere;
        if (homesHidden)
        {
            // Homes are hidden; what the plugin declared below one is bound back in.
            properties.Add("ProtectHome=tmpfs");
            var readBelowHome = read.Where(IsBelowHome).Except(write, StringComparer.Ordinal).ToList();
            if (sandbox != null && IsBelowHome(sandbox)) readBelowHome.Add(sandbox);
            foreach (var path in readBelowHome.Distinct(StringComparer.Ordinal)) properties.Add($"BindReadOnlyPaths={SystemdPath(path)}");
            foreach (var path in own.Concat(write).Where(IsBelowHome).Distinct(StringComparer.Ordinal)) properties.Add($"BindPaths={SystemdPath(path)}");
        }
        else
        {
            properties.Add("ProtectHome=read-only");
            foreach (var path in own.Concat(write).Where(IsBelowHome).Distinct(StringComparer.Ordinal)) properties.Add($"ReadWritePaths={SystemdPath(path)}");
        }
        if (sandbox != null && !(homesHidden && IsBelowHome(sandbox))) properties.Add($"ReadOnlyPaths={SystemdPath(sandbox)}");
        if (dataTree != null)
        {
            properties.Add($"TemporaryFileSystem={SystemdPath(dataTree)}:ro");
            properties.Add($"BindPaths={SystemdPath(dataDirectory!)}");
        }

        // No capabilities at either level, and the system calls that change mounts, privileges or the kernel are refused.
        properties.Add("CapabilityBoundingSet=");
        if (strict)
        {
            properties.Add("PrivateDevices=yes");
            properties.Add("ProtectKernelLogs=yes");
            properties.Add("ProtectClock=yes");
            properties.Add("ProtectHostname=yes");
            properties.Add("RestrictNamespaces=yes");
            properties.Add("RestrictRealtime=yes");
            properties.Add("SystemCallFilter=@system-service");
        }
        else
        {
            properties.Add("SystemCallFilter=~@clock @cpu-emulation @debug @module @mount @obsolete @privileged @raw-io @reboot @swap");
            // A refused call fails with EPERM instead of killing the process: 'standard' is the compatible default.
            properties.Add("SystemCallErrorNumber=EPERM");
        }
        properties.Add("SystemCallArchitectures=native");

        switch (summary.Network)
        {
            case "unrestricted":
                break;
            case "loopback":
                properties.Add("IPAddressDeny=any");
                properties.Add("IPAddressAllow=localhost");
                if (strict) properties.Add("RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6");
                break;
            default:
                properties.Add("IPAddressDeny=any");
                properties.Add(strict ? "PrivateNetwork=yes" : "RestrictAddressFamilies=AF_UNIX");
                break;
        }

        var notEnforced = new List<string>();
        if (strict && !summary.MayStartProcesses)
            notEnforced.Add("'May not start further processes' is not enforced on Linux (the interpreter itself needs to fork); namespaces, capabilities and system calls are restricted instead.");

        return new PluginConfinementPlan
        {
            Level = summary.Level,
            Mechanism = "systemd-run",
            Applied = true,
            RunAs = account,
            SystemdProperties = properties,
            // One name per plugin (review main-22: a random name per start left the unit of a crashed agent running next to
            // the restarted agent's new one); a leftover of that name is stopped before every start.
            UnitName = UnitNameFor(manifest.PluginId),
            NotEnforced = notEnforced
        };
    }

    private static PluginConfinementPlan PlanWindows(PluginConfinementSummary summary)
    {
        bool strict = summary.Level == PluginConfinementLevels.Strict;
        var job = new PluginJobLimits(
            KillOnJobClose: true,
            ActiveProcessLimit: strict && !summary.MayStartProcesses ? 1 : null,
            DieOnUnhandledException: true,
            RestrictUi: strict && !summary.MayShowWindows);

        var missing = new List<string>();
        if (summary.Network != "unrestricted")
            missing.Add($"network '{summary.Network}' (a Job object cannot limit the network: needs a low-privilege account with a firewall rule, or an AppContainer without the internetClient capability)");
        if (strict)
            missing.Add("a read-only file system outside the plugin's directories (a Job object cannot limit the file system: needs a low-privilege account with ACLs, or an AppContainer)");

        var plan = new PluginConfinementPlan { Level = summary.Level, Mechanism = "job-object", Job = job, NotEnforced = missing };
        return missing.Count == 0
            ? plan with { Applied = true }
            : plan with { Refusal = $"Confinement '{summary.Level}' cannot be applied on Windows yet: {string.Join("; ", missing)}." };
    }

    private static bool IsBelowHome(string path) =>
        path == "/home" || path.StartsWith("/home/", StringComparison.Ordinal) || path == "/root" || path.StartsWith("/root/", StringComparison.Ordinal)
        || path.StartsWith("/run/user/", StringComparison.Ordinal);

    /// <summary>
    /// A path as an entry of a systemd path-list property: as is, or in double quotes when it contains a space; null when
    /// systemd would read it differently from what it says (quotes, a backslash escape, ':' which separates bind
    /// source and destination, a '%' specifier, other whitespace or control characters).
    /// </summary>
    public static string? SystemdPath(string path)
    {
        if (path.Length == 0 || path.Any(c => char.IsControl(c) || c is '"' or '\'' or '\\' or ':' or '%' || (char.IsWhiteSpace(c) && c != ' '))) return null;
        return path.Contains(' ', StringComparison.Ordinal) ? "\"" + path + "\"" : path;
    }

    /// <summary>The transient unit of a plugin: <c>heimdall-plugin-&lt;id&gt;</c> (plugin ids are valid unit name characters).</summary>
    public static string UnitNameFor(string pluginId)
    {
        string id = PluginIds.Canonicalize(pluginId)
            ?? new string(pluginId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(PluginIds.MaxLength).ToArray());
        return "heimdall-plugin-" + (id.Length == 0 ? "plugin" : id);
    }

    /// <summary>
    /// The start info that runs <paramref name="startInfo"/> inside the plan's transient systemd service. The
    /// environment is passed by name (<c>--setenv=NAME</c>), so values (the extension key) never appear on a command line.
    /// </summary>
    public static ProcessStartInfo WrapWithSystemdRun(ProcessStartInfo startInfo, PluginConfinementPlan plan, string systemdRunPath)
    {
        var wrapped = new ProcessStartInfo
        {
            FileName = systemdRunPath,
            WorkingDirectory = startInfo.WorkingDirectory,
            RedirectStandardOutput = startInfo.RedirectStandardOutput,
            RedirectStandardError = startInfo.RedirectStandardError,
            UseShellExecute = false,
            CreateNoWindow = startInfo.CreateNoWindow
        };
        wrapped.ArgumentList.Add("--quiet");
        wrapped.ArgumentList.Add("--collect");
        wrapped.ArgumentList.Add("--wait");
        wrapped.ArgumentList.Add("--pipe");
        wrapped.ArgumentList.Add("--service-type=exec");
        if (plan.UnitName != null) wrapped.ArgumentList.Add($"--unit={plan.UnitName}");
        if (!string.IsNullOrEmpty(startInfo.WorkingDirectory)) wrapped.ArgumentList.Add($"--working-directory={startInfo.WorkingDirectory}");
        foreach (var property in plan.SystemdProperties)
        {
            wrapped.ArgumentList.Add("-p");
            wrapped.ArgumentList.Add(property);
        }
        wrapped.Environment.Clear();
        foreach (var (name, value) in startInfo.Environment)
        {
            if (value == null || name.Contains('=')) continue;
            wrapped.Environment[name] = value;
            wrapped.ArgumentList.Add($"--setenv={name}");
        }
        wrapped.ArgumentList.Add("--");
        wrapped.ArgumentList.Add(startInfo.FileName);
        foreach (var argument in startInfo.ArgumentList) wrapped.ArgumentList.Add(argument);
        return wrapped;
    }
}

/// <summary>A plugin process about to be started with its confinement: the (possibly wrapped) start info and what to do once it runs.</summary>
public sealed class PluginConfinement
{
    public required PluginConfinementPlan Plan { get; init; }
    public required ProcessStartInfo StartInfo { get; init; }

    /// <summary>Hands files to the account the plugin runs as (<see cref="HandOverDataDirectory"/>).</summary>
    public IPluginFileOwnership? Ownership { get; init; }

    /// <summary>Stops the plan's transient unit (<see cref="StopLeftoverUnit"/>, and after the run).</summary>
    public IPluginUnitControl? Units { get; init; }

    /// <summary>Places a started process in a Job object with the plan's limits (Windows; null elsewhere).</summary>
    public Func<int, PluginJobLimits, IDisposable>? AssignJob { get; init; }

    /// <summary>
    /// Before the start: stops a unit of the plugin's name that is still running, e.g. left by an agent that crashed or
    /// was killed (its systemd-run client died with it, the service did not), so the plugin never runs twice and the
    /// name is free for this start. No-op without a transient unit.
    /// </summary>
    public void StopLeftoverUnit()
    {
        if (Plan is { Applied: true, UnitName: { } unit } && Units != null) Units.Stop(unit, wait: true);
    }

    /// <summary>Stops the plan's transient unit without waiting (a plugin that did not end when it was stopped).</summary>
    public void StopUnitNow()
    {
        if (Plan is { Applied: true, UnitName: { } unit } && Units != null) Units.Stop(unit, wait: false);
    }

    /// <summary>
    /// Before the start, for a plan that runs the plugin as an account of its own (<see cref="PluginConfinementPlan.RunAs"/>,
    /// Linux): makes the plugin's data directory and the files the agent wrote there (its configuration file) that
    /// account's, so the unprivileged plugin can read its configuration and write its data. No-op otherwise.
    /// </summary>
    public void HandOverDataDirectory(string dataDirectory, params string[] files)
    {
        if (Plan is not { Applied: true, RunAs: { } account } || Ownership == null) return;
        Ownership.HandOver(account, dataDirectory, files);
    }

    /// <summary>
    /// Call with the started process: on Windows places it in the Job object. The returned handle keeps the
    /// confinement alive; dispose it when the process is gone (closing the job kills what is left in it).
    /// </summary>
    public IDisposable Attach(int processId)
    {
        if (Plan.Job != null && AssignJob != null) return AssignJob(processId, Plan.Job);
        return new SystemdUnitStop(Plan.UnitName, Units);
    }

    /// <summary>Stops the transient unit when the launcher is disposed: killing <c>systemd-run</c> alone would leave the service running.</summary>
    private sealed class SystemdUnitStop : IDisposable
    {
        private readonly string? _unit;
        private readonly IPluginUnitControl? _units;

        public SystemdUnitStop(string? unit, IPluginUnitControl? units)
        {
            _unit = unit;
            _units = units;
        }

        public void Dispose()
        {
            if (_unit != null) _units?.Stop(_unit, wait: false);
        }
    }
}

/// <summary>Stops a plugin's transient systemd unit.</summary>
public interface IPluginUnitControl
{
    /// <summary>Stops <paramref name="unitName"/> (no <c>.service</c> suffix); with <paramref name="wait"/>, until it has stopped. Never throws.</summary>
    void Stop(string unitName, bool wait);
}

/// <summary><c>systemctl stop</c> (Linux; a unit that does not exist is fine).</summary>
public sealed class SystemctlUnitControl : IPluginUnitControl
{
    public void Stop(string unitName, bool wait)
    {
        // Only a root agent creates plugin units; anyone else would only ask polkit for a unit it cannot own.
        if (!OperatingSystem.IsLinux() || !string.Equals(Environment.UserName, "root", StringComparison.Ordinal)) return;
        try
        {
            var stop = new ProcessStartInfo("systemctl") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            stop.ArgumentList.Add("stop");
            if (!wait) stop.ArgumentList.Add("--no-block");
            stop.ArgumentList.Add(unitName + ".service");
            using var process = Process.Start(stop);
            if (process != null && !process.WaitForExit(wait ? 30_000 : 5_000)) process.Kill();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // systemctl missing or the unit already gone: nothing left to stop.
        }
    }
}

/// <summary>Builds the confinement of a plugin process for this host and the agent's policy.</summary>
public sealed class PluginConfiner
{
    private readonly PluginConfinementHost _host;
    private readonly Func<bool> _allowUnconfined;
    private readonly IPluginFileOwnership _ownership;
    private readonly IPluginUnitControl _units;
    private readonly Func<int, PluginJobLimits, IDisposable>? _assignJob;

    public PluginConfiner(Func<bool> allowUnconfined, PluginConfinementHost? host = null, IPluginFileOwnership? ownership = null, IPluginUnitControl? units = null,
        Func<int, PluginJobLimits, IDisposable>? assignJob = null)
    {
        _allowUnconfined = allowUnconfined;
        _host = host ?? PluginConfinementHost.Detect();
        _ownership = ownership ?? new UnixPluginFileOwnership();
        _units = units ?? new SystemctlUnitControl();
        _assignJob = assignJob ?? (OperatingSystem.IsWindows()
            ? (processId, limits) => OperatingSystem.IsWindows() ? WindowsJobObject.Assign(processId, limits) : throw new PlatformNotSupportedException()
            : null);
    }

    public PluginConfinementPlan Plan(PluginManifest manifest, string sandboxDirectory, string? dataDirectory) =>
        PluginConfinementPlanner.Plan(manifest, _host, _allowUnconfined(), sandboxDirectory, dataDirectory);

    /// <summary>The start info to launch and the plan; a plan with a <see cref="PluginConfinementPlan.Refusal"/> must not be launched.</summary>
    public PluginConfinement Confine(PluginManifest manifest, ProcessStartInfo startInfo, string sandboxDirectory, string? dataDirectory)
    {
        var plan = Plan(manifest, sandboxDirectory, dataDirectory);
        var effective = plan is { Refusal: null, Mechanism: "systemd-run", Applied: true } && _host.SystemdRunPath != null
            ? PluginConfinementPlanner.WrapWithSystemdRun(startInfo, plan, _host.SystemdRunPath)
            : startInfo;
        return new PluginConfinement { Plan = plan, StartInfo = effective, Ownership = _ownership, Units = _units, AssignJob = _assignJob };
    }
}

/// <summary>Gives a confined plugin's data directory to the account the plugin runs as.</summary>
public interface IPluginFileOwnership
{
    /// <summary>Makes <paramref name="directory"/> and <paramref name="files"/> (paths inside it) owned by <paramref name="account"/>.</summary>
    void HandOver(PluginAccount account, string directory, IReadOnlyList<string> files);
}

/// <summary>
/// <c>lchown(2)</c>: the data directory (mode 0700) and the files named become the plugin account's. A link is never
/// followed (<c>lchown</c> changes a link itself, and the walk does not descend into one). What the directory held before
/// it first belonged to the account (it was the agent's while plugins ran as root) is handed over too, once: the agent
/// records the account in <c>.data-owner</c> next to the data directory, in the plugin's own directory, which the plugin
/// cannot write, so later starts never walk a tree the plugin could have changed.
/// </summary>
public sealed class UnixPluginFileOwnership : IPluginFileOwnership
{
    public const string MarkerFileName = ".data-owner";

    [DllImport("libc", EntryPoint = "lchown", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int LChown(string path, uint owner, uint group);

    public void HandOver(PluginAccount account, string directory, IReadOnlyList<string> files)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(directory);
        if (PluginSandboxService.IsLink(directory)) throw new IOException($"'{directory}' is a link; it is not handed to the plugin account.");

        string owner = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{account.Uid}:{account.Gid}");
        string marker = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))!, MarkerFileName);
        bool handedOver = File.Exists(marker) && string.Equals(File.ReadAllText(marker).Trim(), owner, StringComparison.Ordinal);

        Change(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!handedOver)
        {
            Walk(directory);
            Heimdall.Agent.Daemon.Infrastructure.Persistence.AtomicFile.Write(marker, System.Text.Encoding.UTF8.GetBytes(owner), keepPreviousAsBackup: false, ownerOnly: true);
        }
        foreach (var file in files)
        {
            if (File.Exists(file) || PluginSandboxService.IsLink(file)) Change(file);
        }

        void Walk(string current)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                Change(entry);
                if (!PluginSandboxService.IsLink(entry) && Directory.Exists(entry)) Walk(entry);
            }
        }

        void Change(string path)
        {
            if (LChown(path, (uint)account.Uid, (uint)account.Gid) != 0)
                throw new IOException($"Could not give '{path}' to the account '{account.Name}' (errno {Marshal.GetLastPInvokeError()}).");
        }
    }
}

/// <summary>
/// A Windows Job object holding one plugin process. Not exercised on the development machine (Linux): the P/Invoke
/// signatures follow the Win32 documentation and the limits are unit-tested as a plan only.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsJobObject : IDisposable
{
    private IntPtr _job;

    private WindowsJobObject(IntPtr job) => _job = job;

    public static WindowsJobObject Assign(int processId, PluginJobLimits limits)
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed.");
        WindowsJobObject? handle = new WindowsJobObject(job);
        try
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            if (limits.KillOnJobClose) info.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (limits.DieOnUnhandledException) info.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;
            if (limits.ActiveProcessLimit is { } max)
            {
                info.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
                info.BasicLimitInformation.ActiveProcessLimit = (uint)max;
            }
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject (limits) failed.");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (limits.RestrictUi)
            {
                var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = JOB_OBJECT_UILIMIT_ALL };
                int uiSize = Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>();
                IntPtr uiBuffer = Marshal.AllocHGlobal(uiSize);
                try
                {
                    Marshal.StructureToPtr(ui, uiBuffer, false);
                    if (!SetInformationJobObject(job, JobObjectBasicUIRestrictions, uiBuffer, (uint)uiSize))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject (UI) failed.");
                }
                finally
                {
                    Marshal.FreeHGlobal(uiBuffer);
                }
            }

            using var process = Process.GetProcessById(processId);
            if (!AssignProcessToJobObject(job, process.Handle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed.");
            var assigned = handle;
            handle = null;
            return assigned;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_job == IntPtr.Zero) return;
        CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x00000400;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const uint JOB_OBJECT_UILIMIT_ALL = 0x000000FF;
    private const int JobObjectBasicUIRestrictions = 4;
    private const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
