using System.Collections.Generic;
using Heimdall.Agent.Daemon.Infrastructure.Modbus;
using Xunit;

namespace Heimdall.Backend.Tests;

public class ModbusEndiannessConverterTests
{
    [Fact]
    public void ModbusEndiannessConverter_DecodesCdabFloatAndBatchesRegisters()
    {
        // 123.456f in IEEE 754 Big-Endian is: 0x42, 0xF6, 0xE9, 0x79
        // In CDAB (word-swapped) representation: Reg0 = 0xE979 (59769), Reg1 = 0x42F6 (17142)
        ushort reg0 = 0xE979;
        ushort reg1 = 0x42F6;

        float result = ModbusEndiannessConverter.RegistersToFloat32(reg0, reg1, EndiannessFormat.CDAB_MidBigEndian_WordSwap);
        Assert.InRange(result, 123.455f, 123.457f);

        // Test contiguous register block optimizer
        var tagRequests = new List<ModbusTagRequest>
        {
            new("Speed", 100, 2),
            new("Temp", 102, 2),
            new("Pressure", 105, 2), // Small gap of 1 register
            new("HighVoltage", 200, 2) // Large gap -> separate block
        };

        var blocks = ModbusEndiannessConverter.OptimizeRegisterBlocks(tagRequests, maxBlockSize: 50, maxGapAllowance: 5);

        // Should produce 2 optimized blocks
        Assert.Equal(2, blocks.Count);
        Assert.Equal(100, blocks[0].StartAddress);
        Assert.Equal(7, blocks[0].TotalLength); // Address 100 to 107
        Assert.Equal(3, blocks[0].Tags.Count);

        Assert.Equal(200, blocks[1].StartAddress);
        Assert.Equal(2, blocks[1].TotalLength);
        Assert.Single(blocks[1].Tags);
    }

    [Theory]
    [InlineData(65534, 1, 65535, 1, 2)]  // two UInt16 at the top of the register space
    [InlineData(65530, 1, 65534, 2, 6)]  // an Int32 in the last two registers
    public void OptimizeRegisterBlocks_APointEndingAtTheLastRegister_ExtendsTheBlock(int first, int firstLength, int last, int lastLength, int count)
    {
        var blocks = ModbusEndiannessConverter.OptimizeRegisterBlocks(new List<ModbusTagRequest>
        {
            new("A", (ushort)first, (ushort)firstLength),
            new("B", (ushort)last, (ushort)lastLength)
        }, maxBlockSize: 120, maxGapAllowance: 5);

        var block = Assert.Single(blocks);
        Assert.Equal(first, block.StartAddress);
        Assert.Equal(count, block.TotalLength);
        Assert.Equal(last + lastLength, block.StartAddress + block.TotalLength); // ends at 65536
    }

    [Fact]
    public void ReadPlan_DecodesPointsUpToRegister65535()
    {
        var points = new[]
        {
            new Heimdall.Agent.Daemon.Configuration.PlcPointConfig { Field = "A", Address = "65534" },
            new Heimdall.Agent.Daemon.Configuration.PlcPointConfig { Field = "B", Address = "65535" }
        };
        var request = Assert.Single(ModbusReadPlan.Build(points, 120, 5));
        Assert.Equal(2, request.Count);
        var response = new byte[] { 0x00, 0x07, 0x00, 0x09 };
        Assert.Equal((ushort)7, ModbusReadPlan.Decode(request, request.Points[0], response));
        Assert.Equal((ushort)9, ModbusReadPlan.Decode(request, request.Points[1], response)); // "response too short" before
    }
}
