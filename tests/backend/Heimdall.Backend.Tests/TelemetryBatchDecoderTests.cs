using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;
using Xunit;

namespace Heimdall.Backend.Tests;

public class TelemetryBatchDecoderTests
{
    private static TelemetryDataBatch Batch() => new()
    {
        MachineIdentifier = "ipc-1",
        Points =
        {
            new TelemetryDataPoint { PointId = "p1", CanonicalKey = "MAIN.Temp", Value = new TelemetryValue { DoubleValue = 21.5 } },
            new TelemetryDataPoint { PointId = "p2", CanonicalKey = "MAIN.Run", Value = new TelemetryValue { BoolValue = true } },
        }
    };

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Fastest)) gz.Write(data);
        return output.ToArray();
    }

    [Fact]
    public void Decodes_UncompressedProtobufBatch()
    {
        var points = TelemetryBatchDecoder.Decode(Batch().ToByteArray(), false, "none");
        Assert.Equal(2, points.Count);
        Assert.Equal(21.5, points[0].Value.DoubleValue);
    }

    [Fact]
    public void Decodes_GzipJsonArray()
    {
        var json = "[" + JsonFormatter.Default.Format(Batch().Points[0]) + "," + JsonFormatter.Default.Format(Batch().Points[1]) + "]";
        var points = TelemetryBatchDecoder.Decode(Gzip(Encoding.UTF8.GetBytes(json)), true, "gzip");
        Assert.Equal(2, points.Count);
        Assert.True(points[1].Value.BoolValue);
    }

    [Fact]
    public void Rejects_UnsupportedCompression_AndBombs()
    {
        Assert.Throws<InvalidDataException>(() => TelemetryBatchDecoder.Decode(new byte[] { 1, 2, 3 }, true, "zstd"));
        var bomb = Gzip(new byte[TelemetryBatchDecoder.MaxDecodedBytes + 1]);
        Assert.Throws<InvalidDataException>(() => TelemetryBatchDecoder.Decode(bomb, true, "gzip"));
    }
}
