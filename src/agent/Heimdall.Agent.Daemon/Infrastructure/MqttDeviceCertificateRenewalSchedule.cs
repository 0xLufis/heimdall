namespace Heimdall.Agent.Daemon.Infrastructure;

using System;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// When the agent asks to renew its MQTT device certificate. The window opens a third of the lifetime before expiry, but
/// at most 30 days before (a 365-day certificate: 30 days before; a 30-day one: 10 days before), moved earlier by a
/// fixed per-device share of up to a tenth of that window, so that a fleet enrolled on one day does not renew in the same
/// minute. Failed or unanswered requests are repeated after 15 minutes, doubling up to 12 hours, with random jitter. The
/// backend issues at most one renewal per device per 12 hours, so a retry while the renewed certificate is on its way is
/// harmless.
/// </summary>
public static class MqttDeviceCertificateRenewalSchedule
{
    /// <summary>The window never opens earlier than this before expiry.</summary>
    public static readonly TimeSpan MaxRenewBefore = TimeSpan.FromDays(30);

    /// <summary>First retry delay.</summary>
    public static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>Longest retry delay.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(12);

    /// <summary>The time from which the certificate valid from <paramref name="notBefore"/> to <paramref name="notAfter"/> is renewed.</summary>
    public static DateTimeOffset DueAt(DateTimeOffset notBefore, DateTimeOffset notAfter, string machineIdentifier)
    {
        var lifetime = notAfter - notBefore;
        if (lifetime <= TimeSpan.Zero) return notBefore;
        var before = lifetime / 3;
        if (before > MaxRenewBefore) before = MaxRenewBefore;
        var spread = before * (0.1 * DeviceFraction(machineIdentifier));
        return notAfter - before - spread;
    }

    /// <summary>The wait after the <paramref name="attempt"/>-th request (1-based), with ±20 % jitter.</summary>
    public static TimeSpan RetryDelay(int attempt, double? jitter = null)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 16);
        var delay = InitialRetryDelay * Math.Pow(2, exponent);
        if (delay > MaxRetryDelay) delay = MaxRetryDelay;
        var factor = 0.8 + 0.4 * (jitter ?? Random.Shared.NextDouble());
        return delay * factor;
    }

    /// <summary>A stable number in [0, 1) per device.</summary>
    private static double DeviceFraction(string machineIdentifier)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(machineIdentifier ?? string.Empty));
        return BitConverter.ToUInt32(hash, 0) / (uint.MaxValue + 1.0);
    }
}
