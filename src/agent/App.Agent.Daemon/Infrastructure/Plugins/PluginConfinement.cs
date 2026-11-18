namespace App.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using App.Contracts.Plugins;

/// <summary>What the host offers for confining a process (probed once; injectable for tests).</summary>
public sealed record PluginConfinementHost(string Os, bool IsRoot, bool HasSystemd, string? SystemdRunPath)
{
    public const string Linux = "Linux";
    public const string Windows = "Windows";

    public static PluginConfinementHost Detect()
    {
        if (OperatingSystem.IsWindows()) return new PluginConfinementHost(Windows, false, false, null);
        if (!OperatingSystem.IsLinux()) return new PluginConfinementHost(RuntimeInformation.OSDescription, false, false, null);
        string? systemdRun = new[] { "/usr/bin/systemd-run", "/bin/systemd-run" }.FirstOrDefault(File.Exists);
        return new PluginConfinementHost(Linux, string.Equals(Environment.UserName, "root", StringComparison.Ordinal),
            Directory.Exists("/run/systemd/system"), systemdRun);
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
/// Linux: a transient systemd service (<c>systemd-run</c>, as root). <c>standard</c>: <c>NoNewPrivileges</c>,
/// <c>ProtectSystem=full</c>, <c>ProtectHome=read-only</c>, <c>PrivateTmp</c>, kernel tunables / modules / control
/// groups protected. <c>strict</c>: <c>ProtectSystem=strict</c> with <c>ReadWritePaths</c> for the plugin's
/// directories and its <c>fs.write</c> scopes, <c>ProtectHome=tmpfs</c> with the declared paths below a home bound
/// back in, <c>PrivateDevices</c>, an empty capability bounding set, restricted namespaces and address families
/// and a system call filter. "No further processes" is not enforced on Linux (an interpreter forks to start),
/// which the plan reports.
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
                Refusal = $"Confinement '{summary.Level}' needs the agent to run as root (a transient system service); a user session cannot apply ProtectSystem or IPAddressDeny."
            };
        }

        bool strict = summary.Level == PluginConfinementLevels.Strict;
        var properties = new List<string>
        {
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
        var own = new[] { dataDirectory }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToList();
        string? sandbox = string.IsNullOrWhiteSpace(sandboxDirectory) ? null : sandboxDirectory;
        var write = summary.WritablePaths.Where(p => p != "*" && p.StartsWith('/')).ToList();
        var read = summary.ReadOnlyPaths.Where(p => p != "*" && p.StartsWith('/')).ToList();
        bool writeAnywhere = summary.WritablePaths.Contains("*");
        bool readAnywhere = summary.ReadOnlyPaths.Contains("*");

        if (strict && !writeAnywhere)
        {
            properties.Add("ProtectSystem=strict");
            foreach (var path in own.Concat(write).Distinct(StringComparer.Ordinal)) properties.Add($"ReadWritePaths={path}");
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
            foreach (var path in readBelowHome.Distinct(StringComparer.Ordinal)) properties.Add($"BindReadOnlyPaths={path}");
            foreach (var path in own.Concat(write).Where(IsBelowHome).Distinct(StringComparer.Ordinal)) properties.Add($"BindPaths={path}");
        }
        else
        {
            properties.Add("ProtectHome=read-only");
            foreach (var path in own.Concat(write).Where(IsBelowHome).Distinct(StringComparer.Ordinal)) properties.Add($"ReadWritePaths={path}");
        }
        if (sandbox != null && !(homesHidden && IsBelowHome(sandbox))) properties.Add($"ReadOnlyPaths={sandbox}");

        if (strict)
        {
            properties.Add("PrivateDevices=yes");
            properties.Add("ProtectKernelLogs=yes");
            properties.Add("ProtectClock=yes");
            properties.Add("ProtectHostname=yes");
            properties.Add("RestrictNamespaces=yes");
            properties.Add("RestrictRealtime=yes");
            properties.Add("CapabilityBoundingSet=");
            properties.Add("SystemCallFilter=@system-service");
            properties.Add("SystemCallArchitectures=native");
        }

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
            SystemdProperties = properties,
            UnitName = $"heimdall-plugin-{UnitToken(manifest.PluginId)}-{Guid.NewGuid():N}",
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

    private static string UnitToken(string pluginId)
    {
        var chars = pluginId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(40).ToArray();
        return chars.Length == 0 ? "plugin" : new string(chars);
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

    /// <summary>
    /// Call with the started process: on Windows places it in the Job object. The returned handle keeps the
    /// confinement alive; dispose it when the process is gone (closing the job kills what is left in it).
    /// </summary>
    public IDisposable Attach(int processId)
    {
        if (Plan.Job != null && OperatingSystem.IsWindows()) return WindowsJobObject.Assign(processId, Plan.Job);
        return new SystemdUnitStop(Plan.UnitName);
    }

    /// <summary>Stops the transient unit when the launcher is disposed: killing <c>systemd-run</c> alone would leave the service running.</summary>
    private sealed class SystemdUnitStop : IDisposable
    {
        private readonly string? _unit;
        public SystemdUnitStop(string? unit) => _unit = unit;

        public void Dispose()
        {
            if (_unit == null || !OperatingSystem.IsLinux()) return;
            try
            {
                var stop = new ProcessStartInfo("systemctl") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                stop.ArgumentList.Add("stop");
                stop.ArgumentList.Add("--no-block");
                stop.ArgumentList.Add(_unit + ".service");
                using var process = Process.Start(stop);
                process?.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                // systemctl missing or the unit already gone: nothing left to stop.
            }
        }
    }
}

/// <summary>Builds the confinement of a plugin process for this host and the agent's policy.</summary>
public sealed class PluginConfiner
{
    private readonly PluginConfinementHost _host;
    private readonly Func<bool> _allowUnconfined;

    public PluginConfiner(Func<bool> allowUnconfined, PluginConfinementHost? host = null)
    {
        _allowUnconfined = allowUnconfined;
        _host = host ?? PluginConfinementHost.Detect();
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
        return new PluginConfinement { Plan = plan, StartInfo = effective };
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
