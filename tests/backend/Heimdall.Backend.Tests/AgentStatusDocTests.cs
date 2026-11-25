namespace Heimdall.Backend.Tests;

using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// The agent's <c>GET /api/status</c> (local API) was documented nowhere (package Y3, status-doc). Every property the
/// endpoint's response names must appear in its section of docs/api/API_REFERENCE.md, so a new one cannot go undocumented.
/// </summary>
public class AgentStatusDocTests
{
    [Fact]
    public void EveryPropertyOfTheStatusResponse_IsDocumented()
    {
        var source = File.ReadAllText(TestRepository.PathOf("src", "agent", "Heimdall.Agent.Daemon", "LocalApi", "LocalApiEndpoints.cs"));
        int start = source.IndexOf("app.MapGet(\"/api/status\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "GET /api/status not found in LocalApiEndpoints.cs");
        int end = source.IndexOf("app.MapDiagnosticsDumpApi", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var handler = source[start..end];
        // The response is anonymous objects: "name = value" members (one per line, or inline in "new { ... }"), the bare
        // "ads," member, and projections "new { p.PluginId, ... }" (serialized camelCase).
        var locals = new HashSet<string>(StringComparer.Ordinal) { "sysInfo", "localSpooler", "opcServer", "pluginHost" };
        var inline = Regex.Matches(handler, @"new \{ ([^}]*)\}").Select(m => m.Groups[1].Value).ToList();
        var names = Regex.Matches(handler, @"^\s*([a-z]\w*)\s*=\s", RegexOptions.Multiline).Select(m => m.Groups[1].Value)
            .Concat(Regex.Matches(handler, @"^\s*(ads),", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
            .Concat(inline.SelectMany(i => Regex.Matches(i, @"\b([a-z]\w*)\s*=\s").Select(m => m.Groups[1].Value)))
            .Concat(inline.SelectMany(i => Regex.Matches(i, @"(?:\bp\.([A-Z]\w*)\b(?=\s*,|\s*$)|\b([A-Z]\w*)\s*=\s)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value))
                .Select(n => char.ToLowerInvariant(n[0]) + n[1..]))
            .Where(n => !locals.Contains(n))
            .Distinct()
            .ToList();
        Assert.Contains("recipeEvents", names);
        Assert.Contains("setAside", names);
        Assert.Contains("pluginId", names);
        Assert.Contains("ads", names);
        Assert.Contains("origin", names);

        var docs = File.ReadAllText(TestRepository.PathOf("docs", "api", "API_REFERENCE.md"));
        int section = docs.IndexOf("#### `GET /api/status`", StringComparison.Ordinal);
        Assert.True(section >= 0, "API_REFERENCE.md has no GET /api/status section");
        int next = docs.IndexOf("\n#### ", section + 1, StringComparison.Ordinal);
        var doc = docs[section..(next > 0 ? next : docs.Length)];
        var missing = names.Where(n => !doc.Contains($"\"{n}\"", StringComparison.Ordinal) && !doc.Contains($"`{n}`", StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, "Undocumented GET /api/status properties: " + string.Join(", ", missing));
    }
}
