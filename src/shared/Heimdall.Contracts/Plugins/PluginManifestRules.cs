namespace Heimdall.Contracts.Plugins;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Semantic version (<c>major.minor.patch[-prerelease][+build]</c>, missing parts are 0; a leading <c>v</c>
/// is accepted). Pre-release versions sort before the release; build metadata is ignored.
/// </summary>
public readonly record struct PluginVersion(int Major, int Minor, int Patch, string? PreRelease) : IComparable<PluginVersion>
{
    public static bool TryParse(string? text, out PluginVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        string? pre = null;
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
            if (pre.Length == 0) return false;
        }
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4) return false;
        var numbers = new int[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return false;
            if (i < 3) numbers[i] = n;
        }
        version = new PluginVersion(numbers[0], numbers[1], numbers[2], pre);
        return true;
    }

    public static PluginVersion Parse(string text) =>
        TryParse(text, out var v) ? v : throw new FormatException($"'{text}' is not a version.");

    public int CompareTo(PluginVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        if (PreRelease == null) return other.PreRelease == null ? 0 : 1;
        if (other.PreRelease == null) return -1;
        return string.CompareOrdinal(PreRelease, other.PreRelease);
    }

    public static bool operator <(PluginVersion a, PluginVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(PluginVersion a, PluginVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(PluginVersion a, PluginVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(PluginVersion a, PluginVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => PreRelease == null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";
}

/// <summary>
/// Normalisation and validation of plugin manifests, shared by the backend (upload) and the agent (install).
/// Schema-1 manifests (no <see cref="PluginManifest.ManifestSchemaVersion"/>) stay valid: they are treated
/// as <see cref="PluginKinds.Command"/> plugins with <see cref="PluginCapabilityNames.LegacyDefaults"/>.
/// </summary>
public static class PluginManifestRules
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>Longest health-check interval a service manifest may ask for (one day; 0 = the agent's default).</summary>
    public const int MaxHealthCheckIntervalSeconds = 86_400;

    /// <summary>Most consecutive failed health checks a service manifest may tolerate (0 = the agent's default).</summary>
    public const int MaxUnhealthyThreshold = 1_000;

    private static readonly string[] ConfigTypes = { "string", "integer", "number", "boolean", "array" };

    /// <summary>The schema version a manifest effectively has (absent / 0 = 1).</summary>
    public static int EffectiveSchemaVersion(PluginManifest manifest) => manifest.ManifestSchemaVersion <= 0 ? 1 : manifest.ManifestSchemaVersion;

    /// <summary>The capabilities a manifest effectively has: declared ones, or the legacy defaults for schema 1.</summary>
    public static IReadOnlyList<string> EffectiveCapabilities(PluginManifest manifest) =>
        manifest.Capabilities == null && EffectiveSchemaVersion(manifest) < 2
            ? PluginCapabilityNames.LegacyDefaults
            : (manifest.Capabilities ?? new List<string>()).Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Fills the implied values of an older or partial manifest (kind, schema version, capabilities) without
    /// changing anything the manifest states.
    /// </summary>
    public static PluginManifest Normalize(PluginManifest manifest) => manifest with
    {
        ManifestSchemaVersion = EffectiveSchemaVersion(manifest),
        Kind = PluginKinds.Normalize(manifest.Kind),
        Capabilities = EffectiveCapabilities(manifest).ToList(),
        Confinement = new PluginConfinementOptions { Level = PluginConfinementLevels.Effective(manifest) }
    };

    /// <summary>Structural problems of a manifest (empty = valid). Does not check compatibility with a particular agent.</summary>
    public static List<string> Validate(PluginManifest manifest)
    {
        var problems = new List<string>();
        int schema = EffectiveSchemaVersion(manifest);
        if (schema > CurrentSchemaVersion)
            problems.Add($"Manifest schema version {schema} is newer than this agent understands ({CurrentSchemaVersion}).");
        // The id names the plugin's directories and its systemd unit on the agent (PluginIds).
        if (PluginIds.Problem(manifest.PluginId) is { } idProblem) problems.Add(idProblem);
        if (!PluginVersion.TryParse(manifest.Version, out _)) problems.Add($"Version '{manifest.Version}' is not a semantic version.");

        string kind = PluginKinds.Normalize(manifest.Kind);
        if (kind != PluginKinds.Command && kind != PluginKinds.Service)
            problems.Add($"Kind '{manifest.Kind}' is unknown (Command or Service).");

        foreach (var capability in EffectiveCapabilities(manifest))
        {
            var (name, scope) = PluginCapabilityNames.Parse(capability);
            if (!PluginCapabilityNames.All.Contains(name))
                problems.Add($"Capability '{capability}' is unknown.");
            else if (name == PluginCapabilityNames.Secret && string.IsNullOrWhiteSpace(scope))
                problems.Add("Capability 'secret' needs a secret name (secret:<name>).");
        }

        if (manifest.Confinement != null && PluginConfinementLevels.Normalize(manifest.Confinement.Level) == null)
            problems.Add($"Confinement.Level '{manifest.Confinement.Level}' is unknown ({string.Join(", ", PluginConfinementLevels.All)}).");
        bool lua = PluginRuntimes.IsLua(manifest);
        if (lua) problems.AddRange(LuaProblems(manifest));
        // A Lua plugin's file scopes are checked by the agent's Lua runtime itself, at every level, so they follow the
        // same rule as a confined process plugin's.
        if (lua || PluginConfinementLevels.Effective(manifest) != PluginConfinementLevels.None)
        {
            // A confined process gets its paths from the scopes: they have to be absolute and free of '..'.
            foreach (var capability in EffectiveCapabilities(manifest))
            {
                var (name, scope) = PluginCapabilityNames.Parse(capability);
                if (name is not (PluginCapabilityNames.FileSystemRead or PluginCapabilityNames.FileSystemWrite) || string.IsNullOrWhiteSpace(scope)) continue;
                if (!IsAbsoluteScope(scope) || scope.Replace('\\', '/').Split('/').Any(segment => segment == ".."))
                    problems.Add($"Capability '{capability}' needs an absolute path without '..' to be confined to.");
                else if (!IsExpressibleScope(scope))
                    problems.Add($"Capability '{capability}' names a path with whitespace, ':', quotes, '%', a backslash or control characters, which a confinement cannot pass on as written.");
            }
        }

        if (manifest.MinAgentVersion != null && !PluginVersion.TryParse(manifest.MinAgentVersion, out _))
            problems.Add($"MinAgentVersion '{manifest.MinAgentVersion}' is not a semantic version.");
        if (manifest.MaxAgentVersion != null && !PluginVersion.TryParse(manifest.MaxAgentVersion, out _))
            problems.Add($"MaxAgentVersion '{manifest.MaxAgentVersion}' is not a semantic version.");

        foreach (var dependency in manifest.Dependencies ?? new List<PluginDependency>())
        {
            if (string.IsNullOrWhiteSpace(dependency.PluginId)) problems.Add("A dependency has no PluginId.");
            else if (PluginIds.Problem(dependency.PluginId) is { } dependencyIdProblem) problems.Add("Dependency: " + dependencyIdProblem);
            if (dependency.MinVersion != null && !PluginVersion.TryParse(dependency.MinVersion, out _))
                problems.Add($"Dependency '{dependency.PluginId}' has an invalid MinVersion '{dependency.MinVersion}'.");
        }

        // Review plugins-13: a year-long interval made the health task throw, which ended the plugin's supervision.
        if (manifest.Service is { HealthCheckIntervalSeconds: < 0 or > MaxHealthCheckIntervalSeconds } tooLong)
            problems.Add($"Service.HealthCheckIntervalSeconds {tooLong.HealthCheckIntervalSeconds} is outside 0 (agent default) to {MaxHealthCheckIntervalSeconds}.");
        if (manifest.Service is { UnhealthyThreshold: < 0 or > MaxUnhealthyThreshold } tooMany)
            problems.Add($"Service.UnhealthyThreshold {tooMany.UnhealthyThreshold} is outside 0 (agent default) to {MaxUnhealthyThreshold}.");

        if (manifest.Service?.RestartPolicy is { } policy &&
            !new[] { PluginRestartPolicies.Always, PluginRestartPolicies.OnFailure, PluginRestartPolicies.Never }.Contains(policy, StringComparer.OrdinalIgnoreCase))
            problems.Add($"Service.RestartPolicy '{policy}' is unknown (Always, OnFailure, Never).");

        if (manifest.ConfigurationSchema is { } schemaDef)
        {
            foreach (var (name, property) in schemaDef.Properties)
            {
                if (!ConfigTypes.Contains(property.Type, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"Configuration property '{name}' has unknown type '{property.Type}'.");
            }
            foreach (var required in schemaDef.Required)
            {
                if (!schemaDef.Properties.ContainsKey(required))
                    problems.Add($"Required configuration property '{required}' is not defined.");
            }
        }
        return problems;
    }

    /// <summary>
    /// What is wrong with a Lua plugin's manifest beyond the general rules: the entrypoint must be a relative <c>.lua</c>
    /// file of the package, capabilities without a Lua use are refused, and the budgets must be within their ranges.
    /// </summary>
    private static IEnumerable<string> LuaProblems(PluginManifest manifest)
    {
        string entrypoint = manifest.Entrypoint?.Trim() ?? string.Empty;
        if (!entrypoint.EndsWith(PluginRuntimes.LuaEntrypointExtension, StringComparison.OrdinalIgnoreCase))
            yield return $"A Lua plugin's Entrypoint must be a '{PluginRuntimes.LuaEntrypointExtension}' file of the package (got '{entrypoint}').";
        else if (IsAbsoluteScope(entrypoint) || entrypoint.StartsWith('/') || entrypoint.StartsWith('\\')
                 || entrypoint.Replace('\\', '/').Split('/').Any(segment => segment == ".."))
            yield return $"A Lua plugin's Entrypoint must be a relative path inside the package without '..' (got '{entrypoint}').";

        foreach (var capability in EffectiveCapabilities(manifest))
        {
            var (name, _) = PluginCapabilityNames.Parse(capability);
            if (PluginRuntimes.CapabilitiesWithoutLuaUse.Contains(name))
                yield return $"Capability '{capability}' has no use in a Lua plugin (it runs inside the agent and cannot start processes or show windows).";
        }

        if (manifest.Lua is { } options)
        {
            if (options.TickIntervalMs != 0 && options.TickIntervalMs is < PluginLuaOptions.MinTickIntervalMs or > PluginLuaOptions.MaxTickIntervalMs)
                yield return $"Lua.TickIntervalMs {options.TickIntervalMs} is outside {PluginLuaOptions.MinTickIntervalMs} to {PluginLuaOptions.MaxTickIntervalMs} (0 = the agent default).";
            if (options.CallBudgetMs != 0 && options.CallBudgetMs is < PluginLuaOptions.MinCallBudgetMs or > PluginLuaOptions.MaxCallBudgetMs)
                yield return $"Lua.CallBudgetMs {options.CallBudgetMs} is outside {PluginLuaOptions.MinCallBudgetMs} to {PluginLuaOptions.MaxCallBudgetMs} (0 = the agent default).";
            if (options.MemoryMb is < 0 or > PluginLuaOptions.MaxMemoryMb)
                yield return $"Lua.MemoryMb {options.MemoryMb} is outside 1 to {PluginLuaOptions.MaxMemoryMb} (0 = the agent default).";
        }
    }

    /// <summary>
    /// Whether a scope path can be handed to the OS confinement as written (review plugins-22): systemd splits its path
    /// lists on whitespace (and bind paths on ':') and reads quotes, backslash escapes and '%' specifiers. A Windows
    /// path keeps its drive colon and backslash separators (it is never passed to systemd).
    /// </summary>
    private static bool IsExpressibleScope(string path)
    {
        bool windows = !path.StartsWith('/');
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\'' or '%') return false;
            if (c == ':' && !(windows && i == 1)) return false;
            if (c == '\\' && !windows) return false;
        }
        return true;
    }

    /// <summary>A Unix absolute path (<c>/data</c>), a Windows drive path (<c>C:\\Recipes</c>) or a UNC path.</summary>
    private static bool IsAbsoluteScope(string path) =>
        path.StartsWith('/') || path.StartsWith("\\\\", StringComparison.Ordinal)
        || (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'));

    /// <summary>Why the manifest cannot run on an agent of <paramref name="agentVersion"/> / <paramref name="os"/> (null = compatible).</summary>
    public static string? CheckCompatibility(PluginManifest manifest, PluginVersion agentVersion, string os)
    {
        if (manifest.MinAgentVersion != null && PluginVersion.TryParse(manifest.MinAgentVersion, out var min) && agentVersion < min)
            return $"Requires agent {min} or later (this agent is {agentVersion}).";
        if (manifest.MaxAgentVersion != null && PluginVersion.TryParse(manifest.MaxAgentVersion, out var max) && agentVersion > max)
            return $"Supports agents up to {max} (this agent is {agentVersion}).";
        string target = string.IsNullOrWhiteSpace(manifest.TargetOs) ? "Any" : manifest.TargetOs.Trim();
        if (!string.Equals(target, "Any", StringComparison.OrdinalIgnoreCase) && !string.Equals(target, os, StringComparison.OrdinalIgnoreCase))
            return $"Targets {target} (this agent runs on {os}).";
        return null;
    }

    /// <summary>
    /// Merges <paramref name="values"/> over the schema defaults and validates the result. Unknown properties are
    /// kept only when the manifest has no schema (schema-1 plugins). Returns the effective configuration.
    /// </summary>
    public static JsonObject ResolveConfiguration(PluginConfigurationSchema? schema, JsonObject? values, List<string> problems)
    {
        var result = new JsonObject();
        if (schema == null)
        {
            if (values != null)
                foreach (var (key, value) in values) result[key] = value?.DeepClone();
            return result;
        }

        foreach (var (name, property) in schema.Properties)
        {
            if (property.Default is { } def && def.ValueKind != JsonValueKind.Undefined && def.ValueKind != JsonValueKind.Null)
                result[name] = JsonNode.Parse(def.GetRawText());
        }

        if (values != null)
        {
            foreach (var (key, value) in values)
            {
                var match = schema.Properties.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
                if (match.Value == null)
                {
                    problems.Add($"Configuration property '{key}' is not defined by the plugin.");
                    continue;
                }
                if (value == null) { result.Remove(match.Key); continue; }
                if (!IsValidValue(match.Value, value, out var reason))
                {
                    problems.Add($"Configuration property '{match.Key}': {reason}");
                    continue;
                }
                result[match.Key] = value.DeepClone();
            }
        }

        foreach (var required in schema.Required)
        {
            if (result[required] is null || (result[required] is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s)))
                problems.Add($"Configuration property '{required}' is required.");
        }
        return result;
    }

    /// <summary>A copy of <paramref name="configuration"/> with every secret property replaced by <c>***</c>.</summary>
    public static JsonObject Redact(PluginConfigurationSchema? schema, JsonObject configuration)
    {
        var copy = (JsonObject)configuration.DeepClone();
        foreach (var key in copy.Select(p => p.Key).ToList())
        {
            bool secret = schema?.Properties.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value?.Secret == true
                          || LooksSecret(key);
            if (secret && copy[key] is not null) copy[key] = "***";
        }
        return copy;
    }

    /// <summary>
    /// The number in a JSON node, whether it was parsed from text or created from an int / long / double in code
    /// (<c>JsonValue.TryGetValue&lt;double&gt;</c> fails for the latter).
    /// </summary>
    public static bool TryGetNumber(JsonNode? node, out double number)
    {
        number = 0;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return false;
        return double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static bool LooksSecret(string name)
    {
        string n = name.Replace("_", string.Empty).Replace("-", string.Empty);
        return new[] { "token", "secret", "password", "apikey", "privatekey", "credential" }
            .Any(f => n.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsValidValue(PluginConfigurationProperty property, JsonNode value, out string reason)
    {
        reason = string.Empty;
        string type = property.Type.ToLowerInvariant();
        if (value is not JsonValue && type != "array") { reason = $"expected {type}."; return false; }
        switch (type)
        {
            case "string":
                if (!((JsonValue)value).TryGetValue<string>(out var s)) { reason = "expected a string."; return false; }
                if (property.Enum is { Count: > 0 } allowed && !allowed.Contains(s, StringComparer.OrdinalIgnoreCase))
                {
                    reason = $"'{(property.Secret ? "***" : s)}' is not one of {string.Join(", ", allowed)}.";
                    return false;
                }
                return true;
            case "boolean":
                if (((JsonValue)value).GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) { reason = "expected true or false."; return false; }
                return true;
            case "integer":
            case "number":
                if (!TryGetNumber(value, out double d)) { reason = $"expected {type}."; return false; }
                if (type == "integer" && Math.Abs(d % 1) > double.Epsilon) { reason = "expected an integer."; return false; }
                if (property.Minimum is { } lo && d < lo) { reason = $"must be at least {lo}."; return false; }
                if (property.Maximum is { } hi && d > hi) { reason = $"must be at most {hi}."; return false; }
                return true;
            case "array":
                if (value is not JsonArray array || array.Any(item => item is not JsonValue iv || !iv.TryGetValue<string>(out _)))
                {
                    reason = "expected an array of strings.";
                    return false;
                }
                return true;
            default:
                reason = $"unknown type '{property.Type}'.";
                return false;
        }
    }
}
