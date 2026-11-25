namespace Heimdall.Agent.Daemon.Infrastructure.Security;

using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;

/// <summary>
/// Files holding key material: readable only by the service account (mode 0600 on Linux; on Windows
/// an explicit ACL for SYSTEM, Administrators and the service account with inheritance from
/// <c>%ProgramData%</c> removed, applied before the content is written).
/// </summary>
public static class RestrictedFile
{
    /// <summary>Atomically writes <paramref name="content"/> to a file only the service account and administrators can read.</summary>
    public static void Write(string path, byte[] content)
    {
        if (OperatingSystem.IsWindows())
        {
            WriteWindows(path, content);
            return;
        }
        AtomicFile.Write(path, content, keepPreviousAsBackup: false, ownerOnly: true);
    }

    /// <summary>Tightens the permissions of an existing file; leaves them as they are when that is not allowed.</summary>
    public static void Restrict(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                new FileInfo(path).SetAccessControl(CreateAdministratorsOnlySecurity());
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not the owner (e.g. a file provisioned by an administrator).
        }
    }

    /// <summary>
    /// Creates the file with its restricted ACL from the start (a temp file in the same directory,
    /// then a rename, which keeps the explicit ACL), so it is never readable by Users in between.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void WriteWindows(string path, byte[] content)
    {
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        string tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileInfo(tempPath).Create(
                FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData, FileShare.None, 4096,
                FileOptions.WriteThrough, CreateAdministratorsOnlySecurity()))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            AtomicFile.TryDelete(tempPath);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity CreateAdministratorsOnlySecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        var serviceAccount = WindowsIdentity.GetCurrent().User;
        if (serviceAccount != null)
        {
            security.AddAccessRule(new FileSystemAccessRule(serviceAccount, FileSystemRights.FullControl, AccessControlType.Allow));
        }
        return security;
    }
}
