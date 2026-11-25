namespace Heimdall.Agent.Daemon.CommandHandling;

using System;
using System.Collections.Generic;
using System.Linq;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Contracts.Security;
using Microsoft.Extensions.Logging;

/// <summary>Remembers command nonces until their command has expired, so a signed command executes once.</summary>
public interface ICommandReplayGuard
{
    /// <summary>
    /// Records <paramref name="nonce"/> (valid until <paramref name="expiresAt"/>). False when it was
    /// already recorded and has not expired: the command is a replay.
    /// </summary>
    bool TryRegister(string nonce, DateTimeOffset expiresAt, DateTimeOffset now);
}

/// <summary>On-disk form of <see cref="CommandReplayGuard"/>: nonce to expiry (Unix milliseconds).</summary>
public sealed class CommandNonceLedger
{
    public Dictionary<string, long> Nonces { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// <see cref="ICommandReplayGuard"/> persisted in <c>state/command-nonces.json</c>
/// (<see cref="DurableJsonFile{T}"/>), so a restart does not reopen the replay window. Entries are
/// dropped once their command has expired (plus <see cref="CommandEnvelope.MaxClockSkew"/>); beyond
/// <see cref="MaxEntries"/> the soonest-expiring entries are dropped first. Without a path the guard
/// only lives in memory (tests).
/// </summary>
public sealed class CommandReplayGuard : ICommandReplayGuard
{
    /// <summary>Upper bound of remembered nonces (commands are rare; this is far above any real rate).</summary>
    public const int MaxEntries = 4096;

    private readonly object _lock = new();
    private readonly DurableJsonFile<CommandNonceLedger>? _file;
    private readonly ILogger? _logger;
    private readonly Dictionary<string, long> _nonces;

    public CommandReplayGuard(string? path = null, ILogger? logger = null)
    {
        _logger = logger;
        _file = path == null ? null : new DurableJsonFile<CommandNonceLedger>(path);
        var loaded = _file?.Load();
        _nonces = loaded?.Value?.Nonces is { } stored
            ? new Dictionary<string, long>(stored, StringComparer.Ordinal)
            : new Dictionary<string, long>(StringComparer.Ordinal);
        if (loaded?.Recovered == true)
        {
            _logger?.LogWarning("Command nonce ledger {Path} was damaged ({Detail}); continuing from {Origin}.", path, loaded.Detail, loaded.Origin);
        }
    }

    /// <summary>Number of remembered nonces.</summary>
    public int Count { get { lock (_lock) return _nonces.Count; } }

    public bool TryRegister(string nonce, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        lock (_lock)
        {
            var horizon = (now - CommandEnvelope.MaxClockSkew).ToUnixTimeMilliseconds();
            foreach (var stale in _nonces.Where(e => e.Value < horizon).Select(e => e.Key).ToList())
            {
                _nonces.Remove(stale);
            }

            if (_nonces.ContainsKey(nonce)) return false;

            _nonces[nonce] = expiresAt.ToUnixTimeMilliseconds();
            if (_nonces.Count > MaxEntries)
            {
                foreach (var oldest in _nonces.OrderBy(e => e.Value).Take(_nonces.Count - MaxEntries).Select(e => e.Key).ToList())
                {
                    _nonces.Remove(oldest);
                }
            }

            if (_file != null && !_file.TrySave(new CommandNonceLedger { Nonces = new Dictionary<string, long>(_nonces) }, out var error))
            {
                _logger?.LogWarning("Could not persist the command nonce ledger: {Error}. Replay protection holds until the agent restarts.", error);
            }
            return true;
        }
    }
}
