using System;
using Heimdall.Agent.Daemon.Infrastructure.FileSystem;
using Xunit;

namespace Heimdall.Backend.Tests;

public class PiiSafeScannerAndSecurityTests
{
    [Theory]
    [InlineData(@"C:\Users\JohnDoe\AppData\Local\Google\Chrome\User Data", true)]
    [InlineData(@"C:\Users\JohnDoe\AppData\Local\Microsoft\Edge\User Data", true)]
    [InlineData(@"/home/operator/.config/google-chrome/Default", true)]
    [InlineData(@"C:\Users\JohnDoe\AppData\Roaming\Mozilla\Firefox\Profiles", true)]
    [InlineData(@"C:\Program Files\App\node_modules\package", true)]
    [InlineData(@"C:\Projects\Heimdall\.git\objects", true)]
    [InlineData(@"C:\Windows\ServiceProfiles\LocalService\AppData", true)]
    [InlineData(@"/home/operator/profile/history", true)]
    [InlineData(@"C:\TwinCAT\3.1\Boot", false)]
    [InlineData(@"/opt/heimdall/recipes", false)]
    [InlineData(@"C:\ProgramData\Siemens\Automation", false)]
    // Whole segments only (the old check matched substrings, so these recipe directories were dropped too)
    [InlineData(@"C:\Recipes\BatchHistory", false)]
    [InlineData(@"/opt/recipes/Sessions2024", false)]
    [InlineData(@"/srv/recipes/line.github", false)]
    public void SensitivePathFilter_ExcludesBrowserProfilesAndSystemStores_ByWholeSegments(string path, bool excluded)
    {
        Assert.Equal(excluded, SensitivePathFilter.IsExcludedDirectory(path));
        Assert.Equal(excluded, SensitivePathFilter.IsExcluded(path + "/recipe.json"));
    }

    [Theory]
    [InlineData("NTUSER.DAT", true)]
    [InlineData("ntuser.dat.LOG1", true)]
    [InlineData("UsrClass.dat.LOG2", true)]
    [InlineData(".bash_history", true)]
    [InlineData("ConsoleHost_history.txt", true)]
    [InlineData("id_rsa", true)]
    [InlineData("known_hosts", true)]
    [InlineData("client.key", true)]
    [InlineData("server.PEM", true)]
    [InlineData("SYSTEM", true)]
    [InlineData("pagefile.sys", true)]
    [InlineData("recipe_op10.xml", false)]
    [InlineData("system.json", false)]
    [InlineData("keys.csv", false)]
    [InlineData("id_rsa.pub", false)]
    [InlineData("O1234.nc", false)]
    public void SensitivePathFilter_ExcludesHivesHistoriesAndPrivateKeys(string fileName, bool excluded)
    {
        Assert.Equal(excluded, SensitivePathFilter.IsExcludedFileName(fileName));
        Assert.Equal(excluded, SensitivePathFilter.IsExcluded("/opt/heimdall/recipes/" + fileName));
    }

    [Theory]
    [InlineData(typeof(Heimdall.Backend.Api.Controllers.V1.ClientPcController))]
    [InlineData(typeof(Heimdall.Backend.Api.Controllers.V1.MachineController))]
    [InlineData(typeof(Heimdall.Backend.Api.Controllers.V1.InventoryController))]
    [InlineData(typeof(Heimdall.Backend.Api.Controllers.V1.MaintenanceTicketController))]
    [InlineData(typeof(Heimdall.Backend.Api.Controllers.V1.DashboardController))]
    public void SensitiveControllers_MustHaveAuthorizeAttribute(Type controllerType)
    {
        var authAttr = controllerType.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true);
        Assert.NotEmpty(authAttr);
    }

    [Fact]
    public void MaintenanceHub_MustHaveAuthorizeAttributeWithMaintenancePolicy()
    {
        var hubType = typeof(Heimdall.Backend.Api.Hubs.MaintenanceHub);
        var authAttrs = hubType.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .ToList();

        Assert.NotEmpty(authAttrs);
        Assert.Contains(authAttrs, a => a.Policy == "MaintenanceOperations");
    }

    [Fact]
    public void AppDbContext_RejectsShortOrMissingEncryptionKeyInNonDev()
    {
        var previousEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var previousKey = Environment.GetEnvironmentVariable("HEIMDALL_ENCRYPTION_KEY");

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
            Environment.SetEnvironmentVariable("HEIMDALL_ENCRYPTION_KEY", null);

            // Must throw InvalidOperationException when in Production without key
            Assert.Throws<InvalidOperationException>(() => Heimdall.Shared.Data.EncryptedStringConverter.Encrypt("test_text"));

            // Must throw when key is shorter than 32 chars
            Environment.SetEnvironmentVariable("HEIMDALL_ENCRYPTION_KEY", "short_key_under_32_bytes");
            Assert.Throws<InvalidOperationException>(() => Heimdall.Shared.Data.EncryptedStringConverter.Encrypt("test_text"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previousEnv);
            Environment.SetEnvironmentVariable("HEIMDALL_ENCRYPTION_KEY", previousKey);
        }
    }
}
