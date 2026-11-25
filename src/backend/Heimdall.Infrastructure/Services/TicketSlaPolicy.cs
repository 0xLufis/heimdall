namespace Heimdall.Infrastructure.Services;

using System.Text.Json;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Resolution targets per ticket priority. Stored as the system setting <see cref="SettingKey"/>
/// (<c>{ "criticalHours": 12, "highHours": 24, "mediumHours": 72, "lowHours": 168 }</c>); missing or
/// invalid values fall back to <see cref="Default"/>. A ticket's <see cref="MaintenanceTicket.SlaDueAt"/> is
/// its creation time plus the target of its priority, set by the backend on create and on a priority change.
/// </summary>
public sealed record TicketSlaPolicy
{
    /// <summary>Key and category of the <c>system_settings</c> row.</summary>
    public const string SettingKey = "TicketSlaPolicy";

    /// <summary>
    /// An open ticket is "at risk" once less than this share of its resolution window remains
    /// (SLA warnings in the fleet summary).
    /// </summary>
    public const double AtRiskRemainingFraction = 0.25;

    /// <summary>Longest target accepted from the setting (one year).</summary>
    public const double MaxHours = 24 * 365;

    public double CriticalHours { get; init; } = 12;
    public double HighHours { get; init; } = 24;
    public double MediumHours { get; init; } = 72;
    public double LowHours { get; init; } = 168;

    public static TicketSlaPolicy Default { get; } = new();

    /// <summary>Resolution window of <paramref name="priority"/> (unknown priorities: Medium).</summary>
    public TimeSpan WindowFor(string? priority) => TimeSpan.FromHours((priority ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "critical" => CriticalHours,
        "high" => HighHours,
        "low" => LowHours,
        _ => MediumHours
    });

    /// <summary>Due time of a ticket of <paramref name="priority"/> created at <paramref name="createdAt"/>.</summary>
    public DateTimeOffset DueAt(string? priority, DateTimeOffset createdAt) => createdAt + WindowFor(priority);

    /// <summary>Reads the stored JSON; each missing, non-positive or oversized value keeps its default.</summary>
    public static TicketSlaPolicy Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Default;
            return new TicketSlaPolicy
            {
                CriticalHours = Read(document.RootElement, nameof(CriticalHours), Default.CriticalHours),
                HighHours = Read(document.RootElement, nameof(HighHours), Default.HighHours),
                MediumHours = Read(document.RootElement, nameof(MediumHours), Default.MediumHours),
                LowHours = Read(document.RootElement, nameof(LowHours), Default.LowHours)
            };
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>The policy stored in <paramref name="db"/>, or <see cref="Default"/>.</summary>
    public static async Task<TicketSlaPolicy> LoadAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        var json = await db.SystemSettings.AsNoTracking()
            .Where(s => s.Key == SettingKey || s.Category == SettingKey)
            .Select(s => s.ValueJson)
            .FirstOrDefaultAsync(cancellationToken);
        return Parse(json);
    }

    private static double Read(JsonElement root, string name, double fallback)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetDouble(out var hours)
                && hours > 0 && hours <= MaxHours)
            {
                return hours;
            }
        }
        return fallback;
    }
}
