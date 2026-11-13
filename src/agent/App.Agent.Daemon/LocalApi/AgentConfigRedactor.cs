namespace App.Agent.Daemon.LocalApi;

using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Produces the view of <see cref="AgentConfig"/> that the local API returns: secret values
/// (<c>ExtensionApiKey</c> and any property, including unknown ones kept from <c>agent.json</c>,
/// whose name looks like a secret) are replaced with <see cref="RedactedValue"/>. Empty secrets stay
/// empty, so a caller can still see whether one is configured.
/// </summary>
public static class AgentConfigRedactor
{
    /// <summary>Placeholder for a configured secret.</summary>
    public const string RedactedValue = "***";

    /// <summary>Name fragments (case-insensitive) that mark a property as secret.</summary>
    private static readonly string[] SecretNameFragments =
    {
        "apikey", "secret", "password", "passphrase", "token", "privatekey", "credential"
    };

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>True when a property of this name holds a secret.</summary>
    public static bool IsSecretName(string propertyName)
    {
        string normalized = propertyName.Replace("_", string.Empty).Replace("-", string.Empty);
        return SecretNameFragments.Any(fragment => normalized.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The configuration as camelCase JSON with secrets replaced.</summary>
    public static JsonObject Redact(AgentConfig config)
    {
        var node = JsonSerializer.SerializeToNode(config, SerializerOptions) as JsonObject ?? new JsonObject();
        RedactObject(node);
        return node;
    }

    private static void RedactObject(JsonObject obj)
    {
        foreach (var name in obj.Select(p => p.Key).ToList())
        {
            var value = obj[name];
            if (IsSecretName(name))
            {
                bool isEmpty = value == null
                    || (value is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrEmpty(s));
                if (!isEmpty) obj[name] = RedactedValue;
                continue;
            }

            if (value is JsonObject child)
            {
                RedactObject(child);
            }
            else if (value is JsonArray array)
            {
                foreach (var item in array.OfType<JsonObject>()) RedactObject(item);
            }
        }
    }
}
