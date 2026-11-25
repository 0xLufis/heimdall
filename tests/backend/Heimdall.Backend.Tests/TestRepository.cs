namespace Heimdall.Backend.Tests;

using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

/// <summary>
/// The repository's root directory, for tests that read its files (fixtures, scripts, sources). Found from this source
/// file's path (<see cref="CallerFilePathAttribute"/>, fixed at compile time) like the tests' own <c>RepoRoot</c> helpers,
/// not from the test output directory: a build with an artifacts path outside the repository has no repository above its
/// output, and tests that searched upwards from <c>AppContext.BaseDirectory</c> failed for that reason only.
/// </summary>
internal static class TestRepository
{
    public static string Root { get; } = Locate();

    /// <summary>A path below <see cref="Root"/>.</summary>
    public static string PathOf(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    private static string Locate([CallerFilePath] string thisFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile)!);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Heimdall.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException($"Repository root (Heimdall.sln) not found above {thisFile}.");
    }
}
