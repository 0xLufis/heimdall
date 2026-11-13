using System.Collections.Generic;
using App.Agent.Daemon.Infrastructure.Modbus;
using Xunit;

namespace App.Backend.Tests;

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
}
