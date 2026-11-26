using Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Security review r10 [E] A1: on Windows the Lua <c>fs</c> API checked a path for links and then opened it by path, so
/// a junction swapped in between redirected a SYSTEM write. These are the pure parts of the handle-based check
/// (<see cref="FsLuaApi.WindowsHandles"/>); the Win32 calls themselves only run on Windows and were not run here.
/// </summary>
public class FsLuaApiWindowsHandleTests
{
    [Theory]
    [InlineData(@"\\?\C:\recipes\a.txt", @"C:\recipes\a.txt")]
    [InlineData(@"\\?\C:\", @"C:\")]
    [InlineData(@"\\?\UNC\fileserver\recipes\a.txt", @"\\fileserver\recipes\a.txt")]
    [InlineData(@"\\?\unc\fileserver\recipes\", @"\\fileserver\recipes")]
    [InlineData(@"C:\recipes\", @"C:\recipes")]
    [InlineData(@"C:\", @"C:\")]
    public void FinalPaths_AreNormalised(string finalPath, string expected)
    {
        Assert.Equal(expected, FsLuaApi.WindowsHandles.NormalizeFinalPath(finalPath));
    }

    [Theory]
    // The object opened is the one checked (case and the extended-length prefix do not matter).
    [InlineData(@"C:\", @"C:\recipes\out\job.txt", @"\\?\C:\", @"\\?\C:\Recipes\OUT\job.txt")]
    // The agent's own root may be a short name; the expected path starts at the root's final path.
    [InlineData(@"C:\Users\RUNNER~1\AppData\data", @"C:\Users\RUNNER~1\AppData\data\notes\a.txt", @"\\?\C:\Users\runneradmin\AppData\data", @"\\?\C:\Users\runneradmin\AppData\data\notes\a.txt")]
    [InlineData(@"\\fileserver\recipes", @"\\fileserver\recipes\a.txt", @"\\?\UNC\fileserver\recipes\", @"\\?\UNC\fileserver\recipes\a.txt")]
    public void AnOpenThatLandsWhereChecked_IsAccepted(string root, string full, string rootFinal, string openedFinal)
    {
        Assert.Null(FsLuaApi.WindowsHandles.FinalPathRefusal(root, full, rootFinal, openedFinal));
    }

    [Theory]
    // D:\Recipes\out swapped for a junction to C:\Windows\System32 between the check and the open.
    [InlineData(@"D:\", @"D:\Recipes\out\version.txt", @"\\?\D:\", @"\\?\C:\Windows\System32\version.txt")]
    // A junction inside the scope to another directory of the same scope's volume.
    [InlineData(@"C:\", @"C:\recipes\out\job.txt", @"\\?\C:\", @"\\?\C:\ProgramData\Heimdall\state\job.txt")]
    // An object-manager link redirecting the single file name (\RPC Control).
    [InlineData(@"C:\", @"C:\recipes\job.txt", @"\\?\C:\", @"\\?\C:\recipes\other.txt")]
    // A UNC share that now resolves to a local path, and a path that is not below the root at all.
    [InlineData(@"\\fileserver\recipes", @"\\fileserver\recipes\a.txt", @"\\?\UNC\fileserver\recipes", @"\\?\C:\a.txt")]
    [InlineData(@"C:\recipes", @"C:\recipesX\a.txt", @"\\?\C:\recipes", @"\\?\C:\recipesX\a.txt")]
    public void AnOpenRedirectedByALinkOrJunction_IsRefused(string root, string full, string rootFinal, string openedFinal)
    {
        Assert.NotNull(FsLuaApi.WindowsHandles.FinalPathRefusal(root, full, rootFinal, openedFinal));
    }

    [Theory]
    [InlineData(@"C:\Program Data\Vendor\bin\version.dll")]
    [InlineData(@"D:\Recipes\job.PS1")]
    [InlineData(@"D:\Recipes\run.cmd")]
    [InlineData(@"D:\Recipes\start.lnk")]
    [InlineData("D:/Recipes/setup.msi")]
    public void ProgramsLibrariesAndScripts_AreNotWritten(string full)
    {
        Assert.NotNull(FsLuaApi.WindowsHandles.ExecutableExtensionRefusal(full));
    }

    [Theory]
    [InlineData(@"D:\Recipes\job.txt")]
    [InlineData(@"D:\Recipes\data.json")]
    [InlineData(@"D:\Recipes.exe\job")]      // the directory's name does not count
    [InlineData(@"D:\Recipes\noextension")]
    public void OrdinaryFiles_AreWritten(string full)
    {
        Assert.Null(FsLuaApi.WindowsHandles.ExecutableExtensionRefusal(full));
    }
}
