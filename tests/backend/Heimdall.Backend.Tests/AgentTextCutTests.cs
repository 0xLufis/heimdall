using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Heimdall.Agent.Daemon.Lifecycle;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The agent cuts texts it reports (crash and lifecycle messages, PLC driver errors, plugin output, metric units, log
/// excerpts) with <c>StringSanitizer.Truncate</c>: a plain <c>text[..n]</c> keeps half of a surrogate pair when the
/// limit falls inside one, and the backend's Npgsql refuses to store such a string.
/// </summary>
public class AgentTextCutTests
{
    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "agent"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))) return true;
            if (char.IsLowSurrogate(text[i]) && (i == 0 || !char.IsHighSurrogate(text[i - 1]))) return true;
        }
        return false;
    }

    [Fact]
    public void CrashRecord_CutsItsMessage_WithoutSplittingASurrogatePair()
    {
        // The emoji takes code units 999 and 1000: the limit of 1000 falls inside it.
        string message = new string('a', CrashRecorder.MaxMessageLength - 1) + "\U0001F525 boiler overheated";
        var record = CrashRecorder.Build(new InvalidOperationException(message), "test", terminating: false, new AgentSession(), "test");

        Assert.False(HasLoneSurrogate(record.Message));
        Assert.Equal(new string('a', CrashRecorder.MaxMessageLength - 1) + "...", record.Message);
    }

    [Fact]
    public void AgentSources_HaveNoFixedLengthTextCuts()
    {
        // text[..48], text[..MaxMessageLength]: use StringSanitizer.Truncate. Cuts at a found delimiter are fine.
        var cut = new Regex(@"\b\w+\[\.\.(\d+|Max\w+)\]");
        var found = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "agent"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => cut.IsMatch(l.Text))
            .Select(l => $"{Path.GetFileName(l.File)}:{l.Line}: {l.Text.Trim()}")
            .ToList();
        Assert.Empty(found);
    }
}
