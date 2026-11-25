namespace Heimdall.Backend.Api.Services;

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// The <c>Idempotency-Key</c> request header of the ticket-creation endpoints (<c>POST api/v1/tickets</c>,
/// <c>POST api/v1/terminal/tickets</c>). A kiosk generates one key per dispatch and keeps it when the operator retries
/// after a timeout, so a ticket the first attempt already created is not created twice. A repeat with the same key from
/// the same caller (user and organisation, or workstation) within <see cref="Window"/> creates nothing and answers with
/// the ticket of the first request (same status code and body shape); a repeat while the first is still being processed
/// waits briefly for it, else answers 409. The record lives in the distributed cache (<see cref="ICacheService"/>), so it
/// holds across backend instances that share the cache; within an instance the check-and-reserve step is serialised, across
/// instances two requests arriving within the same few milliseconds could both create (the cache has no atomic insert).
/// </summary>
public static class IdempotentCreation
{
    public const string HeaderName = "Idempotency-Key";
    public const int MaxKeyLength = 128;

    /// <summary>How long a key is remembered after its ticket was created.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>How long a reservation lasts when its request dies without finishing.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(2);

    /// <summary>How long a repeat waits for the first request to finish before it answers 409.</summary>
    public static readonly TimeSpan ConcurrentWait = TimeSpan.FromSeconds(3);

    /// <summary>The cache record of a key: a reservation (no ticket yet) or the created ticket.</summary>
    public sealed record Entry(Guid Attempt, Guid? TicketId);

    private static readonly SemaphoreSlim[] Locks = CreateLocks();

    private static SemaphoreSlim[] CreateLocks()
    {
        var locks = new SemaphoreSlim[64];
        for (var i = 0; i < locks.Length; i++) locks[i] = new SemaphoreSlim(1, 1);
        return locks;
    }

    /// <summary>
    /// Reads the header: true with a null key when it is absent; true with the key when it holds 1 to 128 printable ASCII
    /// characters; false (answer 400) otherwise, also for a header sent twice.
    /// </summary>
    public static bool TryRead(HttpRequest? request, out string? key)
    {
        key = null;
        if (request == null || !request.Headers.TryGetValue(HeaderName, out var values)) return true;
        if (values.Count != 1 || values[0] is not { Length: > 0 and <= MaxKeyLength } value) return false;
        foreach (var c in value)
        {
            if (c < 0x20 || c > 0x7E) return false;
        }
        key = value;
        return true;
    }

    /// <summary>The 400 answer for an unusable header.</summary>
    public static BadRequestObjectResult InvalidKey(ControllerBase controller) =>
        controller.BadRequest(new ApiError(ErrorCode.InvalidInput, $"{HeaderName} must be 1 to {MaxKeyLength} printable ASCII characters."));

    /// <summary>
    /// Runs <paramref name="create"/> once per key and caller. <paramref name="create"/> returns its answer and the id of the
    /// ticket it created (null when it created none: the key is released, so a corrected request can use it again);
    /// <paramref name="replay"/> answers a repeat with that ticket (null when the ticket is gone).
    /// </summary>
    public static async Task<ActionResult> RunAsync(ICacheService cache, ControllerBase controller, string caller, string key,
        Func<Task<(ActionResult Result, Guid? TicketId)>> create, Func<Guid, Task<ActionResult?>> replay)
    {
        var cacheKey = CacheKey(caller, key);
        var attempt = Guid.NewGuid();
        var gate = Locks[(StringComparer.Ordinal.GetHashCode(cacheKey) & int.MaxValue) % Locks.Length];
        for (var round = 0; ; round++)
        {
            Entry? existing;
            await gate.WaitAsync();
            try
            {
                existing = await cache.GetAsync<Entry>(cacheKey);
                if (existing == null) await cache.SetAsync(cacheKey, new Entry(attempt, null), PendingLifetime);
            }
            finally
            {
                gate.Release();
            }
            if (existing == null) break; // reserved: this request creates the ticket

            // A repeat: answer with the first request's ticket, once it has one.
            var deadline = DateTimeOffset.UtcNow + ConcurrentWait;
            while (existing is { TicketId: null } && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                existing = await cache.GetAsync<Entry>(cacheKey);
            }
            if (existing?.TicketId is { } ticketId)
            {
                return await replay(ticketId)
                       ?? controller.Conflict(new ApiError(ErrorCode.DuplicateEntity, $"The ticket created for this {HeaderName} no longer exists."));
            }
            // The first request ended without a ticket (refused or failed) and released the key: try once more to reserve it.
            if (existing != null || round > 0)
            {
                return controller.Conflict(new ApiError(ErrorCode.DuplicateEntity,
                    $"A request with this {HeaderName} is still being processed; check the ticket list before sending it again."));
            }
        }

        try
        {
            var (result, ticketId) = await create();
            if (ticketId is { } created) await cache.SetAsync(cacheKey, new Entry(attempt, created), Window);
            else await cache.RemoveAsync(cacheKey);
            return result;
        }
        catch
        {
            await cache.RemoveAsync(cacheKey);
            throw;
        }
    }

    /// <summary>The cache key of a key and caller (hashed: the key is client text).</summary>
    public static string CacheKey(string caller, string key) =>
        "idempotency:ticket:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(caller + "\n" + key))).ToLowerInvariant();
}
