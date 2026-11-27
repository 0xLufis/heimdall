namespace Heimdall.Agent.Daemon.Infrastructure.FileSystem;

using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Spooling;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Heimdall.Contracts.Diagnostics;

/// <summary>
/// Durable delivery of recipe change events to <c>{BackendUrl}/api/v1/DiagnosticSnapshot/recipe-changed</c> (HTTP,
/// not MQTT). Each event is queued on disk first (<see cref="DurableRecordQueue"/> in <c>&lt;state&gt;/recipe-outbox</c>,
/// encrypted like the telemetry spool per <c>SpoolEncryptionMode</c>) and sent oldest first; a failed send stops the
/// pass, so the order is kept, and the next pass waits <see cref="BackoffFor"/> (5 s doubling to 5 min, or the
/// backend's Retry-After). The queue holds at most <see cref="MaxRecords"/> events and <see cref="MaxBytes"/> bytes;
/// beyond that the oldest are dropped and counted (<see cref="DroppedEvents"/>). An event the backend can never take
/// (400, 413, 415, 422) is set aside to <c>corrupt/</c> instead of blocking the queue. Delivery failures are warnings
/// once per series and then once per <see cref="RepeatedFailureLog.DefaultReminderInterval"/>.
/// Each event is sent under the agent's machine identity at send time, never the host name (an older agent stored
/// that when it had no identity); without an identity the events wait in the queue.
/// </summary>
public sealed class RecipeEventOutbox : BackgroundService
{
    public const int DefaultMaxRecords = 1000;
    public const long DefaultMaxBytes = 4L * 1024 * 1024;
    public static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    /// <summary>How often an idle outbox looks for events (a new event wakes it at once).</summary>
    public static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DurableRecordQueue _queue;
    private readonly ConfigurationService _config;
    private readonly ISpoolPayloadProtector _protector;
    private readonly ILogger _logger;
    private readonly Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? _identity;
    private readonly HttpClient _http;
    private readonly AgentRequestCredentials _credentials;
    private readonly bool _ownsHttp;
    private readonly TimeProvider _clock;
    private readonly RepeatedFailureLog _deliveryFailures;
    private readonly RepeatedFailureLog _drops;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _deliverGate = new(1, 1);
    private readonly object _enqueueLock = new();
    private long _droppedByCount;
    private long _rejected;
    private long _delivered;
    private int _consecutiveFailures;
    private DateTimeOffset _notBefore;

    public RecipeEventOutbox(
        string directory,
        ConfigurationService config,
        ISpoolPayloadProtector protector,
        ILogger<RecipeEventOutbox> logger,
        IRecoveryJournal? journal = null,
        HttpClient? httpClient = null,
        TimeProvider? clock = null,
        int maxRecords = DefaultMaxRecords,
        long maxBytes = DefaultMaxBytes,
        Heimdall.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? identity = null,
        AgentRequestCredentials? credentials = null)
    {
        _identity = identity;
        _credentials = credentials ?? new AgentRequestCredentials(null, config);
        _queue = new DurableRecordQueue(directory, "recipe_", "recipe outbox", logger, journal);
        _config = config;
        _protector = protector;
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        _ownsHttp = httpClient == null;
        _clock = clock ?? TimeProvider.System;
        _deliveryFailures = new RepeatedFailureLog(clock: _clock);
        _drops = new RepeatedFailureLog(clock: _clock);
        MaxRecords = Math.Max(1, maxRecords);
        MaxBytes = Math.Max(1, maxBytes);
    }

    public int MaxRecords { get; }
    public long MaxBytes { get; }

    /// <summary>Events waiting for delivery.</summary>
    public int PendingEvents => _queue.Count;

    /// <summary>Events dropped since start: oldest first beyond the bounds, or not storable (encryption, disk).</summary>
    public long DroppedEvents => Interlocked.Read(ref _droppedByCount) + _queue.EvictedRecords + Interlocked.Read(ref _rejected);

    /// <summary>Events set aside since start: damaged on disk, or refused by the backend as invalid.</summary>
    public long SetAsideEvents => _queue.CorruptRecords;

    /// <summary>Events delivered since start.</summary>
    public long DeliveredEvents => Interlocked.Read(ref _delivered);

    /// <summary>When the next pass may send after a failure (<see cref="DateTimeOffset.MinValue"/> when not waiting).</summary>
    public DateTimeOffset NotBefore => _notBefore;

    /// <summary>Queues an event durably and wakes the delivery loop. Never throws.</summary>
    public bool Enqueue(RecipeChangedEventDto changeEvent)
    {
        string stored;
        try
        {
            stored = _protector.Protect(JsonSerializer.Serialize(changeEvent, Json), _config.Config.SpoolEncryptionMode);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fail closed: the configuration asks for encryption, so the event is never stored in clear text.
            Interlocked.Increment(ref _rejected);
            _logger.LogError(ex, "Could not encrypt a recipe change event for the outbox ({Mode}); event dropped.", _config.Config.SpoolEncryptionMode);
            return false;
        }

        string? file;
        string? error;
        int droppedNow = 0;
        lock (_enqueueLock)
        {
            var files = _queue.ListFiles();
            for (int i = 0; i <= files.Count - MaxRecords; i++)
            {
                _queue.Remove(files[i]);
                droppedNow++;
            }
            file = _queue.TryEnqueue(stored, MaxBytes, out error);
        }

        if (droppedNow > 0)
        {
            Interlocked.Add(ref _droppedByCount, droppedNow);
            if (_drops.Fail(out _, out _))
            {
                _logger.LogWarning("The recipe event outbox is full ({Max} events); dropped the oldest ({Dropped} dropped since start). The backend has not taken recipe events for a while: check BackendUrl.",
                    MaxRecords, DroppedEvents);
            }
        }

        if (file == null)
        {
            Interlocked.Increment(ref _rejected);
            _logger.LogError("Could not queue a recipe change event in {Path}: {Error}", _queue.Directory, error);
            return false;
        }

        if (_wake.CurrentCount == 0)
        {
            try { _wake.Release(); } catch (SemaphoreFullException) { }
        }
        return true;
    }

    /// <summary>Exponential back-off after <paramref name="consecutiveFailures"/> failed passes.</summary>
    public static TimeSpan BackoffFor(int consecutiveFailures)
    {
        if (consecutiveFailures <= 0) return TimeSpan.Zero;
        double seconds = InitialBackoff.TotalSeconds * Math.Pow(2, Math.Min(consecutiveFailures - 1, 16));
        return seconds >= MaxBackoff.TotalSeconds ? MaxBackoff : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Sends the queued events, oldest first, until one fails or the queue is empty; ignores the back-off (the loop
    /// applies it). Returns the number delivered.
    /// </summary>
    public async Task<int> DeliverPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!await _deliverGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return 0;
        try
        {
            int delivered = 0;
            string backendUrl = _config.Config.BackendUrl;
            if (string.IsNullOrWhiteSpace(backendUrl)) return 0; // kept until a BackendUrl is set
            string url = $"{backendUrl.TrimEnd('/')}/api/v1/DiagnosticSnapshot/recipe-changed";

            foreach (var file in _queue.ListFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = _queue.Read(file);
                if (!record.IsValid)
                {
                    if (record.Defect == FileDefect.Missing) continue;
                    if (record.Defect == FileDefect.Unreadable) break; // locked: keep the order, retry later
                    _queue.SetAside(file, record.Defect, record.Detail);
                    continue;
                }
                if (!_protector.TryUnprotect(record.Payload!, out var stored, out var decryptError))
                {
                    _queue.SetAside(file, FileDefect.Invalid, decryptError);
                    continue;
                }
                RecipeChangedEventDto? changeEvent;
                try
                {
                    changeEvent = JsonSerializer.Deserialize<RecipeChangedEventDto>(stored, Json);
                }
                catch (JsonException ex)
                {
                    changeEvent = null;
                    decryptError = ex.Message;
                }
                if (changeEvent == null)
                {
                    _queue.SetAside(file, FileDefect.Invalid, decryptError ?? "not a recipe change event");
                    continue;
                }
                if (SendingIdentity(changeEvent) is not { } machineIdentifier)
                {
                    // Kept in order until the agent has an identity; a host name would name no device (or the wrong one).
                    Failed(null);
                    if (_deliveryFailures.Fail(out _, out _))
                    {
                        _logger.LogWarning("Recipe change events wait in the outbox: the agent has no machine identity to send them under ({Pending} event(s)).", _queue.Count);
                    }
                    break;
                }
                changeEvent.MachineIdentifier = machineIdentifier;
                string json = JsonSerializer.Serialize(changeEvent, Json);

                int status;
                TimeSpan? retryAfter = null;
                try
                {
                    var body = Encoding.UTF8.GetBytes(json);
                    using var request = new HttpRequestMessage(HttpMethod.Post, url);
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                    // Signed with the device key when the agent has its certificate, else the shared agent key.
                    foreach (var (name, value) in _credentials.HeadersFor(HttpMethod.Post, new Uri(url), body)) request.Headers.Add(name, value);
                    using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    if (status == 429)
                    {
                        var header = response.Headers.RetryAfter;
                        retryAfter = header?.Delta ?? (header?.Date is { } date ? date - _clock.GetUtcNow() : null);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Unreachable host, timeout, a BackendUrl that is not an http(s) URL.
                    Failed(null);
                    if (_deliveryFailures.Fail(out int failures, out _))
                    {
                        _logger.LogWarning("A recipe change event could not be sent to {Url} ({Error}, {Failures} failure(s) in a row); {Pending} event(s) wait in the outbox and are sent again. Recipe events and crash reports go over HTTP to BackendUrl, not over MQTT: check BackendUrl and the firewall.",
                            url, ex.Message, failures, _queue.Count);
                    }
                    break;
                }

                if (status is >= 200 and < 300)
                {
                    _queue.Remove(file);
                    delivered++;
                    Interlocked.Increment(ref _delivered);
                    _consecutiveFailures = 0;
                    _notBefore = DateTimeOffset.MinValue;
                    if (_deliveryFailures.Succeed(out var outage) > 0)
                    {
                        _logger.LogInformation("Recipe change events reach the backend again ({Url}) after {Minutes:0.#} min.", url, outage.TotalMinutes);
                    }
                    _drops.Succeed(out _);
                    continue;
                }

                if (status is 400 or 413 or 415 or 422)
                {
                    // The backend can never take this event: it must not block the ones behind it.
                    _queue.SetAside(file, FileDefect.Invalid, $"refused by the backend ({status})");
                    continue;
                }

                Failed(retryAfter);
                if (_deliveryFailures.Fail(out int refusals, out _))
                {
                    _logger.LogWarning("The backend refused a recipe change event ({Status} from {Url}, {Failures} failure(s) in a row); {Pending} event(s) wait in the outbox and are sent again. Check BackendUrl and HEIMDALL_AGENT_KEY.",
                        status, url, refusals, _queue.Count);
                }
                break;
            }
            return delivered;
        }
        finally
        {
            _deliverGate.Release();
        }
    }

    /// <summary>
    /// The identifier to send <paramref name="changeEvent"/> under: the agent's identity now; without an identity service,
    /// the stored one unless it is empty or the host name. Null when there is none.
    /// </summary>
    private string? SendingIdentity(RecipeChangedEventDto changeEvent)
    {
        if (_identity != null)
        {
            try
            {
                return _identity.MachineIdentifier is { Length: > 0 } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "The machine identity is not available for recipe change events.");
                return null;
            }
        }
        string storedId = changeEvent.MachineIdentifier?.Trim() ?? string.Empty;
        if (storedId.Length == 0 || string.Equals(storedId, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return null;
        return storedId;
    }

    private void Failed(TimeSpan? retryAfter)
    {
        _consecutiveFailures++;
        var wait = BackoffFor(_consecutiveFailures);
        if (retryAfter is { } r && r > wait) wait = r > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : r;
        _notBefore = _clock.GetUtcNow() + wait;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var wait = _notBefore - _clock.GetUtcNow();
                if (wait > TimeSpan.Zero)
                {
                    // Backing off: a new event does not cut the wait short (it would hammer an unreachable backend).
                    await Task.Delay(wait, _clock, stoppingToken).ConfigureAwait(false);
                }
                if (_queue.Count > 0) await DeliverPendingAsync(stoppingToken).ConfigureAwait(false);
                if (_notBefore > _clock.GetUtcNow()) continue;
                await _wake.WaitAsync(IdlePoll, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Recipe event outbox pass failed; retrying.");
                Failed(null);
            }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_ownsHttp) _http.Dispose();
        _wake.Dispose();
        _deliverGate.Dispose();
    }
}
