using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using App.Agent.Daemon;
using App.Agent.Daemon.Infrastructure.Persistence;
using App.Agent.Daemon.Infrastructure.Spooling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>SpoolEncryptionMode: AES-256-GCM at rest, legacy plaintext still drained, fail closed.</summary>
public class AgentSpoolEncryptionTests : IDisposable
{
    private const string Secretish = "{\"hostname\":\"ipc-secret-17\",\"n\":1}";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_spoolenc_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private (LocalTelemetrySpooler Spooler, ConfigurationService Config, string SpoolDir, string KeyFile) Create(string mode, string? keyFile = null)
    {
        string spoolDir = Path.Combine(_root, "spool");
        keyFile ??= Path.Combine(_root, "state", SpoolPayloadProtector.KeyFileName);
        var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance,
            new AgentConfig { MaxSpoolDiskMb = 10, SpoolEncryptionMode = mode }, AgentPaths.ForRoot(_root));
        var spooler = new LocalTelemetrySpooler(NullLogger<LocalTelemetrySpooler>.Instance, config, spoolDir,
            protector: new SpoolPayloadProtector(keyFile));
        return (spooler, config, spoolDir, keyFile);
    }

    private static async Task<List<string>> DrainAll(LocalTelemetrySpooler spooler)
    {
        var received = new List<string>();
        await spooler.DrainSpoolAsync(p => { received.Add(p); return Task.FromResult(true); });
        return received;
    }

    [Theory]
    [InlineData("AES_256_GCM")]
    [InlineData("DPAPI")]
    public async Task EncryptingModes_KeepNoPlaintextOnDisk_AndDrainTheOriginal(string mode)
    {
        var (spooler, _, spoolDir, keyFile) = Create(mode);
        await spooler.SpoolPayloadAsync(Secretish);

        string onDisk = File.ReadAllText(Directory.GetFiles(spoolDir, "spool_*.json").Single());
        Assert.DoesNotContain("ipc-secret-17", onDisk);
        Assert.Contains(SpoolPayloadProtector.EncryptedPrefix, onDisk);
        Assert.True(File.Exists(keyFile));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        }

        Assert.Equal(new[] { Secretish }, await DrainAll(spooler));
    }

    [Fact]
    public async Task PlaintextMode_StoresClearText_AndOldEncryptedRecordsStayReadable()
    {
        var (spooler, config, spoolDir, _) = Create("AES_256_GCM");
        await spooler.SpoolPayloadAsync("{\"n\":1}");
        Assert.True(config.TryUpdate(c => c.SpoolEncryptionMode = "Plaintext", out _));
        await spooler.SpoolPayloadAsync("{\"n\":2}");

        var files = Directory.GetFiles(spoolDir, "spool_*.json").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Assert.Contains(SpoolPayloadProtector.EncryptedPrefix, File.ReadAllText(files[0]));
        Assert.DoesNotContain(SpoolPayloadProtector.EncryptedPrefix, File.ReadAllText(files[1]));

        Assert.Equal(new[] { "{\"n\":1}", "{\"n\":2}" }, await DrainAll(spooler));
    }

    [Fact]
    public async Task LegacyPlaintextRecords_AreStillDrained()
    {
        // Records written by an agent without spool encryption: envelope with clear payload, and bare JSON.
        var (plainWriter, _, spoolDir, keyFile) = Create("Plaintext");
        await plainWriter.SpoolPayloadAsync("{\"n\":1}");
        File.WriteAllText(Path.Combine(spoolDir, "spool_9999999999999_legacy.json"), "{\"n\":2}");

        var (spooler, _, _, _) = Create("AES_256_GCM", keyFile);
        Assert.Equal(new[] { "{\"n\":1}", "{\"n\":2}" }, await DrainAll(spooler));
    }

    [Fact]
    public async Task LostKey_SetsTheRecordAside_InsteadOfBlockingTheSpool()
    {
        var (spooler, _, spoolDir, keyFile) = Create("AES_256_GCM");
        await spooler.SpoolPayloadAsync("{\"n\":1}");
        File.Delete(keyFile);

        var (fresh, _, _, _) = Create("AES_256_GCM", keyFile);
        Assert.Empty(await DrainAll(fresh));
        Assert.Equal(1, fresh.CorruptRecordsSkipped);
        Assert.Equal(0, fresh.PendingCount);
        Assert.Single(Directory.GetFiles(Path.Combine(spoolDir, DurableRecordQueue.CorruptDirectoryName)));
    }

    [Fact]
    public async Task UnusableKey_FailsClosed_NothingWrittenInClear()
    {
        string keyFile = Path.Combine(_root, "state", SpoolPayloadProtector.KeyFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
        File.WriteAllBytes(keyFile, new byte[7]); // damaged key: must not be replaced (older records need it)

        var (spooler, _, spoolDir, _) = Create("AES_256_GCM", keyFile);
        await spooler.SpoolPayloadAsync(Secretish);

        Assert.Equal(1, spooler.RejectedRecords);
        Assert.Equal(0, spooler.PendingCount);
        Assert.Equal(7, File.ReadAllBytes(keyFile).Length);
    }

    [Fact]
    public void TamperedRecord_IsRejected()
    {
        var protector = new SpoolPayloadProtector(Path.Combine(_root, "k", SpoolPayloadProtector.KeyFileName));
        string stored = protector.Protect("{\"n\":1}", "AES_256_GCM");
        // Flip one bit in the middle of the encrypted blob. (The second-to-last base64 character, used
        // before, can carry only padding bits, which decoding ignores: the test was flaky.)
        char[] chars = stored.ToCharArray();
        int i = (stored.Length + SpoolPayloadProtector.EncryptedPrefix.Length) / 2;
        chars[i] = chars[i] == 'A' ? 'B' : 'A';

        Assert.False(protector.TryUnprotect(new string(chars), out _, out var error));
        Assert.NotNull(error);
        Assert.True(protector.TryUnprotect(stored, out var original, out _));
        Assert.Equal("{\"n\":1}", original);
    }
}
