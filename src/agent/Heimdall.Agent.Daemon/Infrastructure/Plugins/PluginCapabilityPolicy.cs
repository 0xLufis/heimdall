namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.Linq;
using Heimdall.Contracts.Plugins;

/// <summary>
/// Matches declared plugin capabilities against grants (the agent's <c>AllowedPluginCapabilities</c> or a
/// plugin's granted set). A grant covers a capability when the names match and the grant has no scope
/// (covers every scope), the scopes are equal, or - for the file-system capabilities - the capability's
/// path lies below the grant's path. <c>*</c> covers everything.
/// <para>
/// A <b>Lua</b> plugin's file scopes are the exception (<see cref="CoversFor"/>): the script runs inside the agent with
/// the agent's rights (root / SYSTEM) and no OS confinement, so <c>fs.read:&lt;dir&gt;</c> / <c>fs.write:&lt;dir&gt;</c> is
/// covered only by a <b>scoped</b> grant of the same name in the agent's policy (<c>fs.write:/var/lib/recipes</c> covers
/// <c>fs.write:/var/lib/recipes/out</c>); neither <c>*</c> nor the unscoped <c>fs.read</c> / <c>fs.write</c> does
/// (security review r8 F1).
/// </para>
/// </summary>
public static class PluginCapabilityPolicy
{
    /// <summary>
    /// Whether <paramref name="grants"/> (the agent's policy) cover <paramref name="capability"/> declared by
    /// <paramref name="manifest"/>: <see cref="Covers"/>, except that a Lua plugin's scoped file capability needs a scoped
    /// grant of the same name.
    /// </summary>
    public static bool CoversFor(PluginManifest manifest, IEnumerable<string> grants, string capability)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!PluginRuntimes.IsLua(manifest)) return Covers(grants, capability);
        var (name, scope) = PluginCapabilityNames.Parse(capability);
        if (!IsFileSystem(name) || string.IsNullOrEmpty(scope)) return Covers(grants, capability);
        return Covers(grants.Where(g => !string.IsNullOrWhiteSpace(g) && g.Trim() != "*" && !string.IsNullOrEmpty(PluginCapabilityNames.Parse(g).Scope)), capability);
    }

    /// <summary>The capabilities <paramref name="manifest"/> declares (effective set) that the policy grants.</summary>
    public static List<string> Granted(PluginManifest manifest, IEnumerable<string> allowed)
    {
        var grants = allowed.ToList();
        return PluginManifestRules.EffectiveCapabilities(manifest).Where(c => CoversFor(manifest, grants, c)).ToList();
    }

    /// <summary>The capabilities <paramref name="manifest"/> declares (effective set) that the policy does not grant.</summary>
    public static List<string> Denied(PluginManifest manifest, IEnumerable<string> allowed)
    {
        var grants = allowed.ToList();
        return PluginManifestRules.EffectiveCapabilities(manifest).Where(c => !CoversFor(manifest, grants, c)).ToList();
    }

    public static bool IsFileSystem(string name) => name == PluginCapabilityNames.FileSystemRead || name == PluginCapabilityNames.FileSystemWrite;

    public static bool Covers(IEnumerable<string> grants, string capability)
    {
        var (name, scope) = PluginCapabilityNames.Parse(capability);
        foreach (var grant in grants)
        {
            if (string.IsNullOrWhiteSpace(grant)) continue;
            if (grant.Trim() == "*") return true;
            var (grantName, grantScope) = PluginCapabilityNames.Parse(grant);
            if (grantName != name) continue;
            if (string.IsNullOrEmpty(grantScope)) return true;
            if (string.IsNullOrEmpty(scope)) continue; // a scoped grant does not cover the unscoped capability
            if (string.Equals(grantScope, scope, StringComparison.OrdinalIgnoreCase)) return true;
            if ((name == PluginCapabilityNames.FileSystemRead || name == PluginCapabilityNames.FileSystemWrite) && IsBelow(scope, grantScope)) return true;
        }
        return false;
    }

    /// <summary>The declared capabilities the policy does not allow (empty = all allowed).</summary>
    public static List<string> Denied(IEnumerable<string> declared, IEnumerable<string> allowed)
    {
        var grants = allowed.ToList();
        return declared.Where(c => !Covers(grants, c)).ToList();
    }

    private static bool IsBelow(string path, string root)
    {
        string p = Normalize(path);
        string r = Normalize(root);
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase);
    }

    // Lexical: '..' segments are refused rather than resolved, so a scope cannot climb out of its grant.
    private static string Normalize(string path)
    {
        string p = path.Replace('\\', '/').TrimEnd('/');
        return p.Split('/').Any(segment => segment == "..") ? "\0invalid" : p;
    }
}
