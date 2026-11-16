namespace App.Shared.Entities;

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Trigger category for a plant-level Lua script. Serialized by name so the frontend contract
/// (<c>app/types/lua.ts</c>) stays string-based.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LuaScriptTriggerType>))]
public enum LuaScriptTriggerType
{
    Manual = 0,
    TelemetryChange = 1,
    MachineStateChange = 2,
    SlaPreventiveCheck = 3,
    UiExtension = 4,
    Scheduled = 5
}

/// <summary>
/// Persisted plant-specific Lua automation script executed by the sandboxed Lua engine (App.Shared.Lua).
/// </summary>
[Table("lua_scripts", Schema = "backend")]
[Index(nameof(TriggerType), nameof(IsActive))]
[Index(nameof(OrganizationId))]
public class LuaScriptRecord
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Owning organisation. Null = a global (platform-owned) script: tenants see it read-only and only
    /// platform administrators change it. Trigger runs execute a script in its owner's scope.
    /// </summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>Human-readable name of the script / automation rule.</summary>
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Description of the business purpose or plant workflow automated by this script.</summary>
    [MaxLength(2000)]
    public string Description { get; set; } = string.Empty;

    /// <summary>Trigger type for automated execution.</summary>
    public LuaScriptTriggerType TriggerType { get; set; } = LuaScriptTriggerType.Manual;

    /// <summary>Raw Lua source code.</summary>
    [Required]
    public string Code { get; set; } = string.Empty;

    /// <summary>Whether this script is active and eligible for event hooks.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Author or user who created this script.</summary>
    [MaxLength(255)]
    public string? CreatedBy { get; set; }

    /// <summary>Timestamp when the script was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Timestamp when the script was last updated.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Timestamp of the last execution.</summary>
    public DateTimeOffset? LastExecutedAt { get; set; }

    /// <summary>Flag indicating if last execution succeeded.</summary>
    public bool? LastExecutionSuccess { get; set; }

    /// <summary>Last error message, if failed.</summary>
    [MaxLength(4000)]
    public string? LastExecutionError { get; set; }

    /// <summary>Custom metadata (e.g., target machines, metric patterns). Persisted as JSON in <see cref="MetadataJson"/>.</summary>
    [NotMapped]
    public Dictionary<string, string> Metadata
    {
        get => string.IsNullOrEmpty(MetadataJson)
            ? new Dictionary<string, string>()
            : JsonSerializer.Deserialize<Dictionary<string, string>>(MetadataJson) ?? new Dictionary<string, string>();
        set => MetadataJson = value == null || value.Count == 0 ? null : JsonSerializer.Serialize(value);
    }

    /// <summary>Storage column backing <see cref="Metadata"/>.</summary>
    [JsonIgnore]
    public string? MetadataJson { get; set; }

    /// <summary>
    /// The user the script runs as: its last editor (<c>auth.user.id</c>). Every real run (trigger, schedule,
    /// manual) executes with that user's current rights and organisation scope, checked again at run time
    /// (<c>LuaRunAccess</c>). Null for scripts saved before run-as identities existed: they keep the restricted
    /// behaviour (machine-group writes on platform-managed groups only) until saved again. Server-owned.
    /// </summary>
    [MaxLength(128)]
    public string? RunAsUserId { get; set; }

    /// <summary>Display name of <see cref="RunAsUserId"/> when the script was saved (the run resolves the user itself).</summary>
    [MaxLength(255)]
    public string? RunAsUserName { get; set; }

    /// <summary>
    /// The script runs as the built-in system user (<see cref="LuaSystemUser"/>): a premade script nobody has saved
    /// since it was seeded. Derived from <see cref="RunAsUserId"/>; not stored and not read from request bodies.
    /// </summary>
    [NotMapped]
    public bool RunAsIsSystem => LuaSystemUser.Is(RunAsUserId);
}

/// <summary>
/// The built-in identity premade (seeded) scripts run as until a person saves them. It is not an account: there is
/// no <c>auth.user</c> row, so it cannot sign in, is in no user list and cannot be picked as anyone's run-as user;
/// the server only ever assigns it to scripts recognised as premade (<see cref="IsPremade"/>) that have no run-as
/// user. Its rights are fixed in code (<c>LuaAccessRules.SystemIdentity</c>).
/// </summary>
public static class LuaSystemUser
{
    /// <summary>Stable id stored in <c>lua_scripts.run_as_user_id</c>. The colon keeps it apart from account ids.</summary>
    public const string Id = "system:lua";

    public const string DisplayName = "System";

    /// <summary>
    /// <c>created_by</c> values only seeders write: the demo dataset (<c>scripts/seed_demo_data.py</c>) and the
    /// bundled example scripts. The API sets <c>created_by</c> to the caller's name and the run-as user to the
    /// caller, so a script created through it does not match with an empty run-as user unless its author had no
    /// account; a seeded script edited by such a caller is told apart by <see cref="IsAsSeeded"/>.
    /// </summary>
    public static readonly string[] PremadeCreatedBy = { "demo-seed", SeedMarker };

    /// <summary><c>created_by</c> of the scripts bundled with the product.</summary>
    public const string SeedMarker = "system-seed";

    public static bool Is(string? userId) => string.Equals(userId, Id, StringComparison.Ordinal);

    /// <summary>A seeded script: its <c>created_by</c> is a seeder's marker.</summary>
    public static bool IsPremade(LuaScriptRecord script) =>
        script.CreatedBy != null && PremadeCreatedBy.Contains(script.CreatedBy, StringComparer.Ordinal);

    /// <summary>
    /// The script is as it was seeded: never saved through the API, which moves <c>updated_at</c> (seeders write
    /// <c>created_at</c> and <c>updated_at</c> alike). A premade script somebody rewrote is not the shipped script.
    /// </summary>
    public static bool IsAsSeeded(LuaScriptRecord script) => script.UpdatedAt == script.CreatedAt;

    /// <summary>
    /// Makes a premade script that is still as seeded and has no run-as user run as the system user; false when it
    /// is not eligible.
    /// </summary>
    public static bool TryAssign(LuaScriptRecord script)
    {
        if (!string.IsNullOrEmpty(script.RunAsUserId) || !IsPremade(script) || !IsAsSeeded(script)) return false;
        script.RunAsUserId = Id;
        script.RunAsUserName = DisplayName;
        return true;
    }
}
