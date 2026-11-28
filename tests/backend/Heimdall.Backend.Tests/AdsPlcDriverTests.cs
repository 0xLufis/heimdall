using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging.Abstractions;
using AdsErrorCode = TwinCAT.Ads.AdsErrorCode;

namespace Heimdall.Backend.Tests;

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
        /// <summary>The symbol table as Describe answers it (keyed by the requested path).</summary>
        public ConcurrentDictionary<string, AdsSymbolInfo> Described { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Every write that reached the target, in order.</summary>
        public ConcurrentQueue<(string Path, object Value)> Written { get; } = new();
        /// <summary>Writes to these paths fail with an ADS error.</summary>
        public ConcurrentDictionary<string, bool> FailWrites { get; } = new(StringComparer.OrdinalIgnoreCase);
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

        public AdsSymbolInfo Describe(string symbolPath) =>
            _target.Described.TryGetValue(symbolPath, out var info) ? info : throw new AdsSymbolException($"symbol {symbolPath} not found");

        public Task WriteAsync(string symbolPath, object value, CancellationToken cancellationToken)
        {
            if (!_target.Reachable) throw new IOException("ADS target lost");
            if (!_target.Described.ContainsKey(symbolPath)) throw new AdsSymbolException($"symbol {symbolPath} not found");
            if (_target.FailWrites.ContainsKey(symbolPath)) throw new IOException($"writing {symbolPath}: DeviceInvalidAccess");
            _target.Written.Enqueue((symbolPath, value));
            _target.Symbols[symbolPath] = value;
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
            Assert.Equal(Heimdall.Shared.Protos.Telemetry.QualityCode.QualityUncertain, block.Quality);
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
            blocker.ExclusiveAddressUse = true;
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

    // ---------------------------------------------------------------- writes into the bridge block's command inbox

    private const string Inbox = "MAIN.fbBridge.stCommand";

    private static FakeTarget BridgeTarget(string blockType = AdsPlcDriver.BridgeTypeName)
    {
        var target = Target();
        void Add(string path, string type, AdsSymbolKind kind, string? resolvedPath = null, bool readOnly = false, string? baseType = null) =>
            target.Described[path] = new AdsSymbolInfo(resolvedPath ?? path, type, baseType ?? type, kind, readOnly);
        Add("MAIN.fbBridge", blockType, AdsSymbolKind.Structured);
        Add(Inbox, AdsPlcDriver.CommandTypeName, AdsSymbolKind.Structured);
        Add(Inbox + ".nRequestId", "UDINT", AdsSymbolKind.Primitive);
        Add(Inbox + ".nCommand", "UDINT", AdsSymbolKind.Primitive);
        Add(Inbox + ".fParam", "ARRAY [0..3] OF LREAL", AdsSymbolKind.Array);
        for (int i = 0; i < 4; i++) Add($"{Inbox}.fParam[{i}]", "LREAL", AdsSymbolKind.Primitive);
        Add("MAIN.fbBridge.nAckRequestId", "UDINT", AdsSymbolKind.Primitive);
        // Traps: an alias the table resolves elsewhere, a reference, a read-only member, an unsupported type.
        Add(Inbox + ".nElsewhere", "UDINT", AdsSymbolKind.Primitive, resolvedPath: "MAIN.nMotorSetpoint");
        Add(Inbox + ".refTarget", "REFERENCE TO LREAL", AdsSymbolKind.Reference);
        Add(Inbox + ".nFixed", "UDINT", AdsSymbolKind.Primitive, readOnly: true);
        Add(Inbox + ".sText", "STRING(80)", AdsSymbolKind.Other);
        Add(Inbox + ".fSingle", "T_Speed", AdsSymbolKind.Primitive, baseType: "REAL");
        Add(Inbox + ".nMode", "UDINT", AdsSymbolKind.Primitive);   // a member a site added to its ST_HeimdallBridgeCommand
        target.Symbols[Inbox + ".nRequestId"] = 0u;
        target.Symbols["MAIN.fbBridge.nAckRequestId"] = 0u;
        return target;
    }

    private static PlcDriverConfig BridgeConfig(string? bridge = "MAIN.fbBridge")
    {
        var config = AdsConfig();
        config.Ads!.BridgeInstance = bridge;
        return config;
    }

    /// <summary>Runs the driver until it is connected, runs <paramref name="body"/>, stops it.</summary>
    private static async Task WithConnectedDriver(PlcDriverConfig config, FakeTarget target, Func<AdsPlcDriver, Task> body)
    {
        var driver = Driver(config, target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.State == PlcConnectionState.Connected && driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(5), "connected");
            await body(driver);
        }
        finally
        {
            cts.Cancel();
            await run;
            await driver.DisposeAsync();
        }
    }

    [Fact]
    public async Task Write_IntoTheBridgeInbox_IsAccepted_WithTheMembersType()
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            var mode = await driver.WriteCommandMemberAsync("nMode", 7.0, CancellationToken.None);
            Assert.True(mode.Accepted, mode.Reason);
            Assert.Equal(PlcWriteResult.OutcomeAccepted, mode.Outcome);
            Assert.Equal(Inbox + ".nMode", mode.Target);
            var single = await driver.WriteCommandMemberAsync("fSingle", 0.5, CancellationToken.None); // alias of REAL, exact
            Assert.True(single.Accepted, single.Reason);
        });
        Assert.Equal(new (string, object)[] { (Inbox + ".nMode", 7u), (Inbox + ".fSingle", 0.5f) }, target.Written.ToArray());
    }

    [Theory]
    [InlineData("..nCommand", "not a member path")]
    [InlineData("nCommand..x", "not a member path")]
    [InlineData("^nCommand", "not a member path")]
    [InlineData("refTarget^", "not a member path")]
    [InlineData("fParam[-1]", "not a member path")]
    [InlineData("fParam[0x1]", "not a member path")]
    [InlineData(" nCommand", "not a member path")]
    [InlineData("nCommand ", "not a member path")]
    [InlineData("", "not a member path")]
    [InlineData("fParam[4]", "has 4 elements")]           // outside ARRAY[0..3]
    [InlineData("fParam[99999]", "has 4 elements")]
    [InlineData("nElsewhere", "outside MAIN.fbBridge.stCommand")] // the table resolves it to MAIN.nMotorSetpoint
    [InlineData("refTarget", "not a scalar")]
    [InlineData("fParam", "not a scalar")]
    [InlineData("nFixed", "read-only")]
    [InlineData("sText", "not a scalar")]
    [InlineData("nUnknown", "does not exist")]
    public async Task Write_OutsideTheInboxOrToANonScalar_IsRefused_AndWritesNothing(string member, string reason)
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            var result = await driver.WriteCommandMemberAsync(member, 1.0, CancellationToken.None);
            Assert.False(result.Accepted);
            Assert.Equal(PlcWriteResult.OutcomeRefused, result.Outcome);
            Assert.Contains(reason, result.Reason, StringComparison.Ordinal);
        });
        Assert.Empty(target.Written);
    }

    public static TheoryData<string, object?, string> LossyValues => new()
    {
        { "nCommand", 1.5, "not a whole number" },
        { "nCommand", -1.0, "outside the range of UDINT" },
        { "nCommand", 4294967296.0, "outside the range of UDINT" },
        { "nCommand", double.NaN, "NaN" },
        { "fParam[0]", double.PositiveInfinity, "NaN and infinities" },
        { "fParam[0]", true, "takes a number" },
        { "nCommand", "7", "takes a number" },
        { "nCommand", null, "no value" },
        { "fSingle", 0.1, "not exactly a REAL" },
        { "fSingle", 1e39, "not exactly a REAL" }
    };

    [Theory]
    [MemberData(nameof(LossyValues))]
    public async Task Write_OfAValueThatDoesNotFitTheMember_IsRefused(string member, object? value, string reason)
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            var result = await driver.WriteCommandMemberAsync(member, value, CancellationToken.None);
            Assert.False(result.Accepted);
            Assert.False(result.Attempted);
            Assert.Contains(reason, result.Reason, StringComparison.Ordinal);
        });
        Assert.Empty(target.Written);
    }

    [Fact]
    public void WriteValueConverter_RefusesEveryLossyConversion_AndKeepsExactOnes()
    {
        Assert.True(AdsWriteValueConverter.TryConvert("BOOL", true, out var b, out _));
        Assert.Equal(true, b);
        Assert.False(AdsWriteValueConverter.TryConvert("BOOL", 1.0, out _, out _));
        Assert.True(AdsWriteValueConverter.TryConvert("SINT", -128.0, out var sint, out _));
        Assert.Equal((sbyte)-128, sint);
        Assert.False(AdsWriteValueConverter.TryConvert("SINT", 128.0, out _, out _));
        Assert.True(AdsWriteValueConverter.TryConvert("UINT", 65535.0, out var uint16, out _));
        Assert.Equal((ushort)65535, uint16);
        Assert.False(AdsWriteValueConverter.TryConvert("UINT", 65536.0, out _, out _));
        Assert.True(AdsWriteValueConverter.TryConvert("LINT", -9223372036854775808.0, out var lint, out _));
        Assert.Equal(long.MinValue, lint);
        Assert.False(AdsWriteValueConverter.TryConvert("LINT", 9223372036854775808.0, out _, out _)); // 2^63
        Assert.False(AdsWriteValueConverter.TryConvert("ULINT", 18446744073709551616.0, out _, out _)); // 2^64
        Assert.True(AdsWriteValueConverter.TryConvert("LREAL", 0.1, out var lreal, out _));
        Assert.Equal(0.1, lreal);
        Assert.False(AdsWriteValueConverter.TryConvert("STRING", 1.0, out _, out var why));
        Assert.Contains("not written", why, StringComparison.Ordinal);
        Assert.False(AdsWriteValueConverter.TryConvert("TIME", 1.0, out _, out _));
    }

    [Fact]
    public async Task Write_WithoutABridgeConfigured_IsRefused()
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(bridge: null), target, async driver =>
        {
            var result = await driver.WriteCommandMemberAsync("nCommand", 1.0, CancellationToken.None);
            Assert.False(result.Accepted);
            Assert.Contains("no bridge block configured", result.Reason, StringComparison.Ordinal);
            var command = await driver.SendCommandAsync(1, Array.Empty<double>(), CancellationToken.None);
            Assert.Contains("no bridge block configured", command.Reason, StringComparison.Ordinal);
        });
        Assert.Empty(target.Written);
    }

    [Fact]
    public async Task Write_ToABlockOfAnotherType_IsRefused_FailClosed()
    {
        var target = BridgeTarget(blockType: "FB_Conveyor");
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            var result = await driver.WriteCommandMemberAsync("nCommand", 1.0, CancellationToken.None);
            Assert.Contains("not FB_HeimdallTelemetryBridge", result.Reason, StringComparison.Ordinal);
        });
        // A library-qualified name of the right type is the right type.
        var qualified = BridgeTarget(blockType: "Heimdall.FB_HeimdallTelemetryBridge");
        await WithConnectedDriver(BridgeConfig(), qualified, async driver =>
            Assert.True((await driver.WriteCommandMemberAsync("nMode", 1.0, CancellationToken.None)).Accepted));
        // A block that does not exist on the PLC.
        var missing = BridgeTarget();
        missing.Described.TryRemove("MAIN.fbBridge", out _);
        await WithConnectedDriver(BridgeConfig(), missing, async driver =>
            Assert.Contains("cannot be checked", (await driver.WriteCommandMemberAsync("nCommand", 1.0, CancellationToken.None)).Reason, StringComparison.Ordinal));
        Assert.Empty(target.Written);
        Assert.Empty(missing.Written);
    }

    [Fact]
    public async Task Write_WhileDisconnectedOrNotInRun_IsRefused()
    {
        var target = BridgeTarget();
        var idle = Driver(BridgeConfig(), target); // never started
        var result = await idle.WriteCommandMemberAsync("nCommand", 1.0, CancellationToken.None);
        Assert.Contains("not connected", result.Reason, StringComparison.Ordinal);

        target.State = "Stop";
        var driver = Driver(BridgeConfig(), target);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.State == PlcConnectionState.Connected, TimeSpan.FromSeconds(5), "connected");
            var stopped = await driver.WriteCommandMemberAsync("nCommand", 1.0, CancellationToken.None);
            Assert.Contains("not in Run", stopped.Reason, StringComparison.Ordinal);
        }
        finally
        {
            cts.Cancel();
            await run;
        }
        Assert.Empty(target.Written);
    }

    [Fact]
    public async Task SendCommand_WritesParametersThenCommandThenTheRequestIdLast_AndWaitsForTheAcknowledgement()
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            var first = await driver.SendCommandAsync(7, new[] { 1.5, 2.0 }, CancellationToken.None);
            Assert.True(first.Accepted, first.Reason);
            Assert.Equal(1u, first.RequestId);
            Assert.Equal(new (string, object)[]
            {
                (Inbox + ".fParam[0]", 1.5), (Inbox + ".fParam[1]", 2.0), (Inbox + ".fParam[2]", 0.0), (Inbox + ".fParam[3]", 0.0),
                (Inbox + ".nCommand", 7u), (Inbox + ".nRequestId", 1u)
            }, target.Written.ToArray());

            // The block has not taken request 1 yet: a second command could change its parameters, so it is refused.
            var early = await driver.SendCommandAsync(8, Array.Empty<double>(), CancellationToken.None);
            Assert.False(early.Accepted);
            Assert.False(early.Attempted);
            Assert.Contains("has not taken request 1", early.Reason, StringComparison.Ordinal);
            Assert.Equal(6, target.Written.Count);

            target.Symbols["MAIN.fbBridge.nAckRequestId"] = 1u; // the block latched it
            var second = await driver.SendCommandAsync(8, Array.Empty<double>(), CancellationToken.None);
            Assert.True(second.Accepted, second.Reason);
            Assert.Equal(2u, second.RequestId);

            // The id wraps past UDINT's maximum to 1, never 0 (0 means "no command" to the block).
            target.Symbols[Inbox + ".nRequestId"] = uint.MaxValue;
            target.Symbols["MAIN.fbBridge.nAckRequestId"] = uint.MaxValue;
            Assert.Equal(1u, (await driver.SendCommandAsync(9, Array.Empty<double>(), CancellationToken.None)).RequestId);
        });
    }

    [Theory]
    [InlineData("nRequestId", 1.0)]   // the next id: would replay the last command (security review r8 F4)
    [InlineData("NREQUESTID", 1.0)]   // PLC names are case-insensitive
    [InlineData("nCommand", 9.0)]     // would combine with the parameters another writer sent
    [InlineData("fParam[0]", 2.5)]
    [InlineData("FPARAM[3]", 2.5)]
    public async Task MemberWrites_OfTheCommandHandOver_AreRefused_OnlySendCommandWritesThem(string member, double value)
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            var result = await driver.WriteCommandMemberAsync(member, value, CancellationToken.None);
            Assert.False(result.Accepted);
            Assert.False(result.Attempted);
            Assert.Contains("written only by plc.command", result.Reason, StringComparison.Ordinal);
        });
        Assert.Empty(target.Written);
    }

    [Fact]
    public async Task MemberWrites_NeverChangeAPendingCommand()
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            Assert.True((await driver.SendCommandAsync(3, new[] { 1.0 }, CancellationToken.None)).Accepted);
            int sent = target.Written.Count;

            // Until the block takes request 1, nothing of the inbox may change (another plugin's write would alter it).
            var meddling = await driver.WriteCommandMemberAsync("nMode", 99.0, CancellationToken.None);
            Assert.False(meddling.Accepted);
            Assert.Contains("has not taken request 1", meddling.Reason, StringComparison.Ordinal);
            Assert.Equal(sent, target.Written.Count);

            target.Symbols["MAIN.fbBridge.nAckRequestId"] = 1u;
            Assert.True((await driver.WriteCommandMemberAsync("nMode", 99.0, CancellationToken.None)).Accepted);
        });
    }

    [Fact]
    public async Task SendCommand_ChecksEveryTargetFirst_AndAFailedWriteNeverReachesTheRequestId()
    {
        var target = BridgeTarget();
        await WithConnectedDriver(BridgeConfig(), target, async driver =>
        {
            Assert.Contains("NaN", (await driver.SendCommandAsync(1, new[] { 1.0, double.NaN }, CancellationToken.None)).Reason, StringComparison.Ordinal);
            Assert.Contains("not a whole number", (await driver.SendCommandAsync(1.5, Array.Empty<double>(), CancellationToken.None)).Reason, StringComparison.Ordinal);
            Assert.Contains("at most 4", (await driver.SendCommandAsync(1, new double[5], CancellationToken.None)).Reason, StringComparison.Ordinal);
            Assert.Empty(target.Written);

            target.FailWrites[Inbox + ".nCommand"] = true;
            var failed = await driver.SendCommandAsync(3, new[] { 4.0 }, CancellationToken.None);
            Assert.False(failed.Accepted);
            Assert.True(failed.Attempted);
            Assert.Equal(PlcWriteResult.OutcomeFailed, failed.Outcome);
            Assert.Contains("nRequestId was not written", failed.Reason, StringComparison.Ordinal);
            Assert.Null(failed.RequestId); // the PLC never got a request id
            Assert.DoesNotContain(target.Written, w => w.Path == Inbox + ".nRequestId");
        });
    }
}
