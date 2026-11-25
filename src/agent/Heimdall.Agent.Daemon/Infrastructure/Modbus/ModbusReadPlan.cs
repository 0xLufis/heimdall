namespace Heimdall.Agent.Daemon.Infrastructure.Modbus;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Heimdall.Agent.Daemon.Configuration;

/// <summary>Modbus data areas (function codes 01-04).</summary>
public enum ModbusArea
{
    Coil,
    DiscreteInput,
    HoldingRegister,
    InputRegister
}

/// <summary>Register data types a point can decode to.</summary>
public enum ModbusDataType
{
    Bool,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Float32
}

/// <summary>One configured point with its parsed address, area, type and word order.</summary>
public sealed record ModbusPoint(PlcPointConfig Config, ModbusArea Area, ushort Address, ModbusDataType DataType, EndiannessFormat WordOrder)
{
    /// <summary>Registers (or bits) the point occupies.</summary>
    public ushort Length => DataType is ModbusDataType.Int32 or ModbusDataType.UInt32 or ModbusDataType.Float32 ? (ushort)2 : (ushort)1;
}

/// <summary>One request: a contiguous range of one area and the points decoded from it.</summary>
public sealed record ModbusRequest(ModbusArea Area, ushort Start, ushort Count, IReadOnlyList<ModbusPoint> Points);

/// <summary>
/// Parses the configured points and merges neighbouring ones of the same area into as few requests
/// as possible (<see cref="ModbusEndiannessConverter.OptimizeRegisterBlocks"/>), then decodes the
/// responses: registers big-endian on the wire, 32-bit values in the point's word order, bits packed
/// least significant first.
/// </summary>
public static class ModbusReadPlan
{
    /// <summary>Largest number of coils / discrete inputs read at once (protocol limit 2000).</summary>
    public const int MaxBitsPerRead = 2000;

    public static IReadOnlyList<string> Areas { get; } = Enum.GetNames<ModbusArea>();
    public static IReadOnlyList<string> DataTypes { get; } = Enum.GetNames<ModbusDataType>();
    public static IReadOnlyList<string> WordOrders { get; } = new[] { "ABCD", "CDAB", "BADC", "DCBA" };

    /// <summary>Parses one point; throws <see cref="ArgumentException"/> with a readable reason.</summary>
    public static ModbusPoint Parse(PlcPointConfig point)
    {
        var area = ParseEnum(point.Area, ModbusArea.HoldingRegister, "area");
        bool bitArea = area is ModbusArea.Coil or ModbusArea.DiscreteInput;
        var type = ParseEnum(point.DataType, bitArea ? ModbusDataType.Bool : ModbusDataType.UInt16, "data type");
        if (bitArea != (type == ModbusDataType.Bool))
        {
            throw new ArgumentException(bitArea
                ? $"{area} points are Bool"
                : $"data type Bool needs area Coil or DiscreteInput");
        }

        var order = ParseWordOrder(point.WordOrder);
        if (!int.TryParse((point.Address ?? string.Empty).Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var address) ||
            address < 0 || address > ushort.MaxValue)
        {
            throw new ArgumentException($"address '{point.Address}' is not a register number 0..65535");
        }

        var parsed = new ModbusPoint(point, area, (ushort)address, type, order);
        if (address + parsed.Length - 1 > ushort.MaxValue) throw new ArgumentException($"address {address} + {parsed.Length} registers is beyond 65535");
        return parsed;
    }

    public static EndiannessFormat ParseWordOrder(string? text) => (text ?? "ABCD").Trim().ToUpperInvariant() switch
    {
        "ABCD" => EndiannessFormat.ABCD_BigEndian,
        "CDAB" => EndiannessFormat.CDAB_MidBigEndian_WordSwap,
        "BADC" => EndiannessFormat.BADC_MidLittle_ByteSwap,
        "DCBA" => EndiannessFormat.DCBA_LittleEndian,
        _ => throw new ArgumentException($"word order '{text}' is not one of {string.Join(", ", WordOrders)}")
    };

    /// <summary>Builds the requests for the configured points.</summary>
    public static IReadOnlyList<ModbusRequest> Build(IEnumerable<PlcPointConfig> points, int maxRegistersPerRead, int maxGap)
    {
        var parsed = points.Select(Parse).ToList();
        var requests = new List<ModbusRequest>();
        foreach (var group in parsed.GroupBy(p => p.Area))
        {
            bool bits = group.Key is ModbusArea.Coil or ModbusArea.DiscreteInput;
            ushort max = (ushort)(bits ? MaxBitsPerRead : Math.Clamp(maxRegistersPerRead, 2, 125));
            ushort gap = (ushort)Math.Clamp(bits ? Math.Max(maxGap, 16) : maxGap, 0, 125);
            var byField = group.ToDictionary(p => p.Config.Field, StringComparer.Ordinal);
            var blocks = ModbusEndiannessConverter.OptimizeRegisterBlocks(
                group.Select(p => new ModbusTagRequest(p.Config.Field, p.Address, p.Length)), max, gap);
            requests.AddRange(blocks.Select(b => new ModbusRequest(group.Key, b.StartAddress, b.TotalLength,
                b.Tags.Select(t => byField[t.TagName]).ToList())));
        }
        return requests;
    }

    /// <summary>Decodes one point from a response of <paramref name="request"/>.</summary>
    public static object Decode(ModbusRequest request, ModbusPoint point, ReadOnlySpan<byte> response)
    {
        int offset = point.Address - request.Start;
        if (point.DataType == ModbusDataType.Bool)
        {
            int byteIndex = offset / 8;
            if (byteIndex >= response.Length) throw new FormatException("response too short");
            return (response[byteIndex] & (1 << (offset % 8))) != 0;
        }

        int byteOffset = offset * 2;
        if (byteOffset + (point.Length * 2) > response.Length) throw new FormatException("response too short");
        ushort reg0 = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(byteOffset, 2));
        if (point.Length == 1)
        {
            return point.DataType == ModbusDataType.Int16 ? (object)unchecked((short)reg0) : reg0;
        }

        ushort reg1 = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(byteOffset + 2, 2));
        return point.DataType switch
        {
            // Boxed per arm: a switch expression over int / uint / float would widen all three to float.
            ModbusDataType.Int32 => (object)ModbusEndiannessConverter.RegistersToInt32(reg0, reg1, point.WordOrder),
            ModbusDataType.UInt32 => (object)ModbusEndiannessConverter.RegistersToUInt32(reg0, reg1, point.WordOrder),
            _ => (object)ModbusEndiannessConverter.RegistersToFloat32(reg0, reg1, point.WordOrder)
        };
    }

    private static T ParseEnum<T>(string? text, T fallback, string what) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (Enum.TryParse<T>(text.Trim(), ignoreCase: true, out var value) && Enum.IsDefined(value)) return value;
        throw new ArgumentException($"{what} '{text}' is not one of {string.Join(", ", Enum.GetNames<T>())}");
    }
}
