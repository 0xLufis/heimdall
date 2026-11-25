namespace Heimdall.Backend.Api.Services.TelemetryHistory;

using System;
using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Helpers for the hand-written history upserts (<see cref="TelemetryHistoryRecorder"/>,
/// <see cref="ClientPcMetrics.ClientPcMetricsRecorder"/>).
/// </summary>
internal static class HistoryUpsert
{
    /// <summary>
    /// A parameter with an explicit store type. EF Core infers a raw-SQL parameter's type from its value, which fails for
    /// null (and for <see cref="DBNull"/>: "no store type mapping for properties of type 'DBNull'"), so every flush with an
    /// organisation-less row failed and its minutes piled up in memory.
    /// </summary>
    public static NpgsqlParameter Value(NpgsqlDbType type, object? value) => new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };

    /// <summary>A <c>timestamptz</c> parameter (Npgsql takes UTC values only).</summary>
    public static NpgsqlParameter Time(DateTimeOffset value) => Value(NpgsqlDbType.TimestampTz, value.ToUniversalTime());

    /// <summary>
    /// True when the database could not be reached or asked for a retry (connection lost, timeout, server shutting down):
    /// the same rows may be written later. Anything else means the database refuses the rows themselves.
    /// </summary>
    public static bool IsTransient(Exception ex) =>
        ex is TimeoutException || ex is DbException { IsTransient: true } || (ex.InnerException is { } inner && IsTransient(inner));
}
