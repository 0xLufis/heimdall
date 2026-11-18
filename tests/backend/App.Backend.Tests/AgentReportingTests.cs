using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using App.Agent.Daemon;
using App.Agent.Daemon.CommandHandling;
using App.Agent.Daemon.Interfaces;
using App.Agent.Daemon.Reporting;
using App.Contracts.Drivers;
using App.Contracts.Errors;
using App.Shared.Protos;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

public class AgentReportingTests
{
    private class TestConfigService : IConfigurationService
    {
        public AgentConfig Config { get; set; } = new AgentConfig { AllowRemoteExecution = true, AllowLegacyCommandSignatures = true };
        public bool VerifyResult { get; set; } = true;

        public bool VerifyServerSignature(byte[] data, string? signatureBase64) => VerifyResult;
        public bool UpdateConfigSigned(string payload, string? signature) => true;
        public bool ApplyAuthenticatedConfigUpdate(string payload) => true;
        public void LoadConfig() { }
        public void SaveConfig(AgentConfig config) { }
    }

    private class TestFileSystemScanner : IFileSystemScanner
    {
        public IEnumerable<DiscoveredAsset> ScanDirectory(string rootPath, System.Threading.CancellationToken ct = default)
        {
            return Array.Empty<DiscoveredAsset>();
        }
    }

    [Fact]
    public void DriversComponentContributor_ProducesStructuredDriverInventory()
    {
        var contributor = new DriversComponentContributor();
        var data = new SystemInfoData
        {
            Hostname = "TEST-NODE",
            Hardware = new HardwareInfo
            {
                Drivers = new List<DeviceDriver>
                {
                    new DeviceDriver
                    {
                        DeviceName = "Fieldbus Interface Card",
                        Service = "fb_rt",
                        DriverVersion = "2.1.0",
                        Provider = "Hardware Automation",
                        HardwareId = @"PCI\VEN_8086&DEV_1234",
                        DeviceId = @"PCI\VEN_8086&DEV_1234\0001",
                        InfName = "oem10.inf",
                        Category = "Fieldbus",
                        Status = "Running",
                        IsBound = true
                    }
                }
            }
        };

        var component = contributor.CreateComponent(data);

        Assert.NotNull(component);
        Assert.Equal("Drivers", component.Name);
        Assert.Equal("Kernel", component.Technology);
        Assert.Equal("driver", component.Type);

        var deserialized = JsonSerializer.Deserialize<List<DeviceDriver>>(component.DataJson);
        Assert.NotNull(deserialized);
        Assert.Single(deserialized);
        Assert.Equal("Fieldbus Interface Card", deserialized[0].DeviceName);
        Assert.Equal(@"PCI\VEN_8086&DEV_1234", deserialized[0].HardwareId);
        Assert.Equal("Fieldbus", deserialized[0].Category);
    }

    private sealed class NoDrivers : IDriverDiscoveryService
    {
        public List<DeviceDriver> DiscoverInstalledDrivers() => new();
    }

    [Fact]
    public void LiveTelemetryText_HasADecimalPoint_InACommaDecimalCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // The agent service runs in the machine's culture; on a German or Hungarian system this wrote "7,3%".
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("7.3%", LiveTelemetryData.FormatPercent(7.3));

            var service = new SystemInfoService(NullLogger<SystemInfoService>.Instance, new NoDrivers());
            service.GetSystemInfo(); // the first CPU reading only primes the counters
            System.Threading.Thread.Sleep(100);
            var live = service.GetSystemInfo().LiveTelemetry;
            Assert.NotNull(live);
            Assert.DoesNotContain(",", live.CpuLoad);
            Assert.DoesNotContain(",", live.RamUsage);
            Assert.Equal(live.RamUsagePercent, double.Parse(live.RamUsage.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void PhysicalDrivesComponentContributor_ProducesPhysicalDrivesInventory()
    {
        var contributor = new PhysicalDrivesComponentContributor();
        var data = new SystemInfoData
        {
            Hostname = "TEST-NODE",
            Disk = new DiskData
            {
                PhysicalDrives = new List<PhysicalDriveInfo>
                {
                    new PhysicalDriveInfo
                    {
                        Model = "Samsung SSD 970 EVO 1TB",
                        SerialNumber = "S4EVNX0M123456",
                        SizeBytes = 1000204886016,
                        InterfaceType = "NVMe"
                    }
                }
            }
        };

        var component = contributor.CreateComponent(data);

        Assert.NotNull(component);
        Assert.Equal("PhysicalDrives", component.Name);
        Assert.Equal("Agent", component.Technology);
        Assert.Equal("hardware", component.Type);

        var drives = JsonSerializer.Deserialize<List<PhysicalDriveInfo>>(component.DataJson);
        Assert.NotNull(drives);
        Assert.Single(drives);
        Assert.Equal("Samsung SSD 970 EVO 1TB", drives[0].Model);
        Assert.Equal("NVMe", drives[0].InterfaceType);
    }

    [Fact]
    public async Task CommandHandler_RejectsPathTraversal_InFileCheck()
    {
        var configService = new TestConfigService();
        var fileScanner = new TestFileSystemScanner();
        var handler = new CommandHandler(configService, fileScanner, NullLogger<CommandHandler>.Instance);

        var command = new ServerCommand
        {
            Type = "FILE_CHECK",
            Payload = "../../../etc/shadow"
        };

        var result = await handler.HandleCommandAsync(command);

        Assert.False(result.Success);
        Assert.Equal(ErrorCode.PathTraversalDetected, result.ErrorCode);
    }

    [Fact]
    public async Task CommandHandler_RejectsExecutableExtension_InFileCheck()
    {
        var configService = new TestConfigService();
        var fileScanner = new TestFileSystemScanner();
        var handler = new CommandHandler(configService, fileScanner, NullLogger<CommandHandler>.Instance);

        var command = new ServerCommand
        {
            Type = "FILE_CHECK",
            Payload = "/tmp/exploit.bat"
        };

        var result = await handler.HandleCommandAsync(command);

        Assert.False(result.Success);
        Assert.Equal(ErrorCode.UnsafeCommandDetected, result.ErrorCode);
    }

    [Fact]
    public async Task CommandHandler_RejectsShellChaining_InShellExec()
    {
        var configService = new TestConfigService();
        var fileScanner = new TestFileSystemScanner();
        var handler = new CommandHandler(configService, fileScanner, NullLogger<CommandHandler>.Instance);

        var command = new ServerCommand
        {
            Type = "SHELL_EXEC",
            Payload = "echo safe; rm -rf /"
        };

        var result = await handler.HandleCommandAsync(command);

        Assert.False(result.Success);
        Assert.Equal(ErrorCode.UnsafeCommandDetected, result.ErrorCode);
    }

    [Fact]
    public void LinuxSoftwareInventory_IsThePackageManagersList_NeverAPlaceholder()
    {
        // dpkg-query / rpm print "name<TAB>version", pacman "name version".
        Assert.Equal(new[] { "libc6 (v2.39-0ubuntu8)", "openssl (v3.0.13-0ubuntu3)" },
            SystemInfoService.ParsePackageList("openssl\t3.0.13-0ubuntu3\nlibc6\t2.39-0ubuntu8\n\nopenssl\t3.0.13-0ubuntu3\n", '\t'));
        Assert.Equal(new[] { "acl (v2.4.0-1)", "glibc (v2.42+r9-1)" }, SystemInfoService.ParsePackageList("glibc 2.42+r9-1\nacl 2.4.0-1\n", ' '));

        var calls = new List<string>();
        string? Run(string command, string arguments, TimeSpan timeout)
        {
            calls.Add($"{command} {arguments}");
            return command == "dpkg-query" ? "bash\t5.2.21-2ubuntu4\n" : null;
        }
        Assert.Equal(new[] { "bash (v5.2.21-2ubuntu4)" }, SystemInfoService.ReadLinuxPackages(Run, path => path is "/usr/bin/dpkg-query" or "/usr/bin/dpkg"));
        Assert.Equal("dpkg-query -W -f=${Package}\\t${Version}\\n", Assert.Single(calls));

        // No package manager, or one that does not answer in time: no data, not "dpkg-based system".
        Assert.Empty(SystemInfoService.ReadLinuxPackages(Run, _ => false));
        Assert.Empty(SystemInfoService.ReadLinuxPackages((_, _, _) => null, path => path == "/usr/bin/rpm"));

        // On this Linux host, the real package manager answers.
        if (OperatingSystem.IsLinux() && new[] { "/usr/bin/dpkg-query", "/usr/bin/rpm", "/usr/bin/pacman" }.Any(File.Exists))
        {
            var installed = SystemInfoService.ReadLinuxPackages(App.Agent.Daemon.Lifecycle.OsShutdownEvidenceProvider.RunCommand, File.Exists);
            Assert.NotEmpty(installed);
            Assert.All(installed, p => Assert.Contains(" (v", p));
        }

        // The demo seeding of fake "installed software" registry entries is gone from the agent.
        Assert.Null(typeof(SystemInfoService).GetMethod("EnsureIndustrialSoftwareRegistryKeys"));
    }

    [Theory]
    [InlineData("EXECUTE_DIAGNOSTIC")]
    [InlineData("SHELL_EXEC")]
    public async Task DiagnosticCommand_SaysItIsNotImplemented_InsteadOfReportingARun(string type)
    {
        var handler = new CommandHandler(new TestConfigService(), new TestFileSystemScanner(), NullLogger<CommandHandler>.Instance);

        var result = await handler.HandleCommandAsync(new ServerCommand { Type = type, Payload = "ipconfig" });

        // It used to answer "Diagnostic command executed" without running anything.
        Assert.False(result.Success);
        Assert.Contains("not implemented", result.Message);
        Assert.Contains("nothing was run", result.Message);
    }

    [Fact]
    public async Task CommandHandler_RejectsUnsignedCommands()
    {
        var configService = new TestConfigService { VerifyResult = false };
        var fileScanner = new TestFileSystemScanner();
        var handler = new CommandHandler(configService, fileScanner, NullLogger<CommandHandler>.Instance);

        var command = new ServerCommand
        {
            Type = "UPDATE_CONFIG",
            Payload = "{}"
        };

        var result = await handler.HandleCommandAsync(command);

        Assert.False(result.Success);
        Assert.Equal(ErrorCode.SignatureVerificationFailed, result.ErrorCode);
    }

    [Fact]
    public void ApiError_SerializationAndFormatting_PreservesCodesAndContext()
    {
        var error = new ApiError(
            ErrorCode.PathTraversalDetected,
            message: "Target path contains illegal directory traversal sequences.",
            details: "AttemptedPath=../../../etc/shadow"
        );

        Assert.Equal(ErrorCode.PathTraversalDetected, error.Code);
        Assert.Equal("PathTraversalDetected", error.CodeName);
        Assert.NotNull(error.Details);

        string json = JsonSerializer.Serialize(error);
        Assert.Contains("\"Code\":1003", json);
        Assert.Contains("\"CodeName\":\"PathTraversalDetected\"", json);
        Assert.Contains("AttemptedPath", json);
    }

    [Fact]
    public void ApiError_Constructors_ReturnStandardResponses()
    {
        var validationErr = new ApiError(ErrorCode.InvalidInput, details: "Hostname cannot be empty.");
        Assert.Equal(ErrorCode.InvalidInput, validationErr.Code);
        Assert.Equal("Invalid input parameter provided.", validationErr.Message);
        Assert.Equal("Hostname cannot be empty.", validationErr.Details);

        var notFoundErr = new ApiError(ErrorCode.EntityNotFound, details: "Client PC not found.");
        Assert.Equal(ErrorCode.EntityNotFound, notFoundErr.Code);
        Assert.Equal("The requested entity was not found.", notFoundErr.Message);

        var forbiddenErr = new ApiError(ErrorCode.AccessDenied, details: "Access denied to requested resource.");
        Assert.Equal(ErrorCode.AccessDenied, forbiddenErr.Code);
        Assert.Equal("Access denied for the requested operation.", forbiddenErr.Message);
    }
}
