using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Beckhoff;
using App.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging.Abstractions;
using AdsErrorCode = TwinCAT.Ads.AdsErrorCode;

namespace App.Backend.Tests;

/// <summary>
/// ADS driver: connection management, symbol reads, notifications, keep-alive and reconnect against a
/// fake <see cref="IAdsConnection"/> (no TwinCAT runtime is available to the suite), the value
/// mapping, and the embedded router's configuration checks.
/// </summary>
public sealed class AdsPlcDriverTests
{
    /// <summary>A scripted TwinCAT target shared by every connection the driver opens.</summary>
    private sealed class FakeTarget : IAdsConnectionFactory
    {
        public ConcurrentDictionary<string, object?> Symbols { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string State { get; set; } = "Run";
        public volatile bool Reachable = true;
        public int Connections;
        public int Subscriptions;
        public ConcurrentDictionary<string, bool> NotMonitorable { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, Action<object?>> Subscribers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentBag<FakeConnection> Opened { get; } = new();
        public volatile FakeConnection? Latest;

        public IAdsConnection Create(PlcDriverConfig config)
        {
            var connection = new FakeConnection(this);
            Opened.Add(connection);
            Latest = connection;
            return connection;
        }

        public void Notify(string symbol, object? value)
        {
            Symbols[symbol] = value;
            if (Subscribers.TryGetValue(symbol, out var callback)) callback(value);
        }
    }

    private sealed class FakeConnection : IAdsConnection
    {
        private readonly FakeTarget _target;
        public bool Disposed { get; private set; }
        public int Reads;

        public FakeConnection(FakeTarget target) => _target = target;

        public event EventHandler<string>? Invalidated;

        /// <summary>What BeckhoffAdsConnection does on a symbol version change or 0-size notifications.</summary>
        public void Invalidate(string reason) => Invalidated?.Invoke(this, reason);

        public Task ConnectAsync(CancellationToken cancellationToken)
        {
            if (!_target.Reachable) throw new TimeoutException("target port not found (0x6)");
            Interlocked.Increment(ref _target.Connections);
            return Task.CompletedTask;
        }

        public Task<string> ReadStateAsync(CancellationToken cancellationToken) =>
            _target.Reachable ? Task.FromResult(_target.State) : throw new IOException("ADS target lost (0x745)");

        public Task<object?> ReadAsync(string symbolPath, CancellationToken cancellationToken)
        {
            if (!_target.Reachable) throw new IOException("ADS target lost");
            Interlocked.Increment(ref Reads);
            return _target.Symbols.TryGetValue(symbolPath, out var value)
                ? Task.FromResult(value)
                : throw new AdsSymbolException($"symbol {symbolPath} not found");
        }

        public Task SubscribeAsync(string symbolPath, int cycleMs, Action<object?> onChange, CancellationToken cancellationToken)
        {
            if (!_target.Symbols.ContainsKey(symbolPath)) throw new AdsSymbolException($"symbol {symbolPath} not found");
            if (_target.NotMonitorable.ContainsKey(symbolPath)) throw new AdsSymbolException($"symbol {symbolPath} cannot be monitored: DeviceNoMoreHandles");
            _target.Subscribers[symbolPath] = onChange;
            Interlocked.Increment(ref _target.Subscriptions);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static PlcDriverConfig AdsConfig(string readMode = "Notification") => new()
    {
        Name = "cx-1",
        Kind = PlcDriverKinds.Ads,
        Endpoint = "5.80.201.44.1.1:851",
        PublishIntervalMs = 50,
        Ads = new AdsDriverOptions { ReadMode = readMode },
        Points =
        {
            new PlcPointConfig { Field = "SpindleRpm", Address = "MAIN.fSpindleRpm" },
            new PlcPointConfig { Field = "PartsProduced", Address = "GVL.nParts" },
            new PlcPointConfig { Field = "CycleTimeMs", Address = "MAIN.tCycle" }
        }
    };

    private static FakeTarget Target()
    {
        var target = new FakeTarget();
        target.Symbols["MAIN.fSpindleRpm"] = 1480.5;
        target.Symbols["GVL.nParts"] = 1200u;
        target.Symbols["MAIN.tCycle"] = TimeSpan.FromMilliseconds(4200);
        return target;
    }

    private static AdsPlcDriver Driver(PlcDriverConfig config, FakeTarget target, TimeProvider? time = null) =>
        new(config, target, NullLogger.Instance, time, backoff: _ => TimeSpan.FromMilliseconds(20), keepAliveInterval: TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task Notification_ReadsSymbolsByName_AndAppliesChanges()
    {
        var target = Target();
        var driver = Driver(AdsConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");
            Assert.Equal(1480.5, driver.Values["SpindleRpm"].Value);
            Assert.Equal(1200u, driver.Values["PartsProduced"].Value);
            Assert.Equal(4200.0, driver.Values["CycleTimeMs"].Value); // TIME as milliseconds
            Assert.Equal("ADS state Run", driver.GetHealth().Detail);

            target.Notify("GVL.nParts", 1201u);
            await PlcTestWait.UntilAsync(() => Equals(driver.Values["PartsProduced"].Value, 1201u), TimeSpan.FromSeconds(5), "the notification");

            var block = PlcMemoryBlockBuilder.Build(driver.Config, driver.Values)!;
            Assert.Equal("5.80.201.44.1.1", block.AmsNetId);
            Assert.Equal(851u, block.AmsPort);

            target.State = "Stop";
            await PlcTestWait.UntilAsync(() => driver.GetHealth().Detail == "ADS state Stop", TimeSpan.FromSeconds(5), "the state change");
            Assert.Equal("Stop", driver.RuntimeState);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.All(target.Opened, c => Assert.True(c.Disposed));
    }

    [Fact]
    public async Task RuntimeLeavingRun_MarksTheValuesBad_AndItsReturnRegistersTheNotificationsAgain()
    {
        var target = Target();
        var driver = Driver(AdsConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");
            Assert.Equal(3, target.Subscriptions);

            // Program download or runtime restart: Run -> Stop. The variables are not live any more.
            target.State = "Stop";
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 0, TimeSpan.FromSeconds(5), "the values to go bad");
            // Sent without values (bad quality), so the backend clears the station's values at once.
            Assert.False(PlcMemoryBlockBuilder.CarriesValues(PlcMemoryBlockBuilder.Build(driver.Config, driver.Values)!));
            Assert.True(driver.GetHealth().Connected); // the target still answers
            Assert.Contains("not live", driver.GetHealth().LastError);
            Assert.Equal(1, target.Connections);

            // Back in Run: the old notification handles may be gone, so a new session registers them again.
            target.State = "Run";
            await PlcTestWait.UntilAsync(() => target.Connections == 2 && driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "the new session");
            Assert.Equal(6, target.Subscriptions);
            target.Notify("GVL.nParts", 1300u);
            await PlcTestWait.UntilAsync(() => Equals(driver.Values["PartsProduced"].Value, 1300u), TimeSpan.FromSeconds(5), "a notification of the new session");
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ASessionStartedOutsideRun_HasNoGoodValues_UntilTheProgramRuns()
    {
        var target = Target();
        target.State = "Config";
        var driver = Driver(AdsConfig("Poll"), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected && driver.Values.Count == 3, TimeSpan.FromSeconds(5), "the reads");
            await Task.Delay(200); // several polls
            Assert.Equal(0, driver.GetHealth().PointsGood);
            Assert.Equal("ADS state Config", driver.GetHealth().Detail);

            target.State = "Run";
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "good values in Run");
            Assert.Equal(2, target.Connections);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task InvalidatedNotifications_EndTheSession_AndTheNextOneRegistersThemAgain()
    {
        var target = Target();
        var driver = Driver(AdsConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");
            var first = target.Latest!;

            // A new PLC program: the symbol version changed, every notification handle is invalid.
            first.Invalidate("the PLC symbol version changed (new program)");

            await PlcTestWait.UntilAsync(() => target.Connections == 2 && driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "the new session");
            Assert.True(first.Disposed);
            Assert.Equal(6, target.Subscriptions);
            Assert.Contains("symbol version changed", driver.GetHealth().LastError);
            Assert.True(driver.GetHealth().Connected);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task UnknownSymbol_IsReported_WhileTheOthersKeepUpdating()
    {
        var target = Target();
        var config = AdsConfig();
        config.Points.Add(new PlcPointConfig { Field = "Missing", Address = "MAIN.bTypo" });
        var driver = Driver(config, target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "good symbols");
            Assert.False(driver.Values["Missing"].IsGood);
            Assert.Contains("MAIN.bTypo", driver.GetHealth().LastError);
            Assert.True(driver.GetHealth().Connected);
            Assert.Equal(1, target.Connections); // an unknown symbol does not cost the connection
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task SymbolThatReadsButCannotBeMonitored_IsBad_WhileTheSessionAndTheOthersGoOn()
    {
        var target = Target();
        target.NotMonitorable["MAIN.tCycle"] = true; // e.g. the target's notification limit is reached
        var driver = Driver(AdsConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().LastError?.Contains("MAIN.tCycle") == true, TimeSpan.FromSeconds(5), "the refused notification");
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 2, TimeSpan.FromSeconds(5), "the monitored symbols");
            // Its value read at connect is not kept as good: no notification would ever replace it.
            Assert.False(driver.Values["CycleTimeMs"].IsGood);
            Assert.Null(driver.Values["CycleTimeMs"].Value);
            await Task.Delay(300); // several keep-alives
            Assert.Equal(1, target.Connections);
            Assert.True(driver.GetHealth().Connected);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void SymbolErrors_AreTheAdsErrorsThatConcernOneSymbol()
    {
        Assert.True(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.DeviceSymbolNotFound));
        Assert.True(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.DeviceInvalidSize));
        Assert.True(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.DeviceNoMoreHandles)); // notification limit
        Assert.True(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.DeviceServiceNotSupported));
        Assert.False(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.NoError));
        Assert.False(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.TargetPortNotFound)); // the connection
        Assert.False(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.ClientSyncTimeOut));
        Assert.False(BeckhoffAdsConnection.IsSymbolError(AdsErrorCode.DeviceSymbolVersionInvalid)); // the whole symbol table
    }

    [Fact]
    public async Task PollMode_ReadsEveryInterval_WithoutNotifications()
    {
        var target = Target();
        var driver = Driver(AdsConfig("Poll"), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");
            target.Symbols["MAIN.fSpindleRpm"] = 900.0;
            await PlcTestWait.UntilAsync(() => Equals(driver.Values["SpindleRpm"].Value, 900.0), TimeSpan.FromSeconds(5), "the next poll");
            Assert.Empty(target.Subscribers);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task LostTarget_EndsTheSession_AndTheDriverReconnectsWhenItIsBack()
    {
        var target = Target();
        var driver = Driver(AdsConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");

            target.Reachable = false;
            await PlcTestWait.UntilAsync(() => driver.GetHealth().ReconnectCount > 0 && driver.GetHealth().PointsGood == 0, TimeSpan.FromSeconds(5), "the keep-alive failure");
            Assert.False(driver.GetHealth().Connected);
            await PlcTestWait.UntilAsync(() => driver.GetHealth().ErrorCount >= 2, TimeSpan.FromSeconds(5), "failed reconnect attempts");

            target.Reachable = true;
            await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected && driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "the reconnect");
            Assert.Equal(2, target.Connections);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task KeepAlive_DetectsALostTarget_WhileTheWallClockRunsBackwards()
    {
        var target = Target();
        var clock = new PlcTestClock { WallStepPerRead = TimeSpan.FromSeconds(-1) }; // NTP stepping back, read after read
        var driver = Driver(AdsConfig(), target, clock);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");
            target.Reachable = false;
            // Notification mode reads nothing else: only the keep-alive (every 50 ms here) can notice.
            await PlcTestWait.UntilAsync(() => driver.GetHealth().ReconnectCount > 0 && driver.GetHealth().PointsGood == 0, TimeSpan.FromSeconds(5), "the keep-alive failure");
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void ValueConverter_MapsIecTypes()
    {
        Assert.Equal(true, AdsValueConverter.ToPlain(true));
        Assert.Equal((short)-3, AdsValueConverter.ToPlain((short)-3));
        Assert.Equal(1500.0, AdsValueConverter.ToPlain(TimeSpan.FromSeconds(1.5)));
        Assert.Equal(new List<object?> { 1, 2 }, AdsValueConverter.ToPlain(new[] { 1, 2 }));
        Assert.Equal(new List<object?> { new List<object?> { 1, 2 }, new List<object?> { 3 } }, AdsValueConverter.ToPlain(new[] { new[] { 1, 2 }, new[] { 3 } }));
        Assert.Equal(new byte[] { 1, 2 }, AdsValueConverter.ToPlain(new byte[] { 1, 2 }));
    }

    [Fact]
    public void ValueConverter_GivesAStructureNoValue_NotItsTypeNameOrMemory()
    {
        // Follow-up ads-structures (plc-17's ADS twin): these were published as good values ("ST_Custom", "System.Int32[]").
        foreach (var value in new object[]
                 {
                     new AdsStructureValue("ST_Motor"), new CustomStruct(), new[] { new[] { new[] { 1 } } },
                     new object[] { 1, new AdsStructureValue("ST_Motor") }
                 })
        {
            Assert.False(AdsValueConverter.TryToPlain(value, out var plain));
            Assert.Null(plain);
            Assert.Null(AdsValueConverter.ToPlain(value));
        }
        Assert.True(AdsValueConverter.TryToPlain(null, out var none));
        Assert.Null(none);
    }

    [Fact]
    public void Connection_TreatsStructuredTypesAsStructures()
    {
        foreach (var category in new[]
                 {
                     TwinCAT.TypeSystem.DataTypeCategory.Struct, TwinCAT.TypeSystem.DataTypeCategory.Union, TwinCAT.TypeSystem.DataTypeCategory.FunctionBlock,
                     TwinCAT.TypeSystem.DataTypeCategory.Program, TwinCAT.TypeSystem.DataTypeCategory.Function
                 })
        {
            Assert.True(BeckhoffAdsConnection.IsStructuredCategory(category), category.ToString());
        }
        foreach (var category in new[]
                 {
                     TwinCAT.TypeSystem.DataTypeCategory.Primitive, TwinCAT.TypeSystem.DataTypeCategory.Enum, TwinCAT.TypeSystem.DataTypeCategory.String,
                     TwinCAT.TypeSystem.DataTypeCategory.SubRange, TwinCAT.TypeSystem.DataTypeCategory.Bitset, TwinCAT.TypeSystem.DataTypeCategory.Pointer,
                     TwinCAT.TypeSystem.DataTypeCategory.Interface, TwinCAT.TypeSystem.DataTypeCategory.None
                 })
        {
            Assert.False(BeckhoffAdsConnection.IsStructuredCategory(category), category.ToString());
        }
        Assert.False(BeckhoffAdsConnection.IsStructured(null));
    }

    [Theory]
    [InlineData("Notification")]
    [InlineData("Poll")]
    public async Task StructuredSymbol_IsBadWithStructureNotSupported_AndTheOthersStayGood(string readMode)
    {
        // A point configured on a whole STRUCT: the connection answers what the symbol is, not its raw memory.
        var target = Target();
        target.Symbols["MAIN.stMotor"] = new AdsStructureValue("ST_Motor");
        var config = AdsConfig(readMode);
        config.Points.Add(new PlcPointConfig { Field = "Motor", Address = "MAIN.stMotor" });
        var driver = Driver(config, target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3 && driver.Values.ContainsKey("Motor"), TimeSpan.FromSeconds(5), "the reads");
            var motor = driver.Values["Motor"];
            Assert.False(motor.IsGood);
            Assert.Null(motor.Value);
            Assert.Contains("MAIN.stMotor (Motor): structure ST_Motor not supported", driver.GetHealth().LastError);
            // No notification for a value that would never be one.
            if (readMode == "Notification") Assert.Equal(3, target.Subscriptions);

            var block = PlcMemoryBlockBuilder.Build(driver.Config, driver.Values)!;
            Assert.DoesNotContain("Motor", block.StructuredValue.StructValue.Fields.Keys);
            Assert.Equal(App.Shared.Protos.Telemetry.QualityCode.QualityUncertain, block.Quality);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task NotifiedValueWithoutAPlainForm_IsBad_NotItsTypeName()
    {
        var target = Target();
        var driver = Driver(AdsConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "initial reads");
            target.Notify("GVL.nParts", new CustomStruct());
            await PlcTestWait.UntilAsync(() => !driver.Values["PartsProduced"].IsGood, TimeSpan.FromSeconds(5), "the notification");
            Assert.Null(driver.Values["PartsProduced"].Value);
            Assert.Contains("GVL.nParts (PartsProduced): structure not supported", driver.GetHealth().LastError);
            target.Notify("GVL.nParts", 1500u);
            await PlcTestWait.UntilAsync(() => Equals(driver.Values["PartsProduced"].Value, 1500u) && driver.Values["PartsProduced"].IsGood, TimeSpan.FromSeconds(5), "the next value");
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class CustomStruct
    {
        public override string ToString() => "ST_Custom";
    }

    [Fact]
    public async Task EmbeddedRouter_NeedsLocalNetIdAndRemoteHost()
    {
        await using var router = new AdsRouterService(NullLoggerFactory.Instance);
        var config = AdsConfig();
        config.Ads!.RouterMode = "Embedded";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => router.EnsureRouteAsync(config, CancellationToken.None));
        Assert.Contains("LocalAmsNetId", ex.Message);
        Assert.False(router.IsRunning);
    }

    [Fact]
    public async Task EmbeddedRouter_ThatCouldNotStart_IsNotKept_AndTheNextAttemptStartsItAgain()
    {
        // The router listens on TCP 48898 (AMS/TCP); occupy it, unless another process on the host already does.
        TcpListener? blocker = new(IPAddress.Any, 48898);
        try
        {
            blocker.Start();
        }
        catch (SocketException)
        {
            blocker = null;
        }

        await using var router = new AdsRouterService(NullLoggerFactory.Instance);
        var config = AdsConfig();
        config.Ads!.RouterMode = "Embedded";
        config.Ads.LocalAmsNetId = "10.20.0.50.1.1";
        config.Ads.RemoteHost = "127.0.0.1";
        try
        {
            var first = await Assert.ThrowsAnyAsync<Exception>(() => router.EnsureRouteAsync(config, CancellationToken.None));
            Assert.False(router.IsRunning);

            // The failed router is not kept: the next attempt tries to start it again (and fails again here)
            // instead of adding the route to a router that does not run and reporting success.
            var second = await Assert.ThrowsAnyAsync<Exception>(() => router.EnsureRouteAsync(config, CancellationToken.None));
            Assert.Contains("did not start", second.Message);
            Assert.False(router.IsRunning);
        }
        finally
        {
            blocker?.Stop();
        }

        if (blocker == null) return; // the port belongs to another process on this host
        await router.EnsureRouteAsync(config, CancellationToken.None);
        Assert.True(router.IsRunning);
    }
}
