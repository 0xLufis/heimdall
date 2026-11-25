using System.Text.Json;

namespace Heimdall.Contracts.Security;

/// <summary>
/// The <c>AdminRoleDelegation</c> system setting (row in <c>system_settings</c>). Both switches are
/// off unless an administrator stored them as <c>true</c>: the claims transformer, the settings
/// endpoint and the effective read all go through <see cref="Parse"/>, so a missing or unreadable
/// row can no longer read as "on" in one place and "off" in another.
/// </summary>
public sealed record AdminRoleDelegationSettings
{
    /// <summary>Key and category of the <c>system_settings</c> row.</summary>
    public const string SettingKey = "AdminRoleDelegation";

    /// <summary>Heimdall administrators additionally receive the IT administrator roles (it_admin, it_site_admin).</summary>
    public bool HeimdallAdminIsPseudoItAdmin { get; init; }

    /// <summary>Engineering administrators may create user accounts.</summary>
    public bool AllowEngineeringAdminUserCreation { get; init; }

    /// <summary>Both switches off: the value of a missing or malformed setting.</summary>
    public static AdminRoleDelegationSettings Disabled { get; } = new();

    /// <summary>Roles that receive the IT administrator roles while <see cref="HeimdallAdminIsPseudoItAdmin"/> is on.</summary>
    public static readonly string[] PseudoItAdminRoles = { HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin };

    /// <summary>Roles that may create users while <see cref="AllowEngineeringAdminUserCreation"/> is on.</summary>
    public static readonly string[] UserCreationDelegateRoles = { HeimdallRoles.EngineeringAdmin };

    /// <summary>
    /// Reads the stored JSON (camelCase or PascalCase property names). Missing properties, non-boolean
    /// values and malformed JSON all read as off (fail closed).
    /// </summary>
    public static AdminRoleDelegationSettings Parse(string? valueJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson)) return Disabled;
        try
        {
            using var document = JsonDocument.Parse(valueJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Disabled;
            return new AdminRoleDelegationSettings
            {
                HeimdallAdminIsPseudoItAdmin = ReadFlag(document.RootElement, nameof(HeimdallAdminIsPseudoItAdmin)),
                AllowEngineeringAdminUserCreation = ReadFlag(document.RootElement, nameof(AllowEngineeringAdminUserCreation))
            };
        }
        catch (JsonException)
        {
            return Disabled;
        }
    }

    /// <summary>Serialized form stored in <c>system_settings.value_json</c> (camelCase, as the UI sends it).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    private static bool ReadFlag(JsonElement root, string propertyName)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.True;
            }
        }
        return false;
    }
}
