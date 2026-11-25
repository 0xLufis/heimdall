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
/// </summary>
public static class PluginCapabilityPolicy
{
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
