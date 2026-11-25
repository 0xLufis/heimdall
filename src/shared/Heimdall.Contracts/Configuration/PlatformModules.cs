namespace Heimdall.Contracts.Configuration;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The platform modules (docs/MODULE_ARCHITECTURE.md). <see cref="Core"/> is always on; the add-on modules can be
/// switched off per installation (<see cref="PlatformModuleFlags"/>).
/// </summary>
public enum PlatformModuleId
{
    /// <summary>The core platform: machines, controllers, organisations, users, auth, maps. Never disabled.</summary>
    Core = 0,

    /// <summary>Maintenance ticketing: tickets, templates, delegations, technicians, the task board, escalations.</summary>
    Ticketing = 1,

    /// <summary>Spare parts and inventory: the inventory registry, components, the parts catalogue.</summary>
    Inventory = 2,

    /// <summary>Industrial telemetry: analytics (trends, KPIs), diagnostic snapshots, telemetry exports.</summary>
    Telemetry = 3,
}

/// <summary>
/// Which add-on modules are enabled on this installation, resolved from the same environment variables, with the
/// same precedence and the same edge cases, as the web app's BFF (<c>src/frontend/web/app/utils/moduleFlags.ts</c>,
/// <c>resolveModuleFlagsFromEnv</c>), so the backend and the BFF cannot disagree on a deployment that gives both
/// processes the same variables:
/// <list type="number">
/// <item>a preset (<see cref="PresetVariables"/>, first non-empty);</item>
/// <item>an inclusion list (<see cref="EnabledListVariables"/>, first non-empty): unlisted modules are off;</item>
/// <item>an exclusion list (<see cref="DisabledListVariables"/>, first non-empty);</item>
/// <item>a per-module switch (<see cref="SwitchVariables"/>, the first variable that is set at all, even empty),
/// which wins over everything above.</item>
/// </list>
/// Every module is on when nothing is set. <c>PlatformModuleGateTests</c> compares these names and values with
/// the TypeScript source.
/// </summary>
public sealed class PlatformModuleFlags
{
    /// <summary>Preset variables, first non-empty one wins (TS <c>||</c>).</summary>
    public static readonly IReadOnlyList<string> PresetVariables = new[] { "HEIMDALL_MODULE_PRESET", "HEIMDALL_PRESET" };

    /// <summary>Inclusion list variables, first non-empty one wins.</summary>
    public static readonly IReadOnlyList<string> EnabledListVariables = new[] { "HEIMDALL_MODULES", "HEIMDALL_ENABLED_MODULES" };

    /// <summary>Exclusion list variables, first non-empty one wins.</summary>
    public static readonly IReadOnlyList<string> DisabledListVariables = new[] { "HEIMDALL_DISABLED_MODULES", "HEIMDALL_DISABLE_MODULES" };

    /// <summary>
    /// Per-module switches in precedence order. The first variable that is set (even to an empty string, TS
    /// <c>??</c>) decides; a value that is not a recognised switch word leaves the module as the earlier steps set it.
    /// </summary>
    public static readonly IReadOnlyDictionary<PlatformModuleId, IReadOnlyList<string>> SwitchVariables =
        new Dictionary<PlatformModuleId, IReadOnlyList<string>>
        {
            [PlatformModuleId.Ticketing] = new[] { "HEIMDALL_MODULE_TICKETING", "HEIMDALL_ENABLE_TICKETING", "ENABLE_TICKETING", "NUXT_PUBLIC_ENABLE_TICKETING" },
            [PlatformModuleId.Inventory] = new[] { "HEIMDALL_MODULE_INVENTORY", "HEIMDALL_ENABLE_INVENTORY", "ENABLE_INVENTORY", "NUXT_PUBLIC_ENABLE_INVENTORY" },
            [PlatformModuleId.Telemetry] = new[] { "HEIMDALL_MODULE_TELEMETRY", "HEIMDALL_ENABLE_TELEMETRY", "ENABLE_TELEMETRY", "NUXT_PUBLIC_ENABLE_TELEMETRY" },
        };

    /// <summary>Names a module may be given in the inclusion and exclusion lists (lower case).</summary>
    public static readonly IReadOnlyDictionary<PlatformModuleId, IReadOnlyList<string>> ListAliases =
        new Dictionary<PlatformModuleId, IReadOnlyList<string>>
        {
            [PlatformModuleId.Ticketing] = new[] { "ticketing", "tickets", "maintenance-ticketing" },
            [PlatformModuleId.Inventory] = new[] { "inventory", "parts", "inventory-assets" },
            [PlatformModuleId.Telemetry] = new[] { "telemetry", "industrial-telemetry" },
        };

    /// <summary>The presets (lower case) and the add-on modules each enables; the others are off.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<PlatformModuleId>> Presets =
        new Dictionary<string, IReadOnlyList<PlatformModuleId>>(StringComparer.Ordinal)
        {
            ["all"] = AddOns,
            ["full"] = AddOns,
            ["monolith"] = AddOns,
            ["telemetry-ticketing"] = new[] { PlatformModuleId.Ticketing, PlatformModuleId.Telemetry },
            ["ticketing-only"] = new[] { PlatformModuleId.Ticketing },
            ["dispatch"] = new[] { PlatformModuleId.Ticketing },
            ["telemetry-only"] = new[] { PlatformModuleId.Telemetry },
            ["edge"] = new[] { PlatformModuleId.Telemetry },
            ["core-only"] = Array.Empty<PlatformModuleId>(),
            ["lean"] = Array.Empty<PlatformModuleId>(),
            ["minimal"] = Array.Empty<PlatformModuleId>(),
        };

    /// <summary>Switch words, as the BFF's <c>parseEnvBoolean</c> reads them (trimmed, case-insensitive).</summary>
    public static readonly IReadOnlyList<string> TrueWords = new[] { "true", "1", "yes", "on", "enabled" };

    /// <inheritdoc cref="TrueWords"/>
    public static readonly IReadOnlyList<string> FalseWords = new[] { "false", "0", "no", "off", "disabled" };

    private static PlatformModuleId[] AddOns => new[] { PlatformModuleId.Ticketing, PlatformModuleId.Inventory, PlatformModuleId.Telemetry };

    private readonly HashSet<PlatformModuleId> _enabled;

    private PlatformModuleFlags(IEnumerable<PlatformModuleId> enabled, IReadOnlyList<string>? unrecognised = null)
    {
        _enabled = new HashSet<PlatformModuleId>(enabled) { PlatformModuleId.Core };
        Unrecognised = unrecognised ?? Array.Empty<string>();
    }

    /// <summary>
    /// Settings that were ignored because their value is not a known preset, module name or switch word
    /// (<c>VARIABLE=value</c>), for a start-up warning. Ignored like the BFF ignores them, so a typo leaves the module
    /// as the other settings decide (usually on).
    /// </summary>
    public IReadOnlyList<string> Unrecognised { get; }

    /// <summary>Every module on (the default installation).</summary>
    public static PlatformModuleFlags AllEnabled { get; } = new(AddOns);

    /// <summary>Exactly these add-on modules on (tests, and the result of <see cref="FromProvider"/>).</summary>
    public static PlatformModuleFlags Only(params PlatformModuleId[] enabled) => new(enabled);

    /// <summary>True for <see cref="PlatformModuleId.Core"/> and every enabled add-on module.</summary>
    public bool IsEnabled(PlatformModuleId module) => _enabled.Contains(module);

    /// <summary>The enabled modules, core included, in enum order.</summary>
    public IReadOnlyList<PlatformModuleId> Enabled => _enabled.OrderBy(m => m).ToList();

    /// <summary>The module's name in configuration, messages and the API (<c>ticketing</c>, ...).</summary>
    public static string Name(PlatformModuleId module) => module.ToString().ToLowerInvariant();

    /// <summary>
    /// Resolves the enabled modules from <paramref name="valueProvider"/> (an environment variable or configuration
    /// lookup that returns null for an unset name). Never throws: unknown presets, list entries and switch values
    /// are ignored, as in the BFF.
    /// </summary>
    public static PlatformModuleFlags FromProvider(Func<string, string?> valueProvider)
    {
        ArgumentNullException.ThrowIfNull(valueProvider);
        var enabled = new HashSet<PlatformModuleId>(AddOns);
        var unrecognised = new List<string>();
        var knownListNames = new HashSet<string>(ListAliases.Values.SelectMany(a => a).Append(Name(PlatformModuleId.Core)), StringComparer.Ordinal);

        // 1. Preset.
        var preset = FirstNonEmpty(valueProvider, PresetVariables)?.Trim().ToLowerInvariant();
        if (preset != null && Presets.TryGetValue(preset, out var presetModules))
        {
            enabled = new HashSet<PlatformModuleId>(presetModules);
        }
        else if (preset != null)
        {
            unrecognised.Add($"{PresetVariables[0]}={preset}");
        }

        // 2. Inclusion list: replaces the preset's choice. Only blanks: ignored; anything else (even ",", or only
        // "core") names the enabled add-ons, so unlisted ones are off.
        var includedList = FirstNonEmpty(valueProvider, EnabledListVariables);
        if (includedList != null && includedList.Trim().Length > 0)
        {
            var included = ListEntries(includedList);
            unrecognised.AddRange(included.Where(n => !knownListNames.Contains(n)).Select(n => $"{EnabledListVariables[0]} entry {n}"));
            enabled = new HashSet<PlatformModuleId>(ListAliases.Where(a => a.Value.Any(included.Contains)).Select(a => a.Key));
        }

        // 3. Exclusion list.
        var excluded = ListEntries(FirstNonEmpty(valueProvider, DisabledListVariables));
        unrecognised.AddRange(excluded.Where(n => !knownListNames.Contains(n)).Select(n => $"{DisabledListVariables[0]} entry {n}"));
        foreach (var (module, aliases) in ListAliases)
        {
            if (aliases.Any(excluded.Contains)) enabled.Remove(module);
        }

        // 4. Per-module switches, highest precedence.
        foreach (var (module, names) in SwitchVariables)
        {
            var value = names.Select(valueProvider).FirstOrDefault(v => v != null);
            switch (ParseSwitch(value))
            {
                case true: enabled.Add(module); break;
                case false: enabled.Remove(module); break;
                case null when !string.IsNullOrWhiteSpace(value):
                    unrecognised.Add($"{names.First(n => valueProvider(n) != null)}={value!.Trim()}");
                    break;
            }
        }

        return new PlatformModuleFlags(enabled, unrecognised);
    }

    /// <summary>The BFF's <c>parseEnvBoolean</c>: true / false for a switch word, null for anything else.</summary>
    public static bool? ParseSwitch(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var word = value.Trim().ToLowerInvariant();
        if (TrueWords.Contains(word)) return true;
        if (FalseWords.Contains(word)) return false;
        return null;
    }

    private static string? FirstNonEmpty(Func<string, string?> valueProvider, IEnumerable<string> names) =>
        names.Select(valueProvider).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private static HashSet<string> ListEntries(string? list) =>
        string.IsNullOrEmpty(list)
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(
                list.Split(',').Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0),
                StringComparer.Ordinal);
}
