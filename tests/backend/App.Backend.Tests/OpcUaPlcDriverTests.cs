using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Opc;
using App.Agent.Daemon.Infrastructure.Plc;
using App.Shared.Protos.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Opc.Ua;
using Opc.Ua.Client;

namespace App.Backend.Tests;

/// <summary>
/// OPC UA driver: endpoint selection, node id parsing, deadband filters and value conversion
/// (hermetic), and sessions against a real OPC UA server (opc-plc, gated by HEIMDALL_TEST_OPCUA).
/// </summary>
public sealed class OpcUaPlcDriverTests : IDisposable
{
    private const string PlcNamespace = "http://microsoft.com/Opc/OpcPlc/";
    private readonly string _stateDir = Path.Combine(Path.GetTempPath(), "heimdall-opcua-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestDirectory.TryDelete(_stateDir);
    }

    private static EndpointDescription Endpoint(string url, string policy, MessageSecurityMode mode, byte level = 0) =>
        new() { EndpointUrl = url, SecurityPolicyUri = policy, SecurityMode = mode, SecurityLevel = level };

    [Fact]
    public void SelectEndpoint_PicksConfiguredPolicyAndMode_AndRewritesAnnouncedHost()
    {
        var endpoints = new[]
        {
            Endpoint("opc.tcp://plc-container:50000", SecurityPolicies.None, MessageSecurityMode.None),
            Endpoint("opc.tcp://plc-container:50000", SecurityPolicies.Basic256Sha256, MessageSecurityMode.Sign, 5),
            Endpoint("opc.tcp://plc-container:50000", SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt, 10),
            Endpoint("https://plc-container:50001", SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt, 20)
        };

        var selected = OpcUaPlcDriver.SelectEndpoint(endpoints, new Uri("opc.tcp://10.0.0.5:4840"), "Basic256Sha256", "SignAndEncrypt");

        Assert.Equal(MessageSecurityMode.SignAndEncrypt, selected.SecurityMode);
        Assert.Equal(SecurityPolicies.Basic256Sha256, selected.SecurityPolicyUri);
        Assert.Equal("opc.tcp://10.0.0.5:4840/", selected.EndpointUrl);
    }

    [Fact]
    public void SelectEndpoint_RefusesToDowngrade_WhenTheServerLacksTheConfiguredSecurity()
    {
        var endpoints = new[] { Endpoint("opc.tcp://plc:4840", SecurityPolicies.None, MessageSecurityMode.None) };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            OpcUaPlcDriver.SelectEndpoint(endpoints, new Uri("opc.tcp://plc:4840"), "Basic256Sha256", "SignAndEncrypt"));
        Assert.Contains("None/None", ex.Message);
    }

    [Theory]
    [InlineData("None", "http://opcfoundation.org/UA/SecurityPolicy#None")]
    [InlineData("basic256sha256", "http://opcfoundation.org/UA/SecurityPolicy#Basic256Sha256")]
    [InlineData("Aes256_Sha256_RsaPss", "http://opcfoundation.org/UA/SecurityPolicy#Aes256_Sha256_RsaPss")]
    public void SecurityPolicyUri_MapsConfigurationNames(string name, string uri) =>
        Assert.Equal(uri, OpcUaPlcDriver.SecurityPolicyUri(name));

    [Fact]
    public void ParseNodeId_AcceptsNumericStringAndNamespaceUriForms()
    {
        var table = new NamespaceTable();
        table.Append(PlcNamespace);

        Assert.Equal(new NodeId(2258u), OpcUaPlcDriver.ParseNodeId("i=2258", table));
        Assert.Equal(new NodeId("Line1.Speed", 2), OpcUaPlcDriver.ParseNodeId(" ns=2;s=Line1.Speed ", table));
        Assert.Equal(new NodeId("StepUp", 1), OpcUaPlcDriver.ParseNodeId($"nsu={PlcNamespace};s=StepUp", table));
        Assert.Throws<ArgumentException>(() => OpcUaPlcDriver.ParseNodeId("nsu=urn:unknown;s=X", table));
    }

    [Fact]
    public void CreateFilter_MapsDeadbands()
    {
        Assert.Null(OpcUaPlcDriver.CreateFilter(new PlcPointConfig { Field = "a", Address = "i=1" }));
        Assert.Null(OpcUaPlcDriver.CreateFilter(new PlcPointConfig { Field = "a", Address = "i=1", DeadbandType = "Absolute" }));

        var absolute = OpcUaPlcDriver.CreateFilter(new PlcPointConfig { Field = "a", Address = "i=1", DeadbandType = "Absolute", DeadbandValue = 0.5 })!;
        Assert.Equal((uint)DeadbandType.Absolute, absolute.DeadbandType);
        Assert.Equal(0.5, absolute.DeadbandValue);
        Assert.Equal(DataChangeTrigger.StatusValue, absolute.Trigger);

        var percent = OpcUaPlcDriver.CreateFilter(new PlcPointConfig { Field = "a", Address = "i=1", DeadbandType = "percent", DeadbandValue = 2 })!;
        Assert.Equal((uint)DeadbandType.Percent, percent.DeadbandType);
    }

    [Fact]
    public void ValueConverter_FlattensOpcUaTypes()
    {
        Assert.Equal(42, OpcUaValueConverter.ToPlain(new Variant(42)));
        Assert.Equal("Running", OpcUaValueConverter.ToPlain(new LocalizedText("en", "Running")));
        Assert.Equal("ns=2;s=X", OpcUaValueConverter.ToPlain(new NodeId("X", 2)));
        var list = Assert.IsType<List<object?>>(OpcUaValueConverter.ToPlain(new[] { 1.5, 2.5 }));
        Assert.Equal(new object?[] { 1.5, 2.5 }, list);
        var time = Assert.IsType<DateTimeOffset>(OpcUaValueConverter.ToPlain(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)));
        Assert.Equal(TimeSpan.Zero, time.Offset);
    }

    [Fact]
    public void ValueConverter_GivesNoValue_ForStructuresAndDeepArrays_InsteadOfATypeName()
    {
        var range = new ExtensionObject(new Opc.Ua.Range(100, 0));
        Assert.False(OpcUaValueConverter.TryToPlain(range, out _));
        Assert.Null(OpcUaValueConverter.ToPlain(range)); // was "Opc.Ua.Range", published as a good value
        Assert.Null(OpcUaValueConverter.ToPlain(new Variant(range)));
        Assert.Null(OpcUaValueConverter.ToPlain(new ExtensionObject(new NodeId(3004u, 3), new byte[] { 1, 2 }))); // was "ns=3;i=3004"
        Assert.Null(OpcUaValueConverter.ToPlain(new[] { new[] { new[] { 1 } } })); // was "System.Int32[]" inside a list
        Assert.Null(OpcUaValueConverter.ToPlain(new[] { range, range })); // an array of structures

        Assert.True(OpcUaValueConverter.TryToPlain(null, out var none));
        Assert.Null(none);
        var nested = Assert.IsType<List<object?>>(OpcUaValueConverter.ToPlain(new[] { new[] { 1, 2 }, new[] { 3 } }));
        Assert.Equal(new object?[] { 3 }, Assert.IsType<List<object?>>(nested[1]));
    }

    [Fact]
    public async Task ClientApplication_RewritesTheDriverTrustListFromConfiguration()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=Test PLC", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var application = new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance);

        application.WriteTrustList("line-1", null, cert.ExportCertificatePem());
        var trusted = Path.Combine(application.TrustedStorePath("line-1"), "certs");
        Assert.Equal(new[] { $"{cert.Thumbprint}.der" }, Directory.GetFiles(trusted).Select(Path.GetFileName));

        application.WriteTrustList("line-1", null, null);
        Assert.Empty(Directory.GetFiles(trusted));

        // The application certificate is created once, in the agent's state directory.
        var configuration = await application.CreateConfigurationAsync(OpcConfig("opc.tcp://localhost:1", "None", "None"), null, CancellationToken.None);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(application.OwnStorePath, "certs")));
        Assert.False(configuration.SecurityConfiguration.AutoAcceptUntrustedCertificates);
    }

    [Fact]
    public void TrustStores_OfDriversWhoseNamesDifferOnlyInDots_AreSeparate()
    {
        var application = new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance);
        var names = new[] { "press", "press.", ".press", "..press..", "...", ".", "..", "CON", "con.1", "line-1" };
        var paths = names.Select(application.TrustedStorePath).ToList();

        Assert.Equal(names.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var root = Path.GetFullPath(Path.Combine(_stateDir, "opcua", "pki", "trusted"));
        Assert.All(paths, p => Assert.Equal(root, Path.GetDirectoryName(Path.GetFullPath(p))));
        Assert.Equal(Path.Combine(root, "press"), application.TrustedStorePath("press")); // existing stores keep their place
        Assert.Equal(Path.Combine(root, "line-1"), application.TrustedStorePath("line-1"));

        // Each driver's list is its own: rewriting one does not replace the other's.
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        X509Certificate2 Cert(string cn) => new CertificateRequest($"CN={cn}", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var x = Cert("Server X");
        using var y = Cert("Server Y");
        application.WriteTrustList("press", null, x.ExportCertificatePem());
        application.WriteTrustList("press.", null, y.ExportCertificatePem());
        Assert.Equal(new[] { $"{x.Thumbprint}.der" }, Directory.GetFiles(Path.Combine(application.TrustedStorePath("press"), "certs")).Select(Path.GetFileName));
        Assert.Equal(new[] { $"{y.Thumbprint}.der" }, Directory.GetFiles(Path.Combine(application.TrustedStorePath("press."), "certs")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Driver_CountsErrorsAndBacksOff_WhenTheServerIsUnreachable()
    {
        var driver = new OpcUaPlcDriver(OpcConfig("opc.tcp://127.0.0.1:1", "None", "None"),
            new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance), null, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);

        await PlcTestWait.UntilAsync(() => driver.GetHealth().ErrorCount > 0, TimeSpan.FromSeconds(30), "a connection error");
        var health = driver.GetHealth();
        Assert.False(health.Connected);
        Assert.NotNull(health.LastError);
        Assert.Empty(driver.Values);

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(PlcConnectionState.Stopped), driver.GetHealth().State);
    }

    [Fact]
    public void RefusalStatus_IsTheBadCreateStatus_OrNotCreated_AndNullForACreatedItem()
    {
        Assert.Null(OpcUaPlcDriver.RefusalStatus(true, null));
        Assert.Null(OpcUaPlcDriver.RefusalStatus(true, new ServiceResult(Opc.Ua.StatusCodes.Good)));
        Assert.Equal("BadMonitoredItemFilterUnsupported", OpcUaPlcDriver.RefusalStatus(false, new ServiceResult(Opc.Ua.StatusCodes.BadMonitoredItemFilterUnsupported)));
        Assert.Equal("BadTooManyMonitoredItems", OpcUaPlcDriver.RefusalStatus(true, new ServiceResult(Opc.Ua.StatusCodes.BadTooManyMonitoredItems)));
        Assert.Equal("not created", OpcUaPlcDriver.RefusalStatus(false, null));
    }

    [Fact]
    public void MarkUnmonitoredBad_MarksThePointOfAnItemTheServerDidNotCreateBad()
    {
        var config = OpcConfig("opc.tcp://127.0.0.1:1", "None", "None");
        var application = new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance);
        var driver = new OpcUaPlcDriver(config, application, null, NullLogger.Instance);
        var point = config.Points[0];
        var item = new MonitoredItem(application.Telemetry, new MonitoredItemOptions { DisplayName = point.Field, StartNodeId = new NodeId("StepUp", 2) }) { Handle = point };

        Assert.Equal(1, driver.MarkUnmonitoredBad(new[] { item }));

        Assert.False(driver.Values[point.Field].IsGood);
        Assert.Null(driver.Values[point.Field].Value);
        Assert.Equal(1, driver.GetHealth().ErrorCount);
        Assert.Contains("PartsProduced", driver.GetHealth().LastError);
        Assert.Contains("not monitored: not created", driver.GetHealth().LastError);
    }

    [Fact]
    public void ResolvePoints_LeavesOutAPointWhoseNamespaceTheServerDoesNotKnow_AndMarksItBad()
    {
        var config = OpcConfig("opc.tcp://127.0.0.1:1", "None", "None");
        config.Points.Add(new PlcPointConfig { Field = "Typo", Address = "nsu=http://microsoft.com/Opc/OpcPlx/;s=StepUp" });
        var driver = new OpcUaPlcDriver(config, new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance), null, NullLogger.Instance);
        var table = new NamespaceTable();
        table.Append(PlcNamespace);

        var resolved = driver.ResolvePoints(table);

        Assert.Equal(new[] { "PartsProduced", "MachineRunning", "TemperatureC" }, resolved.Select(r => r.Point.Field));
        Assert.Equal(new NodeId("StepUp", 1), resolved[0].NodeId);
        Assert.False(driver.Values["Typo"].IsGood);
        Assert.Contains("unknown to the server", driver.GetHealth().LastError);
        Assert.Contains("Typo", driver.GetHealth().LastError);
    }

    // --- Real server (opc-plc) ------------------------------------------------------------------

    private static string ServerUrl => Environment.GetEnvironmentVariable(OpcUaFactAttribute.EnvironmentVariable)!;

    private static PlcDriverConfig OpcConfig(string endpoint, string policy, string mode, string? trustedPem = null) => new()
    {
        Name = "opcplc",
        Kind = PlcDriverKinds.OpcUa,
        Endpoint = endpoint,
        PublishIntervalMs = 500,
        StationId = "ST-01",
        OpcUa = new OpcUaDriverOptions
        {
            SecurityPolicy = policy,
            SecurityMode = mode,
            AllowUnsecured = policy == "None",
            TrustedServerCertificatesPem = trustedPem,
            KeepAliveIntervalMs = 1000
        },
        Points =
        {
            new PlcPointConfig { Field = "PartsProduced", Address = $"nsu={PlcNamespace};s=StepUp", SamplingIntervalMs = 250 },
            new PlcPointConfig { Field = "MachineRunning", Address = $"nsu={PlcNamespace};s=AlternatingBoolean", SamplingIntervalMs = 250 },
            new PlcPointConfig { Field = "TemperatureC", Address = $"nsu={PlcNamespace};s=RandomSignedInt32", Scale = 0.001, Offset = 20 }
        }
    };

    private async Task<(OpcUaPlcDriver Driver, CancellationTokenSource Cts, Task Run)> StartAsync(PlcDriverConfig config)
    {
        var driver = new OpcUaPlcDriver(config, new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance), null, NullLogger.Instance);
        var cts = new CancellationTokenSource();
        var run = Task.Run(() => driver.RunAsync(cts.Token));
        await Task.Yield();
        return (driver, cts, run);
    }

    private static async Task StopAsync(OpcUaPlcDriver driver, CancellationTokenSource cts, Task run)
    {
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        await driver.DisposeAsync();
        cts.Dispose();
    }

    [OpcUaFact]
    public async Task RealServer_Unsecured_ReadsAndSubscribes_AndBuildsAStationBlock()
    {
        var (driver, cts, run) = await StartAsync(OpcConfig(ServerUrl, "None", "None"));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.Values.Count == 3 && driver.Values.Values.All(v => v.IsGood), TimeSpan.FromSeconds(30), "three good values");
            var first = Convert.ToDouble(driver.Values["PartsProduced"].Value);
            await PlcTestWait.UntilAsync(() => Convert.ToDouble(driver.Values["PartsProduced"].Value) != first, TimeSpan.FromSeconds(15), "a data change notification");

            var health = driver.GetHealth();
            Assert.True(health.Connected);
            Assert.Equal(3, health.PointsGood);
            Assert.True(health.ReadCount >= 4);
            Assert.IsType<bool>(driver.Values["MachineRunning"].Value);
            Assert.IsType<double>(driver.Values["TemperatureC"].Value); // scaled

            var block = PlcMemoryBlockBuilder.Build(driver.Config, driver.Values)!;
            Assert.Equal(QualityCode.QualityGood, block.Quality);
            Assert.Equal("OpcUa.opcplc", block.SymbolName);
            Assert.Equal("ST-01", block.Metadata["StationId"]);
            Assert.Equal(TelemetryValue.ValueOneofCase.StructValue, block.StructuredValue.ValueCase);
            Assert.True(block.StructuredValue.StructValue.Fields.ContainsKey("PartsProduced"));
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }
    }

    [OpcUaFact]
    public async Task RealServer_UnknownNode_IsReportedWhileTheOtherNodesKeepFlowing()
    {
        var config = OpcConfig(ServerUrl, "None", "None");
        config.Points.Add(new PlcPointConfig { Field = "Missing", Address = "ns=3;s=DoesNotExist" });
        var (driver, cts, run) = await StartAsync(config);
        try
        {
            await PlcTestWait.UntilAsync(() => driver.Values.TryGetValue("PartsProduced", out var v) && v.IsGood, TimeSpan.FromSeconds(30), "a good value");
            await PlcTestWait.UntilAsync(() => driver.GetHealth().LastError?.Contains("DoesNotExist") == true, TimeSpan.FromSeconds(10), "the node error");
            Assert.False(driver.Values.TryGetValue("Missing", out var missing) && missing.IsGood);
            Assert.Equal(QualityCode.QualityUncertain, PlcMemoryBlockBuilder.Build(driver.Config, driver.Values)!.Quality);
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }
    }

    [OpcUaFact]
    public async Task RealServer_StructuredNode_IsBad_NotItsTypeName()
    {
        var config = OpcConfig(ServerUrl, "None", "None");
        config.Points.Add(new PlcPointConfig { Field = "ServerStatus", Address = "i=2256" }); // ServerStatusDataType, a structure
        var (driver, cts, run) = await StartAsync(config);
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3 && driver.Values.ContainsKey("ServerStatus"), TimeSpan.FromSeconds(30), "the values");
            Assert.False(driver.Values["ServerStatus"].IsGood);
            Assert.Null(driver.Values["ServerStatus"].Value);
            await PlcTestWait.UntilAsync(() => driver.GetHealth().LastError?.Contains("structure not supported") == true, TimeSpan.FromSeconds(10), "the error");
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }
    }

    [OpcUaFact]
    public async Task RealServer_PointWithAnUnknownNamespace_DoesNotStopTheOthers()
    {
        var config = OpcConfig(ServerUrl, "None", "None");
        config.Points.Add(new PlcPointConfig { Field = "Typo", Address = "nsu=urn:vendor:typo;s=Line1.Speed" });
        var (driver, cts, run) = await StartAsync(config);
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(30), () => $"the other values ({driver.GetHealth().LastError})");
            Assert.False(driver.Values["Typo"].IsGood);
            Assert.Contains("urn:vendor:typo", driver.GetHealth().LastError);
            Assert.True(driver.GetHealth().Connected);
            Assert.Equal(0, driver.GetHealth().ReconnectCount);
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }
    }

    [OpcUaFact]
    public async Task RealServer_NodeTheServerRefusesToMonitor_IsBad_NotFrozenAtItsConnectValue()
    {
        // A Percent deadband needs an EURange: the server reads StepUp, but refuses a monitored item with that filter.
        var config = OpcConfig(ServerUrl, "None", "None");
        config.Points.Add(new PlcPointConfig { Field = "Refused", Address = $"nsu={PlcNamespace};s=StepUp", DeadbandType = "Percent", DeadbandValue = 1 });
        var (driver, cts, run) = await StartAsync(config);
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().LastError?.Contains("not monitored") == true, TimeSpan.FromSeconds(30), "the refused monitored item");
            await PlcTestWait.UntilAsync(() => new[] { "PartsProduced", "MachineRunning", "TemperatureC" }.All(f => driver.Values.TryGetValue(f, out var v) && v.IsGood),
                TimeSpan.FromSeconds(10), "the monitored values");
            // The value read at connect is not kept as good for the whole session.
            Assert.True(driver.Values.TryGetValue("Refused", out var refused));
            Assert.False(refused.IsGood);
            Assert.Null(refused.Value);
            Assert.Equal(3, driver.GetHealth().PointsGood);
            Assert.True(driver.GetHealth().Connected);
            var block = PlcMemoryBlockBuilder.Build(driver.Config, driver.Values)!;
            Assert.Equal(QualityCode.QualityUncertain, block.Quality);
            Assert.False(block.StructuredValue.StructValue.Fields.ContainsKey("Refused"));
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }
    }

    [OpcUaFact]
    public async Task RealServer_SignAndEncrypt_RefusesAnUntrustedServer_AndConnectsOnceItIsTrusted()
    {
        // Untrusted: the session is refused and the server certificate lands in the rejected store.
        var (driver, cts, run) = await StartAsync(OpcConfig(ServerUrl, "Basic256Sha256", "SignAndEncrypt"));
        var application = new OpcUaClientApplication(_stateDir, NullLoggerFactory.Instance);
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().ErrorCount > 0, TimeSpan.FromSeconds(30), "the refused session");
            Assert.False(driver.GetHealth().Connected);
            Assert.Empty(driver.Values);
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }

        var rejected = Directory.GetFiles(Path.Combine(application.RejectedStorePath, "certs"), "*.der");
        Assert.NotEmpty(rejected);
        using var serverCertificate = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(rejected[0]));

        // Trusted through TrustedServerCertificatesPem: signed and encrypted session with values.
        var (trustedDriver, trustedCts, trustedRun) = await StartAsync(OpcConfig(ServerUrl, "Basic256Sha256", "SignAndEncrypt", serverCertificate.ExportCertificatePem()));
        try
        {
            await PlcTestWait.UntilAsync(() => trustedDriver.Values.Count == 3 && trustedDriver.Values.Values.All(v => v.IsGood), TimeSpan.FromSeconds(30), "values over SignAndEncrypt");
            Assert.True(trustedDriver.GetHealth().Connected);
        }
        finally
        {
            await StopAsync(trustedDriver, trustedCts, trustedRun);
        }
    }

    [OpcUaFact]
    public async Task RealServer_Restart_ReconnectsAndResumesValues()
    {
        var container = Environment.GetEnvironmentVariable(OpcUaFactAttribute.ContainerVariable);
        if (string.IsNullOrWhiteSpace(container)) return; // needs a container this test may restart

        var (driver, cts, run) = await StartAsync(OpcConfig(ServerUrl, "None", "None"));
        try
        {
            await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(30), "initial values");

            using (var restart = Process.Start(new ProcessStartInfo("docker", $"restart {container}") { RedirectStandardOutput = true, RedirectStandardError = true })!)
            {
                await restart.WaitForExitAsync();
                Assert.Equal(0, restart.ExitCode);
            }

            await PlcTestWait.UntilAsync(() => driver.GetHealth().ReconnectCount > 0, TimeSpan.FromSeconds(60), "the lost session");
            await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected && driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(90), "values after the restart");
        }
        finally
        {
            await StopAsync(driver, cts, run);
        }
    }
}
