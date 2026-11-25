using System.Net;
using System.Text.Json;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.FileSystem;
using Heimdall.Agent.Daemon.Infrastructure.Spooling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Heimdall.Contracts.Diagnostics;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Recipe change events were POSTed once and lost while the backend was unreachable. They now go through a durable,
/// bounded, ordered outbox that retries with back-off.
/// </summary>
public sealed class RecipeEventOutboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "heimdall_recipe_outbox_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Fails (unreachable) while <see cref="Down"/>, otherwise answers <see cref="Status"/>; records the bodies it took.</summary>
    private sealed class Backend : HttpMessageHandler
    {
        public bool Down { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Func<string, HttpStatusCode?>? StatusFor { get; set; }
        public TimeSpan? RetryAfter { get; set; }
        public List<string> Accepted { get; } = new();
        public List<string?> Identifiers { get; } = new();
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (Down) throw new HttpRequestException("Connection refused (backend.plant.example:5001)");
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var root = JsonDocument.Parse(body).RootElement;
            string file = root.GetProperty("fileName").GetString()!;
            lock (Identifiers) Identifiers.Add(root.GetProperty("machineIdentifier").GetString());
            var status = StatusFor?.Invoke(file) ?? Status;
            if ((int)status is >= 200 and < 300) lock (Accepted) Accepted.Add(file);
            var response = new HttpResponseMessage(status);
            if (RetryAfter is { } wait) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return response;
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
        public int Warnings { get { lock (Entries) return Entries.Count(e => e.Level == LogLevel.Warning); } }
    }

    private string OutboxDir => Path.Combine(_dir, "recipe-outbox");

    private RecipeEventOutbox Outbox(Backend backend, ILogger<RecipeEventOutbox>? logger = null, int maxRecords = RecipeEventOutbox.DefaultMaxRecords,
        long maxBytes = RecipeEventOutbox.DefaultMaxBytes, string mode = "AES_256_GCM",
        Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? identity = null) =>
        new(OutboxDir,
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig { BackendUrl = "http://backend.plant.example:5001", SpoolEncryptionMode = mode }),
            new SpoolPayloadProtector(Path.Combine(_dir, "spool.key")),
            logger ?? NullLogger<RecipeEventOutbox>.Instance,
            httpClient: new HttpClient(backend), maxRecords: maxRecords, maxBytes: maxBytes, identity: identity);

    private sealed class Identity(string? id) : Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity
    {
        public string? Id { get; set; } = id;
        public string MachineIdentifier => Id ?? throw new InvalidOperationException("identity not resolved");
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<Heimdall.Agent.Daemon.Infrastructure.Identity.NetworkAdapterInfo>? adapters = null) => string.Empty;
    }

    [Fact]
    public async Task Events_AreSentUnderTheAgentsIdentityAtSendTime_NeverTheHostName()
    {
        // Package Y3 (recipe-identity): the watcher put Environment.MachineName in the event when it had no identity,
        // and the outbox sent what it had stored.
        var backend = new Backend();
        var identity = new Identity(null);
        using var outbox = Outbox(backend, identity: identity);
        var hostNamed = Event("op10.json");
        hostNamed.MachineIdentifier = Environment.MachineName; // stored by an older agent
        var empty = Event("op20.json");
        empty.MachineIdentifier = string.Empty;               // the watcher had no identity
        Assert.True(outbox.Enqueue(hostNamed));
        Assert.True(outbox.Enqueue(empty));

        // No identity yet: nothing goes out under a host name; the events wait, in order.
        Assert.Equal(0, await outbox.DeliverPendingAsync());
        Assert.Equal(0, backend.Requests);
        Assert.Equal(2, outbox.PendingEvents);

        identity.Id = "4C4C4544-0042-3510-8051-B4C04F4B4E32";
        Assert.Equal(2, await outbox.DeliverPendingAsync());
        Assert.Equal(new[] { "op10.json", "op20.json" }, backend.Accepted);
        Assert.All(backend.Identifiers, id => Assert.Equal("4C4C4544-0042-3510-8051-B4C04F4B4E32", id));
    }

    [Fact]
    public async Task WithoutAnIdentityService_AHostNamedEventIsNotSent()
    {
        var backend = new Backend();
        using var outbox = Outbox(backend);
        var hostNamed = Event("op10.json");
        hostNamed.MachineIdentifier = Environment.MachineName;
        Assert.True(outbox.Enqueue(hostNamed));
        Assert.Equal(0, await outbox.DeliverPendingAsync());
        Assert.Equal(0, backend.Requests);
        Assert.Equal(1, outbox.PendingEvents);
    }

    private static RecipeChangedEventDto Event(string name) => new()
    {
        MachineIdentifier = "TEST-LINE1-OP10",
        FilePath = "/recipes/" + name,
        FileName = name,
        ChecksumSha256 = new string('a', 64),
    };

    [Fact]
    public async Task WhileTheBackendIsDown_EventsWait_ThenArriveInOrder_WithOneWarning()
    {
        var backend = new Backend { Down = true };
        var logger = new RecordingLogger<RecipeEventOutbox>();
        using var outbox = Outbox(backend, logger);

        foreach (var name in new[] { "op10.json", "op20.json", "op30.json" }) Assert.True(outbox.Enqueue(Event(name)));

        Assert.Equal(0, await outbox.DeliverPendingAsync());
        Assert.Equal(0, await outbox.DeliverPendingAsync());
        Assert.Equal(3, outbox.PendingEvents); // nothing lost
        Assert.Equal(2, backend.Requests);     // a failed send stops the pass: the first event is tried, not all three
        Assert.Equal(1, logger.Warnings);      // warned once per series (RepeatedFailureLog)
        Assert.True(outbox.NotBefore > DateTimeOffset.UtcNow, "a failed pass sets a back-off");

        backend.Down = false;
        Assert.Equal(3, await outbox.DeliverPendingAsync());

        Assert.Equal(new[] { "op10.json", "op20.json", "op30.json" }, backend.Accepted);
        Assert.Equal(0, outbox.PendingEvents);
        Assert.Equal(3, outbox.DeliveredEvents);
        Assert.Equal(DateTimeOffset.MinValue, outbox.NotBefore);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("reach the backend again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QueuedEvents_SurviveARestart_AndAreEncryptedAtRest()
    {
        var backend = new Backend { Down = true };
        using (var before = Outbox(backend))
        {
            before.Enqueue(Event("weld_program_7.json"));
            await before.DeliverPendingAsync();
        }

        var files = Directory.GetFiles(OutboxDir, "recipe_*.json");
        Assert.Single(files);
        string onDisk = File.ReadAllText(files[0]);
        Assert.DoesNotContain("weld_program_7", onDisk, StringComparison.Ordinal);
        Assert.Contains(SpoolPayloadProtector.EncryptedPrefix, onDisk, StringComparison.Ordinal);

        backend.Down = false;
        using var after = Outbox(backend);
        Assert.Equal(1, after.PendingEvents);
        Assert.Equal(1, await after.DeliverPendingAsync());
        Assert.Equal(new[] { "weld_program_7.json" }, backend.Accepted);
    }

    [Fact]
    public async Task BeyondTheCountBound_TheOldestAreDropped_AndCounted()
    {
        var backend = new Backend { Down = true };
        var logger = new RecordingLogger<RecipeEventOutbox>();
        using var outbox = Outbox(backend, logger, maxRecords: 3);

        for (int i = 1; i <= 5; i++) outbox.Enqueue(Event($"r{i}.json"));

        Assert.Equal(3, outbox.PendingEvents);
        Assert.Equal(2, outbox.DroppedEvents);
        Assert.Equal(1, logger.Warnings); // one warning for the series of drops

        backend.Down = false;
        await outbox.DeliverPendingAsync();
        Assert.Equal(new[] { "r3.json", "r4.json", "r5.json" }, backend.Accepted);
    }

    [Fact]
    public async Task BeyondTheByteBound_TheOldestAreDropped_AndCounted()
    {
        var backend = new Backend();
        long oneRecord;
        using (var probe = Outbox(backend, mode: SpoolPayloadProtector.PlaintextMode))
        {
            probe.Enqueue(Event("r0.json"));
            oneRecord = new DirectoryInfo(OutboxDir).GetFiles("recipe_*.json").Sum(f => f.Length);
            await probe.DeliverPendingAsync();
        }
        backend.Accepted.Clear();

        using var outbox = Outbox(backend, maxBytes: oneRecord * 2 + oneRecord / 2, mode: SpoolPayloadProtector.PlaintextMode);
        for (int i = 1; i <= 4; i++) outbox.Enqueue(Event($"r{i}.json"));

        Assert.Equal(2, outbox.PendingEvents);
        Assert.Equal(2, outbox.DroppedEvents);
        await outbox.DeliverPendingAsync();
        Assert.Equal(new[] { "r3.json", "r4.json" }, backend.Accepted);
    }

    [Fact]
    public async Task AnEventTheBackendCanNeverTake_IsSetAside_AndDoesNotBlockTheRest()
    {
        var backend = new Backend { StatusFor = f => f == "bad.json" ? HttpStatusCode.BadRequest : null };
        using var outbox = Outbox(backend);
        outbox.Enqueue(Event("bad.json"));
        outbox.Enqueue(Event("good.json"));

        Assert.Equal(1, await outbox.DeliverPendingAsync());
        Assert.Equal(new[] { "good.json" }, backend.Accepted);
        Assert.Equal(0, outbox.PendingEvents);
        Assert.Equal(1, outbox.SetAsideEvents);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ARefusal_KeepsTheEvent_ForTheNextPass(HttpStatusCode status)
    {
        var backend = new Backend { Status = status };
        using var outbox = Outbox(backend);
        outbox.Enqueue(Event("op10.json"));
        outbox.Enqueue(Event("op20.json"));

        Assert.Equal(0, await outbox.DeliverPendingAsync());
        Assert.Equal(2, outbox.PendingEvents);
        Assert.Equal(1, backend.Requests);

        backend.Status = HttpStatusCode.OK;
        Assert.Equal(2, await outbox.DeliverPendingAsync());
        Assert.Equal(new[] { "op10.json", "op20.json" }, backend.Accepted);
    }

    [Fact]
    public async Task RateLimited_WaitsForRetryAfter()
    {
        var backend = new Backend { Status = HttpStatusCode.TooManyRequests, RetryAfter = TimeSpan.FromMinutes(2) };
        using var outbox = Outbox(backend);
        outbox.Enqueue(Event("op10.json"));

        await outbox.DeliverPendingAsync();

        Assert.InRange(outbox.NotBefore - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(110), TimeSpan.FromSeconds(121));
        Assert.Equal(1, outbox.PendingEvents);
    }

    [Fact]
    public void Backoff_Doubles_UpToFiveMinutes()
    {
        Assert.Equal(TimeSpan.Zero, RecipeEventOutbox.BackoffFor(0));
        Assert.Equal(TimeSpan.FromSeconds(5), RecipeEventOutbox.BackoffFor(1));
        Assert.Equal(TimeSpan.FromSeconds(10), RecipeEventOutbox.BackoffFor(2));
        Assert.Equal(TimeSpan.FromSeconds(160), RecipeEventOutbox.BackoffFor(6));
        Assert.Equal(TimeSpan.FromMinutes(5), RecipeEventOutbox.BackoffFor(7));
        Assert.Equal(TimeSpan.FromMinutes(5), RecipeEventOutbox.BackoffFor(1000));
    }

    [Fact]
    public async Task TheRunningOutbox_SendsANewEvent_AtOnce()
    {
        var backend = new Backend();
        using var outbox = Outbox(backend);
        await outbox.StartAsync(CancellationToken.None);
        try
        {
            outbox.Enqueue(Event("op10.json"));
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (outbox.PendingEvents > 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(0, outbox.PendingEvents);
            Assert.Equal(new[] { "op10.json" }, backend.Accepted);
        }
        finally
        {
            await outbox.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Program_RoutesRecipeEventsThroughTheOutbox_WithTheSharedSpoolProtector()
    {
        string program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "agent", "Heimdall.Agent.Daemon", "Program.cs"));
        Assert.Contains("AddHostedService(sp => sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox>())", program, StringComparison.Ordinal);
        Assert.Contains("outbox: sp.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox>()", program, StringComparison.Ordinal);
        // One SpoolPayloadProtector: two could each create a different spool.key on the first start.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"new Heimdall\.Agent\.Daemon\.Infrastructure\.Spooling\.SpoolPayloadProtector\("));
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "agent"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
