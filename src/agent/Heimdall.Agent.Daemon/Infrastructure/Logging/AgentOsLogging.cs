namespace Heimdall.Agent.Daemon.Infrastructure.Logging;

using System;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Logging.EventLog;

/// <summary>How the agent process was started, as far as logging cares.</summary>
public readonly record struct AgentLogHost(bool IsWindowsService, bool IsSystemdService)
{
    public static AgentLogHost Detect() => new(
        OperatingSystem.IsWindows() && Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService(),
        OperatingSystem.IsLinux() && Microsoft.Extensions.Hosting.Systemd.SystemdHelpers.IsSystemdService());
}

/// <summary>
/// Logging to the operating system's log, next to the console:
/// <list type="bullet">
/// <item>As a Windows service: the Application event log under the source <see cref="EventLogSource"/>, Warning and
/// above unless <c>Logging:EventLog:LogLevel</c> says otherwise. The installers register the source (a service
/// account may not create one). Interactive runs write to the console only.</item>
/// <item>Under systemd: the console in the systemd format (<c>&lt;4&gt;</c> priority prefixes, one line per entry), so
/// the journal records each entry's priority and <c>journalctl -u heimdall-agent -p warning</c> filters.</item>
/// </list>
/// The host defaults register their own Event Log provider on Windows (source ".NET Runtime" in interactive runs, the
/// application name "heimdall-agent" as a service, neither registered by an installer); it is replaced here.
/// </summary>
public static class AgentOsLogging
{
    public const string EventLogSource = "Heimdall Agent";
    public const string EventLogName = "Application";
    public const LogLevel DefaultEventLogLevel = LogLevel.Warning;

    /// <param name="eventLog">The provider that writes to the Event Log (default: the Windows one); tests pass a fake.</param>
    public static void Configure(ILoggingBuilder logging, AgentLogHost host, Func<ILoggerProvider>? eventLog = null)
    {
        var services = logging.Services;
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(ILoggerProvider) && d.ImplementationType == typeof(EventLogLoggerProvider)).ToList())
        {
            services.Remove(descriptor);
        }

        if (host.IsWindowsService)
        {
            var inner = eventLog ?? WindowsEventLogProvider;
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, AgentEventLogLoggerProvider>(_ => new AgentEventLogLoggerProvider(inner())));
            // Inserted first: a Logging:EventLog:LogLevel entry of the configuration (bound into the rules before or
            // after this) is as specific or more and wins; the global Logging:LogLevel does not lower it.
            services.Configure<LoggerFilterOptions>(options =>
                options.Rules.Insert(0, new LoggerFilterRule(typeof(AgentEventLogLoggerProvider).FullName, null, DefaultEventLogLevel, null)));
        }

        if (host.IsSystemdService)
        {
            services.Configure<ConsoleLoggerOptions>(options => options.FormatterName = ConsoleFormatterNames.Systemd);
        }
    }

    private static ILoggerProvider WindowsEventLogProvider() => OperatingSystem.IsWindows()
        ? CreateWindowsProvider()
        : Microsoft.Extensions.Logging.Abstractions.NullLoggerProvider.Instance;

    [SupportedOSPlatform("windows")]
    private static EventLogLoggerProvider CreateWindowsProvider() =>
        new(new EventLogSettings { SourceName = EventLogSource, LogName = EventLogName });

    /// <summary>
    /// The Event Log id of an entry: its own id when the call gave one (1..65535), otherwise a stable id of its
    /// category (1000..60999), so Event Viewer can filter one component ("Filter Current Log", Event IDs) and the id
    /// stays the same across versions and machines.
    /// </summary>
    public static int EventIdFor(string category, EventId eventId)
    {
        if (eventId.Id is > 0 and <= ushort.MaxValue) return eventId.Id;
        uint hash = 2166136261;
        foreach (char c in category)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return 1000 + (int)(hash % 60000);
    }
}

/// <summary>
/// The Event Log provider (alias "EventLog", so <c>Logging:EventLog</c> configures it): the inner provider writes, this
/// one gives each entry its Event Log id and keeps a failing Event Log from failing the log call.
/// </summary>
[ProviderAlias("EventLog")]
public sealed class AgentEventLogLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ILoggerProvider _inner;

    public AgentEventLogLoggerProvider(ILoggerProvider inner) => _inner = inner;

    public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, _inner.CreateLogger(categoryName));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        if (_inner is ISupportExternalScope scoped) scoped.SetScopeProvider(scopeProvider);
    }

    public void Dispose() => _inner.Dispose();

    private sealed class CategoryLogger : ILogger
    {
        private readonly string _category;
        private readonly ILogger _inner;

        public CategoryLogger(string category, ILogger inner)
        {
            _category = category;
            _inner = inner;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                _inner.Log(logLevel, new EventId(AgentOsLogging.EventIdFor(_category, eventId), eventId.Name), state, exception, formatter);
            }
#pragma warning disable CA1031 // A full or broken Event Log must not fail the agent: the console / journal still has the entry.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }
}
