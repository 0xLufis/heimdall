using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Reporting;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Validation of <c>AgentConfig.PlcDrivers</c>: updates with a broken driver are refused, a broken
/// driver loaded from disk is disabled (not dropped), and production refuses unsecured OPC UA unless
/// it is explicitly allowed. Also: the system report carries the drivers' health.
/// </summary>
public sealed class PlcDriverConfigValidatorTests
{
    private static PlcDriverConfig Opc(string name = "opc-1") => new()
    {
        Name = name,
        Kind = "opcua",
        Endpoint = "opc.tcp://10.0.0.5:4840",
        Points = { new PlcPointConfig { Field = "SpindleRpm", Address = "ns=2;s=Line1.Speed", DeadbandType = "absolute", DeadbandValue = 0.5 } }
    };

    private static PlcDriverConfig Modbus(string name = "press-1") => new()
    {
        Name = name,
        Kind = PlcDriverKinds.ModbusTcp,
        Endpoint = "10.0.0.7:502",
        Modbus = new ModbusDriverOptions { UnitId = 3 },
        Points = { new PlcPointConfig { Field = "PowerKw", Address = "100", DataType = "Float32", WordOrder = "CDAB" } }
    };

    private static PlcDriverConfig Ads(string name = "cx-1") => new()
    {
        Name = name,
        Kind = PlcDriverKinds.Ads,
        Endpoint = "5.80.201.44.1.1:851",
        Points = { new PlcPointConfig { Field = "TemperatureC", Address = "MAIN.stData.fTemp" } }
    };

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "packaging", "agent"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static List<ConfigIssue> Errors(AgentConfig config) =>
        AgentConfigValidator.Validate(config).Where(i => i.IsError).ToList();

    [Fact]
    public void ValidDriversOfEveryKind_PassAndAreNormalised()
    {
        var config = new AgentConfig { PlcDrivers = { Opc(), Modbus(), Ads() } };

        Assert.Empty(Errors(config));
        Assert.Equal(PlcDriverKinds.OpcUa, config.PlcDrivers[0].Kind);
        Assert.Equal("Absolute", config.PlcDrivers[0].Points[0].DeadbandType);
        Assert.Equal("SignAndEncrypt", config.PlcDrivers[0].OpcUa!.SecurityMode);
    }

    [Fact]
    public void UnsecuredOpcUa_IsRefusedInProduction_UnlessExplicitlyAllowed()
    {
        var driver = Opc();
        driver.OpcUa = new OpcUaDriverOptions { SecurityPolicy = "None", SecurityMode = "None" };
        var production = new AgentConfig { Environment = "Production", PlcDrivers = { driver } };
        Assert.Contains(Errors(production), i => i.Field.EndsWith("OpcUa.SecurityPolicy") && i.Problem.Contains("AllowUnsecured"));

        driver.OpcUa.AllowUnsecured = true;
        Assert.Empty(Errors(production));

        driver.OpcUa.AllowUnsecured = false;
        Assert.Empty(Errors(new AgentConfig { Environment = "Development", PlcDrivers = { driver } }));
    }

    [Fact]
    public void MismatchedPolicyAndMode_IsAnError()
    {
        var driver = Opc();
        driver.OpcUa = new OpcUaDriverOptions { SecurityPolicy = "Basic256Sha256", SecurityMode = "None" };
        Assert.Contains(Errors(new AgentConfig { PlcDrivers = { driver } }), i => i.Field.EndsWith("OpcUa.SecurityMode"));
    }

    [Theory]
    [InlineData("Endpoint")]
    [InlineData("Name")]
    [InlineData("Kind")]
    [InlineData("Points")]
    [InlineData("Field")]
    [InlineData("NodeId")]
    [InlineData("PublishIntervalMs")]
    [InlineData("Scale")]
    [InlineData("Deadband")]
    [InlineData("TrustList")]
    public void BrokenOpcUaDrivers_AreRefused(string broken)
    {
        var driver = Opc();
        switch (broken)
        {
            case "Endpoint": driver.Endpoint = "http://10.0.0.5"; break;
            case "Name": driver.Name = "line 1/2"; break;
            case "Kind": driver.Kind = "Profinet"; break;
            case "Points": driver.Points.Clear(); break;
            case "Field": driver.Points[0].Field = "1abc"; break;
            case "NodeId": driver.Points[0].Address = "Line1.Speed"; break;
            case "PublishIntervalMs": driver.PublishIntervalMs = 10; break;
            case "Scale": driver.Points[0].Scale = double.NaN; break;
            case "Deadband": driver.Points[0].DeadbandType = "Percent"; driver.Points[0].DeadbandValue = 150; break;
            case "TrustList": driver.OpcUa = new OpcUaDriverOptions { TrustedServerCertificatesPem = "not a certificate" }; break;
        }
        Assert.NotEmpty(Errors(new AgentConfig { PlcDrivers = { driver } }));
    }

    [Fact]
    public void BrokenModbusAndAdsDrivers_AreRefused()
    {
        var badArea = Modbus();
        badArea.Points[0].Area = "Coil"; // Float32 coil
        var badUnit = Modbus("press-2");
        badUnit.Modbus!.UnitId = 300;
        var badEndpoint = Ads();
        badEndpoint.Endpoint = "192.168.1.5:851"; // an IP address, not an AMS Net ID
        var embeddedWithoutNetId = Ads("cx-2");
        embeddedWithoutNetId.Ads = new AdsDriverOptions { RouterMode = "Embedded", RemoteHost = "10.0.0.9" };

        var errors = Errors(new AgentConfig { PlcDrivers = { badArea, badUnit, badEndpoint, embeddedWithoutNetId } });

        Assert.Contains(errors, i => i.Field.StartsWith("PlcDrivers[0] (press-1).Points[0]"));
        Assert.Contains(errors, i => i.Field == "PlcDrivers[1] (press-2).Modbus.UnitId");
        Assert.Contains(errors, i => i.Field == "PlcDrivers[2] (cx-1).Endpoint");
        Assert.Contains(errors, i => i.Field == "PlcDrivers[3] (cx-2).Ads.LocalAmsNetId");
    }

    [Theory]
    [InlineData("MAIN.fbBridge", true)]
    [InlineData("  GVL_Line.fbHeimdall  ", true)]
    [InlineData("", true)]                      // blank = unset: writes stay refused
    [InlineData("fbBridge", false)]             // a root variable is <POU or GVL>.<name>
    [InlineData("MAIN..fbBridge", false)]
    [InlineData("MAIN.fbBridge^", false)]
    [InlineData("MAIN.aBridges[1]", false)]
    [InlineData("MAIN.stLine.fbBridge", true)]  // nested instance; its type is checked on the PLC
    public void AdsBridgeInstance_IsAPlainInstancePath(string bridge, bool valid)
    {
        var driver = Ads();
        driver.Ads = new AdsDriverOptions { BridgeInstance = bridge };
        var errors = Errors(new AgentConfig { PlcDrivers = { driver } });
        Assert.Equal(valid, !errors.Any(i => i.Field.EndsWith(".Ads.BridgeInstance", StringComparison.Ordinal)));
        if (valid) Assert.Equal(bridge.Trim().Length == 0 ? null : bridge.Trim(), driver.Ads.BridgeInstance);
    }

    [Fact]
    public void DuplicateNamesAndFields_AreRefused()
    {
        var a = Modbus("dup");
        var b = Modbus("DUP");
        a.Points.Add(new PlcPointConfig { Field = "PowerKw", Address = "200" });
        var errors = Errors(new AgentConfig { PlcDrivers = { a, b } });
        Assert.Contains(errors, i => i.Field.EndsWith(".Name") && i.Problem.Contains("another driver"));
        Assert.Contains(errors, i => i.Field.EndsWith(".Points[1].Field"));
    }

    [Fact]
    public void TwoEnabledDrivers_WithTheSameBlockSymbol_AreRefused()
    {
        // Station A over OPC UA, station B over Modbus, both "Telemetry": one backend block identity.
        var a = Opc("station-a");
        a.SymbolName = "Telemetry";
        var b = Modbus("station-b");
        b.SymbolName = " Telemetry ";
        var errors = Errors(new AgentConfig { PlcDrivers = { a, b } });
        var error = Assert.Single(errors);
        Assert.Equal("PlcDrivers[1] (station-b).SymbolName", error.Field);
        Assert.Contains("station-a", error.Problem);

        // A configured symbol equal to another driver's default ({Kind}.{Name}) collides too.
        var c = Modbus("press-2");
        c.SymbolName = "OpcUa.station-a";
        Assert.Contains(Errors(new AgentConfig { PlcDrivers = { Opc("station-a"), c } }), i => i.Field == "PlcDrivers[1] (press-2).SymbolName");

        // Not refused: a disabled duplicate (it publishes nothing), and ADS blocks of different targets.
        b.Enabled = false;
        Assert.Empty(Errors(new AgentConfig { PlcDrivers = { a, b } }));
        var cx1 = Ads("cx-1");
        cx1.SymbolName = "Telemetry";
        var cx2 = Ads("cx-2");
        cx2.Endpoint = "5.80.201.45.1.1:851";
        cx2.SymbolName = "Telemetry";
        Assert.Empty(Errors(new AgentConfig { PlcDrivers = { cx1, cx2 } }));
        var cx3 = Ads("cx-3");
        cx3.SymbolName = "Telemetry"; // same target and port as cx-1
        Assert.Contains(Errors(new AgentConfig { PlcDrivers = { cx1, cx3 } }), i => i.Field == "PlcDrivers[1] (cx-3).SymbolName");
    }

    [Fact]
    public void Repair_DisablesTheSecondDriverOfABlockSymbol_AndKeepsTheFirst()
    {
        var a = Opc("station-a");
        a.SymbolName = "Telemetry";
        var b = Modbus("station-b");
        b.SymbolName = "Telemetry";
        var config = new AgentConfig { PlcDrivers = { a, b } };

        var issues = AgentConfigValidator.Repair(config);

        Assert.True(config.PlcDrivers[0].Enabled);
        Assert.False(config.PlcDrivers[1].Enabled);
        Assert.Contains(issues, i => i.Field == "PlcDrivers[1] (station-b).SymbolName" && i.Repair == "driver disabled");
    }

    [Fact]
    public void AdsRouterTcpPort_IsNoSettingAnyMore_AndAConfigurationThatHasItStillLoads()
    {
        // It never reached the embedded router (always 48898); it is neither offered nor written any more.
        Assert.DoesNotContain("RouterTcpPort", System.Text.Json.JsonSerializer.Serialize(new AdsDriverOptions()), StringComparison.Ordinal);

        var json = """
            { "PlcDrivers": [ { "Name": "cx-1", "Kind": "Ads", "Endpoint": "5.80.201.44.1.1:851",
              "Ads": { "RouterMode": "Embedded", "LocalAmsNetId": "10.0.0.20.1.1", "RemoteHost": "10.0.0.9", "RouterTcpPort": 48899 },
              "Points": [ { "Field": "TemperatureC", "Address": "MAIN.fTemp" } ] } ] }
            """;
        var config = AgentConfigStore.TryParse(System.Text.Encoding.UTF8.GetBytes(json), out _, out var detail);
        Assert.True(config != null, detail);
        Assert.Empty(Errors(config!));
        Assert.Equal("Embedded", config!.PlcDrivers[0].Ads!.RouterMode);
    }

    [Fact]
    public void EmbeddedAdsDrivers_MustShareTheLocalNetId()
    {
        var first = Ads("cx-1");
        first.Ads = new AdsDriverOptions { RouterMode = "Embedded", LocalAmsNetId = "10.0.0.20.1.1", RemoteHost = "10.0.0.9" };
        var second = Ads("cx-2");
        second.Endpoint = "5.80.201.45.1.1:851";
        second.Ads = new AdsDriverOptions { RouterMode = "Embedded", LocalAmsNetId = "10.0.0.21.1.1", RemoteHost = "10.0.0.10" };
        Assert.Contains(Errors(new AgentConfig { PlcDrivers = { first, second } }), i => i.Field == "PlcDrivers[1] (cx-2).Ads.LocalAmsNetId");
    }

    [Fact]
    public void Repair_DisablesABrokenDriver_AndKeepsTheOthersRunning()
    {
        var broken = Modbus("broken");
        broken.Endpoint = "";
        var config = new AgentConfig { PlcDrivers = { Opc(), broken, null! } };

        var issues = AgentConfigValidator.Repair(config);

        Assert.Equal(2, config.PlcDrivers.Count); // the null entry is dropped
        Assert.True(config.PlcDrivers[0].Enabled);
        Assert.False(config.PlcDrivers[1].Enabled);
        Assert.Contains(issues, i => i.Field == "PlcDrivers[1] (broken).Endpoint" && i.Repair == "driver disabled");
        // Loaded again: the disabled driver's problems are warnings, nothing is refused.
        Assert.DoesNotContain(AgentConfigValidator.Repair(config), i => i.IsError);
    }

    [Fact]
    public void ConfigurationService_RefusesAnUpdateWithABrokenDriver()
    {
        var root = Path.Combine(Path.GetTempPath(), "heimdall-plcvalidator-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new ConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ConfigurationService>.Instance,
                new AgentConfig(), Heimdall.Agent.Daemon.Infrastructure.Persistence.AgentPaths.ForRoot(root));
            var broken = Opc();
            broken.Points[0].Address = "not-a-node";

            Assert.False(service.TryUpdate(c => c.PlcDrivers.Add(broken), out var problems));
            Assert.Contains(problems, p => p.Field.Contains("Points[0].Address"));
            Assert.Empty(service.Config.PlcDrivers);

            Assert.True(service.TryUpdate(c => c.PlcDrivers.Add(Opc()), out _));
            Assert.Single(service.Config.PlcDrivers);
        }
        finally
        {
            TestDirectory.TryDelete(root);
        }
    }

    [Fact]
    public void PackagedExample_IsAValidProductionConfiguration()
    {
        var path = Path.Combine(RepoRoot(), "packaging", "agent", "plc-drivers.example.json");
        var config = System.Text.Json.JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path))!;

        Assert.Equal(4, config.PlcDrivers.Count);
        Assert.Equal(PlcDriverKinds.All.OrderBy(k => k), config.PlcDrivers.Select(d => d.Kind).OrderBy(k => k));
        Assert.Empty(Errors(config));
    }

    [Fact]
    public void SystemReport_CarriesDriverHealth_EvenWithoutTheAdsSimulation()
    {
        var data = new SystemInfoData
        {
            IndustrialOt = new IndustrialOtData
            {
                AdsState = "DISABLED",
                PlcDrivers = { new Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverHealth { Name = "press-1", Kind = "ModbusTcp", State = "Connected", Connected = true, ErrorCount = 4 } }
            }
        };

        var component = new IndustrialOtComponentContributor().CreateComponent(data);

        Assert.NotNull(component);
        Assert.Equal("IndustrialOT", component!.Name);
        using var json = System.Text.Json.JsonDocument.Parse(component.DataJson);
        var driver = Assert.Single(json.RootElement.GetProperty("PlcDrivers").EnumerateArray());
        Assert.Equal(4, driver.GetProperty("ErrorCount").GetInt64());

        Assert.Null(new IndustrialOtComponentContributor().CreateComponent(new SystemInfoData()));
    }
}
