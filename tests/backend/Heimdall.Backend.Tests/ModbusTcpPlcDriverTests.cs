using System.Net;
using System.Net.Sockets;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Modbus;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using FluentModbus;
using Microsoft.Extensions.Logging.Abstractions;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Modbus TCP driver: read planning and decoding (hermetic), and polling a real Modbus TCP server
/// (FluentModbus' in-process server on a loopback port): unit id, all four areas, 32-bit word
/// orders, scaling, exception responses and reconnect.
/// </summary>
public sealed class ModbusTcpPlcDriverTests
{
    private static PlcPointConfig Point(string field, int address, string? area = null, string? type = null, string? order = null, double scale = 1, double offset = 0) =>
        new() { Field = field, Address = address.ToString(), Area = area, DataType = type, WordOrder = order, Scale = scale, Offset = offset };

    [Theory]
    [InlineData("ABCD", 0x42F6, 0xE979)]
    [InlineData("CDAB", 0xE979, 0x42F6)]
    [InlineData("BADC", 0xF642, 0x79E9)]
    [InlineData("DCBA", 0x79E9, 0xF642)]
    public void Float32_IsDecodedInEveryWordOrder(string order, int reg0, int reg1)
    {
        var format = ModbusReadPlan.ParseWordOrder(order);
        Assert.InRange(ModbusEndiannessConverter.RegistersToFloat32((ushort)reg0, (ushort)reg1, format), 123.455f, 123.457f);
    }

    [Fact]
    public void Int32_HonoursEveryWordOrder()
    {
        // -2 = 0xFFFFFFFE; 100000 = 0x000186A0
        Assert.Equal(-2, ModbusEndiannessConverter.RegistersToInt32(0xFFFF, 0xFFFE, EndiannessFormat.ABCD_BigEndian));
        Assert.Equal(100000, ModbusEndiannessConverter.RegistersToInt32(0x86A0, 0x0001, EndiannessFormat.CDAB_MidBigEndian_WordSwap));
        Assert.Equal(100000, ModbusEndiannessConverter.RegistersToInt32(0x0100, 0xA086, EndiannessFormat.BADC_MidLittle_ByteSwap));
        Assert.Equal(100000, ModbusEndiannessConverter.RegistersToInt32(0xA086, 0x0100, EndiannessFormat.DCBA_LittleEndian));
        Assert.Equal(4_294_967_294u, ModbusEndiannessConverter.RegistersToUInt32(0xFFFF, 0xFFFE, EndiannessFormat.ABCD_BigEndian));
    }

    [Fact]
    public void Plan_MergesNeighboursPerArea_AndRejectsInconsistentPoints()
    {
        var requests = ModbusReadPlan.Build(new[]
        {
            Point("a", 100, type: "Float32"),
            Point("b", 103),
            Point("c", 300),
            Point("d", 0, area: "Coil"),
            Point("e", 9, area: "Coil"),
            Point("f", 5, area: "InputRegister", type: "Int16")
        }, maxRegistersPerRead: 120, maxGap: 5);

        Assert.Equal(4, requests.Count);
        var first = requests.Single(r => r.Area == ModbusArea.HoldingRegister && r.Start == 100);
        Assert.Equal(4, first.Count);
        Assert.Equal(new[] { "a", "b" }, first.Points.Select(p => p.Config.Field));
        Assert.Contains(requests, r => r.Area == ModbusArea.HoldingRegister && r.Start == 300 && r.Count == 1);
        Assert.Contains(requests, r => r.Area == ModbusArea.Coil && r.Start == 0 && r.Count == 10);

        Assert.Throws<ArgumentException>(() => ModbusReadPlan.Parse(Point("x", 1, area: "Coil", type: "Float32")));
        Assert.Throws<ArgumentException>(() => ModbusReadPlan.Parse(Point("x", 1, type: "Bool")));
        Assert.Throws<ArgumentException>(() => ModbusReadPlan.Parse(Point("x", 65535, type: "Int32")));
        Assert.Throws<ArgumentException>(() => ModbusReadPlan.Parse(new PlcPointConfig { Field = "x", Address = "40001x" }));
        Assert.Throws<ArgumentException>(() => ModbusReadPlan.Parse(Point("x", 1, order: "AB")));
    }

    [Theory]
    [InlineData("10.0.0.7", "10.0.0.7", 502)]
    [InlineData("plc-3:1502", "plc-3", 1502)]
    [InlineData("modbus+tcp://10.0.0.7:503/", "10.0.0.7", 503)]
    [InlineData("[fe80::1]:5020", "fe80::1", 5020)]
    public void Endpoint_IsHostAndOptionalPort(string endpoint, string host, int port) =>
        Assert.Equal((host, port), ModbusTcpPlcDriver.ParseEndpoint(endpoint));

    // --- Real protocol against an in-process server -----------------------------------------------

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static ModbusTcpServer StartServer(int port, byte unit)
    {
        var server = new ModbusTcpServer();
        server.AddUnit(unit);
        // Registers from 50000 up do not exist on this "device": exception response IllegalDataAddress.
        server.RequestValidator = (_, _, address, _) => address >= 50000 ? ModbusExceptionCode.IllegalDataAddress : ModbusExceptionCode.OK;
        server.Start(new IPEndPoint(IPAddress.Loopback, port));
        // The server keeps registers in wire order (big endian).
        void Holding(int index, int value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(server.GetHoldingRegisterBuffer(unit).Slice(index * 2, 2), (ushort)value);
        Holding(0, 1480);      // UInt16 spindle rpm
        Holding(1, 0xFFF1);    // Int16 -15
        Holding(10, 0x42F6);   // Float32 123.456 ABCD
        Holding(11, 0xE979);
        Holding(20, 0x86A0);   // Int32 100000 CDAB
        Holding(21, 0x0001);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(server.GetInputRegisterBuffer(unit).Slice(3 * 2, 2), 615); // 61.5 °C as tenths
        server.GetCoils(unit)[0] = 0b0000_0101;  // coil 0 and 2 on
        server.GetDiscreteInputs(unit)[1] = 0b0000_0001; // input 8 on
        return server;
    }

    private static PlcDriverConfig ModbusConfig(int port, byte unit) => new()
    {
        Name = "press-1",
        Kind = PlcDriverKinds.ModbusTcp,
        Endpoint = $"127.0.0.1:{port}",
        PublishIntervalMs = 100,
        Modbus = new ModbusDriverOptions { UnitId = unit, PollIntervalMs = 50, TimeoutMs = 1000 },
        Points =
        {
            Point("SpindleRpm", 0),
            Point("Offset", 1, type: "Int16"),
            Point("PowerKw", 10, type: "Float32", order: "ABCD"),
            Point("PartsProduced", 20, type: "Int32", order: "CDAB"),
            Point("TemperatureC", 3, area: "InputRegister", scale: 0.1),
            Point("Running", 0, area: "Coil"),
            Point("Coil1", 1, area: "Coil"),
            Point("Coil2", 2, area: "Coil"),
            Point("DoorOpen", 8, area: "DiscreteInput")
        }
    };

    [Fact]
    public async Task Driver_PollsAllAreasOfTheConfiguredUnit()
    {
        int port = FreePort();
        using var server = StartServer(port, unit: 7);
        var driver = new ModbusTcpPlcDriver(ModbusConfig(port, unit: 7), NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 9, TimeSpan.FromSeconds(10), "all points");
            var v = driver.Values;
            Assert.Equal((ushort)1480, v["SpindleRpm"].Value);
            Assert.Equal((short)-15, v["Offset"].Value);
            Assert.InRange((float)v["PowerKw"].Value!, 123.455f, 123.457f);
            Assert.Equal(100000, v["PartsProduced"].Value);
            Assert.Equal(61.5, (double)v["TemperatureC"].Value!, 6);
            Assert.Equal(true, v["Running"].Value);
            Assert.Equal(false, v["Coil1"].Value);
            Assert.Equal(true, v["Coil2"].Value);
            Assert.Equal(true, v["DoorOpen"].Value);

            // Polling picks up changes.
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(server.GetHoldingRegisterBuffer(7)[..2], 1500);
            await PlcTestWait.UntilAsync(() => Equals(driver.Values["SpindleRpm"].Value, (ushort)1500), TimeSpan.FromSeconds(5), "the changed register");
            Assert.Equal(0, driver.GetHealth().ErrorCount);
            Assert.Equal(6, driver.Requests.Count); // holding 0-1, 10-11, 20-21 (gaps of 8 > 5), input, coils, inputs
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            server.Stop();
        }
    }

    [Fact]
    public async Task Driver_KeepsPolling_WhileTheWallClockRunsBackwards()
    {
        int port = FreePort();
        using var server = StartServer(port, unit: 1);
        var clock = new PlcTestClock { WallStepPerRead = TimeSpan.FromSeconds(-1) }; // every value stored moves it back
        var driver = new ModbusTcpPlcDriver(ModbusConfig(port, unit: 1), NullLogger.Instance, clock);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 9, TimeSpan.FromSeconds(10), "all points");
            // The poll wait is measured on the monotonic clock: the next 50 ms poll sees the change.
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(server.GetHoldingRegisterBuffer(1)[..2], 1500);
            await PlcTestWait.UntilAsync(() => Equals(driver.Values["SpindleRpm"].Value, (ushort)1500), TimeSpan.FromSeconds(3), "the next poll");
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            server.Stop();
        }
    }

    [Fact]
    public async Task Driver_ExceptionResponse_MarksOnlyThatRequestBad()
    {
        int port = FreePort();
        using var server = StartServer(port, unit: 1);
        var config = ModbusConfig(port, unit: 1);
        config.Points.Add(Point("Unmapped", 60000)); // beyond the server's register space: IllegalDataAddress
        var driver = new ModbusTcpPlcDriver(config, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 9 && driver.GetHealth().ErrorCount > 0, TimeSpan.FromSeconds(10),
                () => $"good points next to the failing one ({System.Text.Json.JsonSerializer.Serialize(driver.GetHealth())})");
            Assert.False(driver.Values["Unmapped"].IsGood);
            Assert.Contains("60000", driver.GetHealth().LastError);
            Assert.True(driver.GetHealth().Connected); // an exception response does not drop the connection
            Assert.Equal(0, driver.GetHealth().ReconnectCount);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            server.Stop();
        }
    }

    [Fact]
    public async Task Driver_ReconnectsAfterTheServerWentAway()
    {
        int port = FreePort();
        var server = StartServer(port, unit: 1);
        var driver = new ModbusTcpPlcDriver(ModbusConfig(port, unit: 1), NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 9, TimeSpan.FromSeconds(10), "initial values");
            server.Stop();
            server.Dispose();

            await PlcTestWait.UntilAsync(() => driver.GetHealth().ReconnectCount > 0, TimeSpan.FromSeconds(10), "the lost connection");
            Assert.Equal(0, driver.GetHealth().PointsGood);

            server = StartServer(port, unit: 1);
            await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected && driver.GetHealth().PointsGood == 9, TimeSpan.FromSeconds(20), "values after the restart");
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            server.Stop();
            server.Dispose();
        }
    }
}
