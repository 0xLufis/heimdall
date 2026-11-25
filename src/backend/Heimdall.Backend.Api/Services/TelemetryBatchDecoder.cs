using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;

namespace Heimdall.Backend.Api.Services;

/// <summary>
/// Unpacks the <c>payload_bytes</c> of a <c>TelemetryBatchRequest</c> (MQTT channel <c>telemetry</c>):
/// optional gzip / deflate / brotli compression, then either a protobuf <c>TelemetryDataBatch</c> or a
/// JSON array of <c>TelemetryDataPoint</c> (protobuf JSON mapping). zstd is not supported (no codec in the
/// backend). Decompressed size is capped at <see cref="MaxDecodedBytes"/> against compression bombs.
/// </summary>
public static class TelemetryBatchDecoder
{
    public const int MaxDecodedBytes = 16 * 1024 * 1024;

    public static IReadOnlyList<TelemetryDataPoint> Decode(byte[] payload, bool isCompressed, string? algorithm)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0) return Array.Empty<TelemetryDataPoint>();

        var raw = isCompressed ? Decompress(payload, (algorithm ?? "gzip").Trim().ToLowerInvariant()) : payload;
        if (raw.Length == 0) return Array.Empty<TelemetryDataPoint>();

        // JSON array (what the contract comment describes) or a protobuf TelemetryDataBatch.
        var first = FirstNonWhitespace(raw);
        if (first == (byte)'[') return ParseJsonArray(raw);
        if (first == (byte)'{') return ParseJsonArray(Encoding.UTF8.GetBytes("[" + Encoding.UTF8.GetString(raw) + "]"));

        var batch = TelemetryDataBatch.Parser.ParseFrom(raw);
        return batch.Points;
    }

    private static byte[] Decompress(byte[] payload, string algorithm)
    {
        using var input = new MemoryStream(payload);
        using Stream decoder = algorithm switch
        {
            "gzip" or "gz" => new GZipStream(input, CompressionMode.Decompress),
            "deflate" => new DeflateStream(input, CompressionMode.Decompress),
            "zlib" => new ZLibStream(input, CompressionMode.Decompress),
            "br" or "brotli" => new BrotliStream(input, CompressionMode.Decompress),
            "none" or "" => input,
            _ => throw new InvalidDataException($"Unsupported telemetry batch compression '{algorithm}'.")
        };

        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > MaxDecodedBytes)
                throw new InvalidDataException($"Telemetry batch exceeds {MaxDecodedBytes} bytes when decompressed.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static List<TelemetryDataPoint> ParseJsonArray(byte[] json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            throw new InvalidDataException("Telemetry batch JSON must be an array of data points.");
        var parser = new JsonParser(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));
        var points = new List<TelemetryDataPoint>(doc.RootElement.GetArrayLength());
        foreach (var element in doc.RootElement.EnumerateArray())
        {
            points.Add(parser.Parse<TelemetryDataPoint>(element.GetRawText()));
        }
        return points;
    }

    private static byte FirstNonWhitespace(byte[] data)
    {
        foreach (var b in data)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            return b;
        }
        return 0;
    }
}
