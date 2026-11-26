using System;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Security review r10 [E] A2: the system-directory list of the Lua <c>fs</c> API covered Linux only, so on
/// TwinCAT/BSD <c>fs.write:/var</c> reached root's crontab (<c>/var/cron/tabs/root</c>) and on macOS
/// <c>/private/etc</c> or <c>/Library/LaunchDaemons</c> were open.
/// </summary>
public class FsLuaApiSystemDirectoryTests
{
    [Theory]
    [InlineData("/var/cron/tabs/root")]          // FreeBSD / TwinCAT/BSD: root's crontab
    [InlineData("/var/at/jobs/x")]
    [InlineData("/var/db/pkg/local.sqlite")]
    [InlineData("/var/backups/passwd.bak")]
    [InlineData("/var/www/html/index.php")]      // Linux: PHP runs without an execute bit
    [InlineData("/var/cache/apt/archives/x.deb")]
    [InlineData("/var/mail/root")]
    [InlineData("/private/etc/sudoers.d/x")]     // macOS: /etc and /var are links into /private
    [InlineData("/Library/LaunchDaemons/x.plist")]
    [InlineData("/System/Library/x")]
    [InlineData("/Applications/x.app/Contents/MacOS/x")]
    [InlineData("/Users/admin/.zshrc")]
    [InlineData("/rescue/sh")]
    [InlineData("/libexec/ld-elf.so.1")]
    public void UnixSystemDirectories_CoverBsdMacOsAndMoreLinuxLocations(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.NotNull(FsLuaApi.SystemDirectoryOf(path));
    }

    [Theory]
    [InlineData(FsLuaApi.HostOs.FreeBsd, "/var/cron/tabs/root")]
    [InlineData(FsLuaApi.HostOs.FreeBsd, "/usr/local/etc/TwinCAT/3.1/x")]
    [InlineData(FsLuaApi.HostOs.MacOs, "/private/var/at/tabs/root")]
    [InlineData(FsLuaApi.HostOs.MacOs, "/LIBRARY/LaunchDaemons/x.plist")]   // case-insensitive file system
    [InlineData(FsLuaApi.HostOs.Linux, "/var/www/html/x.php")]
    public void InjectedUnixHosts_CloseTheirSystemDirectories(FsLuaApi.HostOs os, string path)
    {
        Assert.NotNull(FsLuaApi.SystemDirectoryOf(path, FsLuaApi.SystemDirectoriesFor(os), os));
    }

    [Theory]
    [InlineData(FsLuaApi.HostOs.Linux, "/LIBRARY/LaunchDaemons/x.plist")]   // a different directory on a case-sensitive system
    [InlineData(FsLuaApi.HostOs.Linux, "/data/recipes/x")]
    [InlineData(FsLuaApi.HostOs.FreeBsd, "/var/tmp/x")]
    [InlineData(FsLuaApi.HostOs.MacOs, "/srvdata/x")]                     // prefix of /srv, not inside it
    public void OrdinaryUnixPaths_AreNotSystemDirectories(FsLuaApi.HostOs os, string path)
    {
        Assert.Null(FsLuaApi.SystemDirectoryOf(path, FsLuaApi.SystemDirectoriesFor(os), os));
    }

    private static string WindowsFolder(Environment.SpecialFolder folder) => folder switch
    {
        Environment.SpecialFolder.Windows => @"C:\Windows",
        Environment.SpecialFolder.ProgramFiles => @"C:\Program Files",
        Environment.SpecialFolder.ProgramFilesX86 => @"C:\Program Files (x86)",
        Environment.SpecialFolder.CommonApplicationData => @"C:\ProgramData",
        _ => string.Empty
    };

    private const string WindowsPath = @"C:\Windows\system32;C:\;D:\Siemens\Automation\bin\;""C:\Python312"";%SystemRoot%\x;relative\bin;C:\a\..\Windows";

    [Theory]
    [InlineData(@"C:\ProgramData\Siemens\Automation\config.xml")]   // every vendor's ProgramData tree, not only Microsoft / Beckhoff
    [InlineData(@"c:\programdata\OPC Foundation\x")]
    [InlineData(@"C:\inetpub\wwwroot\web.config")]
    [InlineData(@"D:\Siemens\Automation\bin\version.dll")]           // a PATH directory outside the listed roots
    [InlineData(@"C:\Python312\python3.dll")]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts")]
    public void WindowsSystemDirectories_IncludeProgramDataAndPathDirectories(string path)
    {
        var list = FsLuaApi.SystemDirectoriesFor(FsLuaApi.HostOs.Windows, WindowsFolder, WindowsPath);
        Assert.NotNull(FsLuaApi.SystemDirectoryOf(path, list, FsLuaApi.HostOs.Windows));
    }

    [Theory]
    [InlineData(@"C:\recipes\a.txt")]        // C:\ on PATH does not close the whole drive
    [InlineData(@"D:\data\x")]
    [InlineData(@"C:\ProgramDataX\x")]
    [InlineData(@"relative\bin\x")]
    public void WindowsOrdinaryPaths_StayOpen_AndAVolumeRootOnPathIsIgnored(string path)
    {
        var list = FsLuaApi.SystemDirectoriesFor(FsLuaApi.HostOs.Windows, WindowsFolder, WindowsPath);
        Assert.Null(FsLuaApi.SystemDirectoryOf(path, list, FsLuaApi.HostOs.Windows));
        Assert.DoesNotContain(list, d => d.Contains('%', StringComparison.Ordinal) || d.Contains("..", StringComparison.Ordinal));
    }
}
