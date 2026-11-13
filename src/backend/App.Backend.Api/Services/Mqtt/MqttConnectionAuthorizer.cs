namespace App.Backend.Api.Services.Mqtt;

using System.Security.Cryptography;
using System.Text;

/// <summary>Outcome of checking an MQTT client's credentials against <c>HEIMDALL_AGENT_KEY</c>.</summary>
public enum MqttConnectionDecision
{
    /// <summary>The client presented the configured key.</summary>
    Accepted,
    /// <summary>Development / Test: no key configured, or the client sent none or the well-known dev key.</summary>
    AcceptedDevelopmentBypass,
    /// <summary>Wrong or missing key.</summary>
    RejectedBadCredentials,
    /// <summary>No key configured outside Development / Test: every client is refused (fail closed).</summary>
    RejectedNoKeyConfigured
}

/// <summary>
/// Connection policy of the embedded MQTT broker. Outside Development / Test a client must present
/// <c>HEIMDALL_AGENT_KEY</c> as its password; without a configured key nobody connects.
/// </summary>
public static class MqttConnectionAuthorizer
{
    /// <summary>The key the dev simulator and dev agents send.</summary>
    public const string DevelopmentAgentKey = "heimdall-dev-agent-key";

    /// <summary>Decides whether a client may connect.</summary>
    /// <param name="configuredKey">Value of <c>HEIMDALL_AGENT_KEY</c> (null or empty when unset).</param>
    /// <param name="presentedPassword">The client's MQTT password.</param>
    /// <param name="isDevelopmentOrTest">Whether the backend runs in Development or Test.</param>
    public static MqttConnectionDecision Decide(string? configuredKey, string? presentedPassword, bool isDevelopmentOrTest)
    {
        if (string.IsNullOrEmpty(configuredKey))
        {
            return isDevelopmentOrTest ? MqttConnectionDecision.AcceptedDevelopmentBypass : MqttConnectionDecision.RejectedNoKeyConfigured;
        }

        if (!string.IsNullOrEmpty(presentedPassword) && FixedTimeEquals(configuredKey, presentedPassword))
        {
            return MqttConnectionDecision.Accepted;
        }

        if (isDevelopmentOrTest && (string.IsNullOrEmpty(presentedPassword) || presentedPassword == DevelopmentAgentKey))
        {
            return MqttConnectionDecision.AcceptedDevelopmentBypass;
        }

        return MqttConnectionDecision.RejectedBadCredentials;
    }

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
