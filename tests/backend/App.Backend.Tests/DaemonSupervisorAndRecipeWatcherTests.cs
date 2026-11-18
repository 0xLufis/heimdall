namespace App.Backend.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon;
using App.Agent.Daemon.Infrastructure.FileSystem;
using App.Agent.Daemon.Infrastructure.Supervisor;
using App.Agent.Daemon.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public class DaemonSupervisorAndRecipeWatcherTests : IDisposable
{
    private readonly string _testSandboxDir;

    public DaemonSupervisorAndRecipeWatcherTests()
    {
        _testSandboxDir = Path.Combine(Path.GetTempPath(), "heimdall_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testSandboxDir);
    }

    public void Dispose()
    {
        TestDirectory.TryDelete(_testSandboxDir);
    }

    private class MockSystemInfoService : ISystemInfoService
    {
        public SystemInfoData GetSystemInfo() => new()
        {
            Hostname = "IPC-STATION-01",
            MachineIdentifier = "TEST-LINE1-OP10"
        };
        public List<App.Contracts.Drivers.DeviceDriver> GetInstalledDrivers() => new();
    }

    [Fact]
    public void DaemonSupervisorService_GeneratesAndReadsCrashDumps()
    {
        var config = new AgentConfig
        {
            WatchdogEnabled = true,
            MaxMemoryMb = 512
        };
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);
        var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance,
            new CommandSigningTests.FixedIdentity("TEST-LINE1-OP10"),
            App.Agent.Daemon.Infrastructure.Persistence.AgentPaths.ForRoot(_testSandboxDir));

        // Generate mock unhandled exit crash dump
        supervisor.GenerateCrashDump(
            "Fatal PLC Memory Overrun",
            new InvalidOperationException("ADS driver memory bus corrupted"),
            exitCode: 139
        );

        var pendingDumps = supervisor.GetPendingCrashDumps();
        Assert.NotEmpty(pendingDumps);

        var lastDump = pendingDumps[pendingDumps.Count - 1];
        Assert.Equal("TEST-LINE1-OP10", lastDump.MachineIdentifier); // captured at start, not queried from the handler
        Assert.Equal(App.Contracts.Sanitization.StringSanitizer.ToSafeToken(Environment.MachineName, "endpoint"), lastDump.Hostname);
        Assert.Equal(139, lastDump.ExitCode);
        Assert.Equal("Fatal PLC Memory Overrun", lastDump.Reason);
        Assert.Equal("System.InvalidOperationException", lastDump.ExceptionType);
    }

    [Fact]
    public void UnobservedTaskException_IsLoggedAndCounted_NotWrittenAsACrashDump()
    {
        var paths = App.Agent.Daemon.Infrastructure.Persistence.AgentPaths.ForRoot(_testSandboxDir);
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
        using var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance, paths: paths);

        // What the finalizer thread raises for a faulted fire-and-forget task (a dropped MQTT publish, a timeout).
        var args = new UnobservedTaskExceptionEventArgs(new AggregateException(new TimeoutException("broker did not answer")));
        typeof(DaemonSupervisorService).GetMethod("OnUnobservedTaskException", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(supervisor, new object?[] { null, args });

        Assert.True(args.Observed);
        Assert.Equal(1, supervisor.UnobservedTaskExceptions);
        // No dump: the backend would turn it into a Critical "Agent crashed (exit code 1)" for a running agent.
        Assert.Empty(supervisor.GetPendingCrashDumps());
        Assert.False(Directory.Exists(paths.CrashDumpDirectory) && Directory.GetFiles(paths.CrashDumpDirectory, "*.json").Length > 0);
    }

    [Fact]
    public void DaemonSupervisorService_CheckMemoryLimit_ReturnsFalseUnderThreshold()
    {
        var config = new AgentConfig
        {
            WatchdogEnabled = true,
            MaxMemoryMb = 8192 // Very large limit
        };
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);
        var supervisor = new DaemonSupervisorService(configService, NullLogger<DaemonSupervisorService>.Instance);

        bool withinLimit = supervisor.CheckMemoryLimit();
        Assert.True(withinLimit);
    }

    [Fact]
    public async Task RecipeWatcherService_ComputesAccurateSha256Checksum()
    {
        var config = new AgentConfig();
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);
        var watcherService = new RecipeWatcherService(configService, NullLogger<RecipeWatcherService>.Instance);

        string testFile = Path.Combine(_testSandboxDir, "recipe_op10.xml");
        string fileContent = "<Recipe name='PrecisionFasten' torque='14.5' speed='2200' />";
        await File.WriteAllTextAsync(testFile, fileContent);

        string computedHash = await watcherService.ComputeChecksumSha256Async(testFile);

        using var sha256 = SHA256.Create();
        byte[] expectedHashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(fileContent));
        string expectedHex = Convert.ToHexString(expectedHashBytes).ToLowerInvariant();

        Assert.Equal(expectedHex, computedHash);
    }

    private static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(25);
    }

    private (RecipeWatcherService Watcher, System.Collections.Concurrent.ConcurrentQueue<RecipeChangedEvent> Events) RecordingWatcher(TimeSpan quietPeriod)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<RecipeChangedEvent>();
        var watcher = new RecipeWatcherService(new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()),
            NullLogger<RecipeWatcherService>.Instance, new MockSystemInfoService(),
            sink: e => { events.Enqueue(e); return Task.CompletedTask; }, quietPeriod: quietPeriod);
        return (watcher, events);
    }

    [Fact]
    public async Task RecipeWatcher_HashesAFileOnceItsWritesHaveSettled_NotHalfWritten()
    {
        var (watcher, events) = RecordingWatcher(TimeSpan.FromMilliseconds(400));
        string path = Path.Combine(_testSandboxDir, "O1234.nc");
        string firstHalf = "G21 G90\nT1 M6\n";
        string complete = firstHalf + "G0 X0 Y0\nM30\n";

        // A copy writes the first part; the rest lands 300 ms later (the old code hashed 300 ms after the
        // first event and dropped every event of the next 500 ms, so it reported the half-written file).
        await File.WriteAllTextAsync(path, firstHalf);
        watcher.QueueChange(path, "Created");
        await Task.Delay(300);
        await File.WriteAllTextAsync(path, complete);
        watcher.QueueChange(path, "Modified");

        await WaitUntil(() => !events.IsEmpty && watcher.PendingChanges == 0, TimeSpan.FromSeconds(5));
        await Task.Delay(500); // and nothing else follows
        var reported = Assert.Single(events);
        Assert.Equal(Sha256Hex(complete), reported.ChecksumSha256);
        Assert.Equal(Encoding.UTF8.GetByteCount(complete), reported.FileSizeBytes);
        Assert.Equal("Created", reported.ChangeType);
        Assert.Equal(0, watcher.PendingChanges); // no entry kept per path ever seen
    }

    [Fact]
    public async Task RecipeWatcher_WaitsWhileTheWriterHoldsTheFile_AndNeverReportsAnEmptyChecksum()
    {
        var (watcher, events) = RecordingWatcher(TimeSpan.FromMilliseconds(100));
        string path = Path.Combine(_testSandboxDir, "recipe_op20.xml");
        await File.WriteAllTextAsync(path, "<Recipe torque='14.5' />");

        // The editor still has the file open exclusively (saving): nothing is reported meanwhile, and in
        // particular no event with an empty checksum (the old code sent one after three failed reads).
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            watcher.QueueChange(path, "Modified");
            await Task.Delay(800);
            Assert.Empty(events);
            writer.SetLength(0);
            writer.Write(Encoding.UTF8.GetBytes("<Recipe torque='15.0' />"));
        }

        await WaitUntil(() => !events.IsEmpty, TimeSpan.FromSeconds(6));
        var reported = Assert.Single(events);
        Assert.Equal(Sha256Hex("<Recipe torque='15.0' />"), reported.ChecksumSha256);
        Assert.Equal(reported.ChecksumSha256, watcher.GetBaselineChecksums()[path]);
    }

    [Fact]
    public async Task RecipeWatcherService_DetectsCryptographicDriftOnModify()
    {
        string watchSubdir = Path.Combine(_testSandboxDir, "recipes");
        Directory.CreateDirectory(watchSubdir);

        var config = new AgentConfig
        {
            RecipeWatchDirectories = new() { watchSubdir }
        };
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config);
        var sysInfo = new MockSystemInfoService();
        var watcherService = new RecipeWatcherService(configService, NullLogger<RecipeWatcherService>.Instance, sysInfo);

        string recipePath = Path.Combine(watchSubdir, "laser_weld.json");
        await File.WriteAllTextAsync(recipePath, "{\"power\": 1500, \"weld_speed\": 45}");

        await watcherService.StartAsync(CancellationToken.None);

        var baseline = watcherService.GetBaselineChecksums();
        Assert.True(baseline.ContainsKey(recipePath));
        string originalHash = baseline[recipePath];

        // Modify recipe content to simulate parameter drift / unauthorized change
        await File.WriteAllTextAsync(recipePath, "{\"power\": 1850, \"weld_speed\": 55}");
        string updatedHash = await watcherService.ComputeChecksumSha256Async(recipePath);

        Assert.NotEqual(originalHash, updatedHash);

        await watcherService.StopAsync(CancellationToken.None);
    }

    private (RecipeWatcherService Watcher, System.Collections.Concurrent.ConcurrentQueue<RecipeChangedEvent> Events) RecordingWatcher(string watchDirectory)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<RecipeChangedEvent>();
        var config = new AgentConfig { RecipeWatchDirectories = new() { watchDirectory } };
        var watcher = new RecipeWatcherService(new ConfigurationService(NullLogger<ConfigurationService>.Instance, config),
            NullLogger<RecipeWatcherService>.Instance, new MockSystemInfoService(),
            sink: e => { events.Enqueue(e); return Task.CompletedTask; }, quietPeriod: TimeSpan.FromMilliseconds(50));
        return (watcher, events);
    }

    /// <summary>
    /// Review finding docs-02: the watcher hashed and reported every file below its directories (browser
    /// profiles, registry hives, SSH keys ...), although SECURITY_AND_COMPLIANCE §5 says the agent never reads them.
    /// </summary>
    [Fact]
    public async Task RecipeWatcher_NeverReadsOrReportsSensitiveFiles_BelowAWatchDirectory()
    {
        string root = Path.Combine(_testSandboxDir, "recipes");
        string[] reportable =
        {
            Path.Combine(root, "line1", "recipe_op10.json"),
            Path.Combine(root, "BatchHistory", "batch_42.csv"),
        };
        string[] excluded =
        {
            Path.Combine(root, "op", "AppData", "Local", "Google", "Chrome", "User Data", "Default", "Cookies"),
            Path.Combine(root, "op", "History", "visits.txt"),
            Path.Combine(root, ".git", "config"),
            Path.Combine(root, "NTUSER.DAT"),
            Path.Combine(root, "UsrClass.dat.LOG2"),
            Path.Combine(root, "keys", "id_rsa"),
            Path.Combine(root, "certs", "client.key"),
        };
        foreach (var file in reportable.Concat(excluded))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "before");
        }

        var (watcher, events) = RecordingWatcher(root);
        await watcher.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(reportable.OrderBy(p => p, StringComparer.Ordinal), watcher.GetBaselineChecksums().Keys.OrderBy(p => p, StringComparer.Ordinal));

            foreach (var file in excluded.Concat(reportable))
            {
                await File.WriteAllTextAsync(file, "after");
                watcher.QueueChange(file, "Modified");
            }
            await WaitUntil(() => events.Count >= reportable.Length && watcher.PendingChanges == 0, TimeSpan.FromSeconds(5));
            await Task.Delay(300); // and nothing else follows

            Assert.Equal(reportable.OrderBy(p => p, StringComparer.Ordinal), events.Select(e => e.FilePath).OrderBy(p => p, StringComparer.Ordinal));
        }
        finally
        {
            await watcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecipeWatcher_DoesNotWatchADirectoryInsideAnExcludedOne()
    {
        string root = Path.Combine(_testSandboxDir, "AppData", "Roaming", "Mozilla", "recipes");
        var (watcher, _) = RecordingWatcher(root);

        await watcher.StartAsync(CancellationToken.None);
        await watcher.StopAsync(CancellationToken.None);

        Assert.False(Directory.Exists(root)); // not even created
        Assert.Empty(watcher.GetBaselineChecksums());
    }
}
