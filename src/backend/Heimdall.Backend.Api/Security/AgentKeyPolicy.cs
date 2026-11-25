namespace Heimdall.Backend.Api.Security;

using System.Security.Cryptography;
using System.Text;
using Heimdall.Contracts.Security;

/// <summary>Outcome of checking an agent's key against <c>HEIMDALL_AGENT_KEY</c>.</summary>
public enum AgentKeyDecision
{
    /// <summary>The agent presented the configured key.</summary>
    Accepted,
    /// <summary>Development / Test: no key configured, or the agent sent none or the well-known dev key.</summary>
    AcceptedDevelopmentBypass,
    /// <summary>Wrong or missing key.</summary>
    RejectedBadCredentials,
    /// <summary>No key configured outside Development / Test: every agent is refused (fail closed).</summary>
    RejectedNoKeyConfigured
}

/// <summary>
/// The one policy for agent authentication: the embedded MQTT broker's connection check, MQTT
/// ingestion and the agent HTTP endpoints (crash telemetry, recipe events). Outside Development /
/// Test an agent must present <c>HEIMDALL_AGENT_KEY</c>; without a configured key nobody gets in.
/// </summary>
public static class AgentKeyPolicy
{
    /// <summary>Decides whether an agent's key is accepted.</summary>
    /// <param name="configuredKey">Value of <c>HEIMDALL_AGENT_KEY</c> (null or empty when unset).</param>
    /// <param name="presentedKey">The key the agent sent (MQTT password or HTTP header).</param>
    /// <param name="isDevelopmentOrTest">Whether the backend runs in Development or Test.</param>
    public static AgentKeyDecision Decide(string? configuredKey, string? presentedKey, bool isDevelopmentOrTest)
    {
        if (string.IsNullOrEmpty(configuredKey))
        {
            return isDevelopmentOrTest ? AgentKeyDecision.AcceptedDevelopmentBypass : AgentKeyDecision.RejectedNoKeyConfigured;
        }

        if (!string.IsNullOrEmpty(presentedKey) && FixedTimeEquals(configuredKey, presentedKey))
        {
            return AgentKeyDecision.Accepted;
        }

        if (isDevelopmentOrTest && (string.IsNullOrEmpty(presentedKey) || presentedKey == AgentCredentials.DevelopmentKey))
        {
            return AgentKeyDecision.AcceptedDevelopmentBypass;
        }

        return AgentKeyDecision.RejectedBadCredentials;
    }

    /// <summary>True when <see cref="Decide"/> lets the agent in.</summary>
    public static bool IsAccepted(string? configuredKey, string? presentedKey, bool isDevelopmentOrTest)
        => Decide(configuredKey, presentedKey, isDevelopmentOrTest) is AgentKeyDecision.Accepted or AgentKeyDecision.AcceptedDevelopmentBypass;

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
