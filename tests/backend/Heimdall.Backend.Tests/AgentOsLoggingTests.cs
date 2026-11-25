using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Heimdall.Agent.Daemon.Infrastructure.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The agent logs to the OS log: the Windows Application event log as a service, journal priorities under systemd.
/// There is no Windows here: the Event Log writer is a fake and the installers are pinned as text, so the real
/// Event Log write and the source registration are not exercised.
/// </summary>
public class AgentOsLoggingTests
{
    private sealed record Entry(string Category, LogLevel Level, int EventId, string Message);

    private sealed class RecordingProvider : ILoggerProvider
    {
        public ConcurrentQueue<Entry> Entries { get; } = new();
        public bool Throw { get; init; }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(RecordingProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (owner.Throw) throw new InvalidOperationException("The event log is full.");
                owner.Entries.Enqueue(new Entry(category, logLevel, eventId.Id, formatter(state, exception)));
            }
        }
    }

    private static ServiceProvider Build(AgentLogHost host, RecordingProvider? eventLog = null, Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new()).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            // As WebApplication.CreateBuilder: configuration first, the console, and on Windows the host's own Event Log provider.
            logging.AddConfiguration(configuration.GetSection("Logging"));
            logging.AddConsole();
            logging.Services.Add(ServiceDescriptor.Singleton(typeof(ILoggerProvider), typeof(EventLogLoggerProvider)));
            AgentOsLogging.Configure(logging, host, eventLog == null ? null : () => eventLog);
        });
        return services.BuildServiceProvider();
    }

    [Fact]
    public void WindowsService_RegistersTheAgentEventLogProvider_AndDropsTheHostDefault()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.AddConsole();
            logging.Services.Add(ServiceDescriptor.Singleton(typeof(ILoggerProvider), typeof(EventLogLoggerProvider)));
            AgentOsLogging.Configure(logging, new AgentLogHost(IsWindowsService: true, IsSystemdService: false));
        });

        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(EventLogLoggerProvider));
        using var sp = services.BuildServiceProvider();
        var providers = sp.GetServices<ILoggerProvider>().ToList();
        Assert.Single(providers.OfType<AgentEventLogLoggerProvider>());
        Assert.Contains(providers, p => p is ConsoleLoggerProvider);
        Assert.Equal("Heimdall Agent", AgentOsLogging.EventLogSource);
        Assert.Equal("Application", AgentOsLogging.EventLogName);
    }

    [Fact]
    public void InteractiveRun_WritesToTheConsoleOnly_InTheSimpleFormat()
    {
        using var sp = Build(new AgentLogHost(false, false));
        var providers = sp.GetServices<ILoggerProvider>().ToList();
        Assert.DoesNotContain(providers, p => p is AgentEventLogLoggerProvider or EventLogLoggerProvider);
        Assert.Contains(providers, p => p is ConsoleLoggerProvider);
        Assert.NotEqual(ConsoleFormatterNames.Systemd, sp.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.FormatterName);
    }

    [Fact]
    public void Systemd_UsesTheSystemdConsoleFormat_SoTheJournalKnowsEachPriority_AndNoEventLog()
    {
        using var sp = Build(new AgentLogHost(IsWindowsService: false, IsSystemdService: true));
        Assert.Equal(ConsoleFormatterNames.Systemd, sp.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.FormatterName);
        Assert.DoesNotContain(sp.GetServices<ILoggerProvider>(), p => p is AgentEventLogLoggerProvider or EventLogLoggerProvider);
    }

    [Fact]
    public void EventLog_TakesWarningAndAbove_ByDefault_AlthoughTheGlobalLevelIsLower()
    {
        var eventLog = new RecordingProvider();
        using var sp = Build(new AgentLogHost(true, false), eventLog, new() { ["Logging:LogLevel:Default"] = "Debug" });
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Heimdall.Agent.Daemon.Worker");

        logger.LogInformation("started");
        logger.LogWarning("broker unreachable");
        logger.LogError("failed");

        Assert.Equal(new[] { LogLevel.Warning, LogLevel.Error }, eventLog.Entries.Select(e => e.Level));
    }

    [Fact]
    public void EventLog_LevelIsConfigurable_ThroughLoggingEventLogLogLevel()
    {
        var eventLog = new RecordingProvider();
        using var sp = Build(new AgentLogHost(true, false), eventLog, new()
        {
            ["Logging:EventLog:LogLevel:Default"] = "Information",
            ["Logging:EventLog:LogLevel:Noisy"] = "Error",
        });
        var factory = sp.GetRequiredService<ILoggerFactory>();

        factory.CreateLogger("Heimdall.Agent.Daemon.Worker").LogInformation("started");
        factory.CreateLogger("Noisy").LogWarning("ignored");
        factory.CreateLogger("Noisy").LogError("kept");

        Assert.Equal(new[] { "started", "kept" }, eventLog.Entries.Select(e => e.Message));
    }

    [Fact]
    public void EventLog_GivesEachCategoryAStableId_AndKeepsAnExplicitOne()
    {
        var eventLog = new RecordingProvider();
        using var sp = Build(new AgentLogHost(true, false), eventLog);
        var factory = sp.GetRequiredService<ILoggerFactory>();

        factory.CreateLogger("Heimdall.Agent.Daemon.Worker").LogWarning("a");
        factory.CreateLogger("Heimdall.Agent.Daemon.Worker").LogWarning("b");
        factory.CreateLogger("LocalApi").LogWarning("c");
        factory.CreateLogger("LocalApi").LogWarning(new EventId(4711), "d");

        var ids = eventLog.Entries.Select(e => e.EventId).ToList();
        Assert.Equal(ids[0], ids[1]);
        Assert.NotEqual(ids[0], ids[2]);
        Assert.All(ids.Take(3), id => Assert.InRange(id, 1000, 60999));
        Assert.Equal(4711, ids[3]);

        // Stable across runs, versions and machines (FNV-1a of the category): documented ids stay valid.
        Assert.Equal(AgentOsLogging.EventIdFor("LocalApi", default), ids[2]);
        Assert.Equal(AgentOsLogging.EventIdFor("LocalApi", default), AgentOsLogging.EventIdFor("LocalApi", new EventId(0, "x")));
        Assert.Equal(1000 + (int)(Fnv1a("LocalApi") % 60000), ids[2]);
        // Out of the Event Log's range (0..65535): mapped like no id.
        Assert.Equal(AgentOsLogging.EventIdFor("LocalApi", default), AgentOsLogging.EventIdFor("LocalApi", new EventId(70000)));
    }

    private static uint Fnv1a(string s)
    {
        uint hash = 2166136261;
        foreach (char c in s) { hash ^= c; hash *= 16777619; }
        return hash;
    }

    [Fact]
    public void BrokenEventLog_DoesNotFailTheLogCall()
    {
        using var sp = Build(new AgentLogHost(true, false), new RecordingProvider { Throw = true });
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Heimdall.Agent.Daemon.Worker");
        var ex = Record.Exception(() => logger.LogError("failed"));
        Assert.Null(ex);
    }

    // --- Program, unit and installers (text: no Windows here) ---

    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "agent"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void Program_ConfiguresOsLogging_AfterTheServiceIntegrations()
    {
        string program = Read("src", "agent", "Heimdall.Agent.Daemon", "Program.cs");
        int windows = program.IndexOf("builder.Host.UseWindowsService();", StringComparison.Ordinal);
        int systemd = program.IndexOf("builder.Host.UseSystemd();", StringComparison.Ordinal);
        int configure = program.IndexOf("AgentOsLogging.Configure(", StringComparison.Ordinal);
        Assert.True(windows > 0 && systemd > 0, "Program.cs no longer integrates with the Windows service manager and systemd");
        // After them: UseWindowsService registers its own Event Log provider, which Configure replaces.
        Assert.True(configure > windows && configure > systemd, "AgentOsLogging.Configure runs before UseWindowsService / UseSystemd");
        Assert.Contains("AgentLogHost.Detect()", program[configure..], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("packaging", "agent", "heimdall-agent.service")]
    [InlineData("deployment", "agent", "heimdall-agent.service")]
    public void SystemdUnits_LetTheAgentDetectSystemd_AndKeepJournalPriorities(params string[] unit)
    {
        string text = Read(unit);
        // Type=notify gives the agent NOTIFY_SOCKET, which SystemdHelpers.IsSystemdService() detects.
        Assert.Matches(new Regex(@"^Type=notify$", RegexOptions.Multiline), text);
        Assert.DoesNotMatch(new Regex(@"^SyslogLevelPrefix=(no|false|0)$", RegexOptions.Multiline), text);
        Assert.DoesNotMatch(new Regex(@"^StandardOutput=(?!journal)", RegexOptions.Multiline), text);
    }

    [Fact]
    public void InstallServicePs1_RegistersTheEventLogSource_BeforeTheServiceStarts()
    {
        string script = Read("packaging", "agent", "install-service.ps1");
        Assert.Contains($"$EventLogSource = \"{AgentOsLogging.EventLogSource}\"", script, StringComparison.Ordinal);
        int exists = script.IndexOf("[System.Diagnostics.EventLog]::SourceExists($EventLogSource)", StringComparison.Ordinal);
        int create = script.IndexOf($"[System.Diagnostics.EventLog]::CreateEventSource($EventLogSource, \"{AgentOsLogging.EventLogName}\")", StringComparison.Ordinal);
        int start = script.IndexOf("Start-Service -Name $ServiceName", StringComparison.Ordinal);
        Assert.True(exists > 0 && create > exists && start > create, "install-service.ps1 registers the source (if missing) before it starts the service");

        string uninstall = Read("packaging", "agent", "uninstall-service.ps1");
        Assert.Contains($"$EventLogSource = \"{AgentOsLogging.EventLogSource}\"", uninstall, StringComparison.Ordinal);
        Assert.Contains("[System.Diagnostics.EventLog]::DeleteEventSource($EventLogSource)", uninstall, StringComparison.Ordinal);
    }

    [Fact]
    public void Msi_RegistersTheEventLogSource()
    {
        XNamespace wix = "http://wixtoolset.org/schemas/v4/wxs";
        var package = XDocument.Parse(Read("deployment", "agent", "wix", "HeimdallAgent.wxs")).Root!.Element(wix + "Package")!;
        var key = package.Descendants(wix + "RegistryKey").Single(k =>
            ((string?)k.Attribute("Key"))!.StartsWith(@"SYSTEM\CurrentControlSet\Services\EventLog\", StringComparison.Ordinal));
        Assert.Equal("HKLM", (string?)key.Attribute("Root"));
        Assert.Equal($@"SYSTEM\CurrentControlSet\Services\EventLog\{AgentOsLogging.EventLogName}\{AgentOsLogging.EventLogSource}", (string?)key.Attribute("Key"));
        var value = key.Element(wix + "RegistryValue")!;
        Assert.Equal("EventMessageFile", (string?)value.Attribute("Name"));
        Assert.Equal("expandable", (string?)value.Attribute("Type"));
        Assert.EndsWith(@"\EventLogMessages.dll", (string?)value.Attribute("Value"), StringComparison.Ordinal);

        // The component is installed.
        var component = key.Parent!;
        string id = (string)component.Attribute("Id")!;
        Assert.Contains(package.Descendants(wix + "ComponentRef"), r => (string?)r.Attribute("Id") == id);
    }
}
