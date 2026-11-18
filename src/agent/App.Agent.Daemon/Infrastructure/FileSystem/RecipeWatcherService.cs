namespace App.Agent.Daemon.Infrastructure.FileSystem;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public class RecipeChangedEvent
{
    public string MachineIdentifier { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ChecksumSha256 { get; set; } = string.Empty;
    public string? PreviousChecksumSha256 { get; set; }
    public string ChangeType { get; set; } = "Modified";
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Actor { get; set; } = "SystemWatcher";
    public long FileSizeBytes { get; set; }
}

public interface IRecipeWatcherService
{
    Task<string> ComputeChecksumSha256Async(string filePath);
    Task DispatchRecipeChangeEventAsync(RecipeChangedEvent changeEvent);
    IReadOnlyDictionary<string, string> GetBaselineChecksums();
}

/// <summary>
/// Watches the recipe directories and reports each content change of a file (SHA-256 and size) to the
/// backend. File system events arrive while a file is still being written, so a change is hashed only once
/// no event for that path arrived for <see cref="QuietPeriod"/> (trailing-edge debounce), and only while no
/// other process has the file open for writing (retried for up to <see cref="LockedFileAttempts"/> attempts).
/// A file that cannot be read is not reported: no event ever carries an empty checksum.
/// Files and directories of <see cref="SensitivePathFilter"/> (browser profiles, registry hives, shell
/// histories, private keys ...) are never read, hashed or reported, also when a watch directory contains them.
/// </summary>
public sealed class RecipeWatcherService : IHostedService, IRecipeWatcherService, IDisposable
{
    public static readonly TimeSpan DefaultQuietPeriod = TimeSpan.FromMilliseconds(500);
    public const int LockedFileAttempts = 25;
    public static readonly TimeSpan LockedFileRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly ConfigurationService _configService;
    private readonly ISystemInfoService? _systemInfoService;
    private readonly ILogger<RecipeWatcherService> _logger;
    private readonly Func<RecipeChangedEvent, Task>? _sink;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, string> _checksumCache = new();
    private readonly Dictionary<string, PendingChange> _pending = new(StringComparer.Ordinal);
    private HttpClient? _httpClient;
    private readonly bool _ownsHttpClient;
    /// <summary>Delivery failures of recipe change events: the first and then one reminder per interval are warnings.</summary>
    private readonly RepeatedFailureLog _deliveryFailures = new();

    private sealed class PendingChange(string changeType, string? knownPreviousHash)
    {
        public string ChangeType { get; set; } = changeType;
        public string? KnownPreviousHash { get; set; } = knownPreviousHash;
        public long Generation { get; set; }
    }

    /// <param name="sink">Where change events go; default: POST to the backend.</param>
    /// <param name="quietPeriod">How long a path must see no event before it is hashed (default 500 ms).</param>
    /// <param name="httpClient">Client for the backend POST (default: one created at start, owned and disposed here).</param>
    public RecipeWatcherService(
        ConfigurationService configService,
        ILogger<RecipeWatcherService> logger,
        ISystemInfoService? systemInfoService = null,
        Func<RecipeChangedEvent, Task>? sink = null,
        TimeSpan? quietPeriod = null,
        HttpClient? httpClient = null)
    {
        _configService = configService;
        _logger = logger;
        _systemInfoService = systemInfoService;
        _sink = sink;
        QuietPeriod = quietPeriod ?? DefaultQuietPeriod;
        _httpClient = httpClient;
        _ownsHttpClient = httpClient == null;
    }

    public TimeSpan QuietPeriod { get; }

    /// <summary>Paths with a change waiting for its quiet period to end.</summary>
    public int PendingChanges
    {
        get { lock (_pending) return _pending.Count; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _httpClient ??= new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var directories = _configService.Config.RecipeWatchDirectories;
        if (directories == null || directories.Count == 0)
        {
            _logger.LogInformation("No recipe watch directories configured.");
            return Task.CompletedTask;
        }

        foreach (var dir in directories)
        {
            try
            {
                string targetPath = Path.IsPathRooted(dir)
                    ? dir
                    : Path.Combine(AppContext.BaseDirectory, dir);

                if (SensitivePathFilter.IsExcludedDirectory(targetPath))
                {
                    _logger.LogWarning("Recipe watch directory {Path} lies in a directory the agent never reads (browser profiles, system hives ...); it is not watched.", targetPath);
                    continue;
                }

                if (!Directory.Exists(targetPath))
                {
                    Directory.CreateDirectory(targetPath);
                }

                // Initial baseline snapshot
                ScanBaseline(targetPath);

                var watcher = new FileSystemWatcher(targetPath)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = true,
                    EnableRaisingEvents = true
                };

                watcher.Changed += OnFileChanged;
                watcher.Created += OnFileCreated;
                watcher.Deleted += OnFileDeleted;
                watcher.Renamed += OnFileRenamed;

                _watchers.Add(watcher);
                _logger.LogInformation("Attached real-time recipe change watcher to: {Path}", targetPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize recipe watcher on directory: {Dir}", dir);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }
        _watchers.Clear();
        return Task.CompletedTask;
    }

    public IReadOnlyDictionary<string, string> GetBaselineChecksums() => _checksumCache;

    /// <summary>
    /// Hashes every file below <paramref name="root"/> as the baseline of later changes. Excluded directories
    /// (<see cref="SensitivePathFilter"/>) are not entered and excluded files are not opened; links to
    /// directories are not followed, so the walk stays inside the watched tree.
    /// </summary>
    private void ScanBaseline(string root)
    {
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(root));
        while (directories.Count > 0)
        {
            var directory = directories.Pop();
            try
            {
                foreach (var sub in directory.EnumerateDirectories())
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0 && !SensitivePathFilter.IsExcludedDirectory(sub.FullName))
                    {
                        directories.Push(sub);
                    }
                }
                foreach (var file in directory.EnumerateFiles())
                {
                    if (SensitivePathFilter.IsExcludedFileName(file.Name)) continue;
                    string hash = ComputeFileSha256(file.FullName);
                    if (!string.IsNullOrEmpty(hash))
                    {
                        _checksumCache[file.FullName] = hash;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Baseline scan skipped unreadable directory {Path}", directory.FullName);
            }
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e) => QueueChange(e.FullPath, "Modified");
    private void OnFileCreated(object sender, FileSystemEventArgs e) => QueueChange(e.FullPath, "Created");
    private void OnFileDeleted(object sender, FileSystemEventArgs e)
    {
        if (SensitivePathFilter.IsExcluded(e.FullPath)) return;
        lock (_pending) _pending.Remove(e.FullPath);
        _checksumCache.TryRemove(e.FullPath, out var previousHash);
        string machineId = _systemInfoService?.GetSystemInfo()?.MachineIdentifier ?? Environment.MachineName;

        _ = PublishAsync(new RecipeChangedEvent
        {
            MachineIdentifier = machineId,
            FilePath = e.FullPath,
            FileName = Path.GetFileName(e.FullPath),
            ChecksumSha256 = "DELETED",
            PreviousChecksumSha256 = previousHash,
            ChangeType = "Deleted",
            TimestampUtc = DateTimeOffset.UtcNow,
            FileSizeBytes = 0
        });
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        lock (_pending) _pending.Remove(e.OldFullPath);
        _checksumCache.TryRemove(e.OldFullPath, out var oldHash);
        QueueChange(e.FullPath, "Renamed", oldHash);
    }

    /// <summary>
    /// Records a file system event for <paramref name="fullPath"/>. Every event restarts the path's quiet
    /// period; the file is hashed once the period passes without another event, so a copy that keeps
    /// writing for longer than one event interval is hashed when it is complete. The first event of a burst
    /// decides the change type (a file created and then written is "Created"). Excluded paths
    /// (<see cref="SensitivePathFilter"/>) are dropped here, before anything opens them.
    /// </summary>
    public void QueueChange(string fullPath, string changeType, string? knownPreviousHash = null)
    {
        if (SensitivePathFilter.IsExcluded(fullPath)) return;
        long generation;
        lock (_pending)
        {
            if (!_pending.TryGetValue(fullPath, out var pending))
            {
                pending = new PendingChange(changeType, knownPreviousHash);
                _pending[fullPath] = pending;
            }
            pending.KnownPreviousHash ??= knownPreviousHash;
            generation = ++pending.Generation;
        }
        _ = ProcessWhenQuietAsync(fullPath, generation);
    }

    private async Task ProcessWhenQuietAsync(string fullPath, long generation)
    {
        try
        {
            await Task.Delay(QuietPeriod).ConfigureAwait(false);

            PendingChange? change;
            lock (_pending)
            {
                // A later event restarted the quiet period (its own task takes over), or the file was deleted.
                if (!_pending.TryGetValue(fullPath, out change) || change.Generation != generation) return;
                _pending.Remove(fullPath);
            }

            await ProcessChangeAsync(fullPath, change.ChangeType, change.KnownPreviousHash).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process recipe file change event for {Path}", fullPath);
        }
    }

    private async Task ProcessChangeAsync(string fullPath, string changeType, string? knownPreviousHash)
    {
        if (!File.Exists(fullPath)) return;

        var content = await HashWhenReadableAsync(fullPath).ConfigureAwait(false);
        if (content == null) return; // not readable: reported with its next change, never with an empty checksum

        string newHash = content.Value.Hash;
        string? prevHash = knownPreviousHash ?? (_checksumCache.TryGetValue(fullPath, out var h) ? h : null);

        // Detect actual content drift (checksum difference)
        if (newHash == prevHash && changeType == "Modified")
        {
            return; // No real content change
        }

        _checksumCache[fullPath] = newHash;
        string machineId = _systemInfoService?.GetSystemInfo()?.MachineIdentifier ?? Environment.MachineName;

        await PublishAsync(new RecipeChangedEvent
        {
            MachineIdentifier = machineId,
            FilePath = fullPath,
            FileName = Path.GetFileName(fullPath),
            ChecksumSha256 = newHash,
            PreviousChecksumSha256 = prevHash,
            ChangeType = changeType,
            TimestampUtc = DateTimeOffset.UtcNow,
            FileSizeBytes = content.Value.Length
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// SHA-256 and length of one complete version of the file: opened denying writers, retried while another
    /// process has it open for writing (an editor or copy still saving). After <see cref="LockedFileAttempts"/>
    /// attempts the file has been quiet for seconds, so a program that merely keeps it open for writing is
    /// tolerated. Null when the file is gone or stays unreadable.
    /// </summary>
    private async Task<(string Hash, long Length)?> HashWhenReadableAsync(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var share = attempt < LockedFileAttempts ? FileShare.Read : FileShare.ReadWrite;
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
                using var sha = SHA256.Create();
                byte[] hash = await sha.ComputeHashAsync(stream).ConfigureAwait(false);
                return (Convert.ToHexString(hash).ToLowerInvariant(), stream.Length);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < LockedFileAttempts)
            {
                await Task.Delay(LockedFileRetryDelay).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Recipe file {Path} could not be read for {Seconds:0} s ({Error}); its change is reported with the next change.",
                    path, (LockedFileAttempts * LockedFileRetryDelay).TotalSeconds, ex.Message);
                return null;
            }
        }
    }

    private Task PublishAsync(RecipeChangedEvent changeEvent) =>
        _sink != null ? _sink(changeEvent) : DispatchRecipeChangeEventAsync(changeEvent);

    public async Task<string> ComputeChecksumSha256Async(string filePath)
    {
        if (!File.Exists(filePath)) return string.Empty;

        for (int i = 0; i < 3; i++)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sha = SHA256.Create();
                var hashBytes = await sha.ComputeHashAsync(stream);
                return Convert.ToHexString(hashBytes).ToLowerInvariant();
            }
            catch (IOException)
            {
                await Task.Delay(100);
            }
        }
        return string.Empty;
    }

    private string ComputeFileSha256(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = SHA256.Create();
            var hashBytes = sha.ComputeHash(stream);
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked by the editor that is still writing it, or gone: no hash for this event.
            return string.Empty;
        }
    }

    /// <summary>
    /// POSTs the event to <c>{BackendUrl}/api/v1/DiagnosticSnapshot/recipe-changed</c> (HTTP, not MQTT). An event the
    /// backend does not take is lost (not spooled or retried); the first failure of a series, and one reminder per
    /// <see cref="RepeatedFailureLog.DefaultReminderInterval"/>, is a warning that names the URL, so a wrong or
    /// unreachable <c>BackendUrl</c> shows in the log instead of only at Debug.
    /// </summary>
    public async Task DispatchRecipeChangeEventAsync(RecipeChangedEvent changeEvent)
    {
        _logger.LogInformation(
            "Recipe change event detected: {FileName} ({Type}), Checksum: {Checksum}",
            changeEvent.FileName, changeEvent.ChangeType, changeEvent.ChecksumSha256);

        if (_httpClient == null || string.IsNullOrWhiteSpace(_configService.Config.BackendUrl)) return;

        string url = $"{_configService.Config.BackendUrl.TrimEnd('/')}/api/v1/DiagnosticSnapshot/recipe-changed";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(changeEvent) };
            request.Headers.Add(App.Contracts.Security.AgentCredentials.HttpHeaderName,
                App.Agent.Daemon.Infrastructure.AgentKey.Current());
            using var resp = await _httpClient.SendAsync(request);
            if (resp.IsSuccessStatusCode)
            {
                if (_deliveryFailures.Succeed(out var outage) > 0)
                {
                    _logger.LogInformation("Recipe change events reach the backend again ({Url}) after {Minutes:0.#} min.", url, outage.TotalMinutes);
                }
                else
                {
                    _logger.LogDebug("Successfully dispatched recipe change event to backend");
                }
                return;
            }
            if (_deliveryFailures.Fail(out int failures, out _))
            {
                _logger.LogWarning("The backend refused a recipe change event ({Status} from {Url}, {Failures} failure(s) in a row); the event is lost. Check BackendUrl and HEIMDALL_AGENT_KEY.",
                    (int)resp.StatusCode, url, failures);
            }
        }
        catch (Exception ex) // unreachable host, timeout, a BackendUrl that is not an http(s) URL: never thrown at the file watcher
        {
            if (_deliveryFailures.Fail(out int failures, out _))
            {
                _logger.LogWarning("A recipe change event could not be sent to {Url} ({Error}, {Failures} failure(s) in a row); the event is lost. Recipe events and crash reports go over HTTP to BackendUrl, not over MQTT: check BackendUrl and the firewall.",
                    url, ex.Message, failures);
            }
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers)
        {
            w.Dispose();
        }
        _watchers.Clear();
        if (_ownsHttpClient) _httpClient?.Dispose();
    }
}
