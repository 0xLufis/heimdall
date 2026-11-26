namespace Heimdall.Contracts.Configuration;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Secret values that were ever committed to the Heimdall repository (compose defaults, <c>.env.dev</c>,
/// <c>.env.staging</c>, <c>.env.example</c> files). Git history keeps them, so anyone can read them: outside Development
/// and Test the backend refuses to start with one (<c>StartupSecurityPosture.EnsureNoPublishedSecrets</c>), and the BFF
/// keeps the same list for <c>BETTER_AUTH_SECRET</c> (<c>server/utils/authSecret.ts</c>). Add every value that is
/// committed in future too (security review r9 S2).
/// </summary>
public static class PublishedSecrets
{
    /// <summary>Committed values of <c>HEIMDALL_AGENT_KEY</c>.</summary>
    public static readonly IReadOnlyList<string> AgentKeys = new[]
    {
        "heimdall-dev-agent-key",                      // .env.dev, .env.example, docker-compose.yml
        "heimdall-staging-agent-auth-key-secure",      // .env.staging, docker-compose.staging.yml (until r9)
        "heimdall_prod_agent_secret_key_change_me",    // former docker-compose.prod.yml default
        "your_edge_agent_auth_key_here"                // packaging/agent/agent.env.example
    };

    /// <summary>Committed values of <c>HEIMDALL_ENCRYPTION_KEY</c> (and the backend's development fallback).</summary>
    public static readonly IReadOnlyList<string> EncryptionKeys = new[]
    {
        "Heimdall_AES256_GCM_DevSecretKey_32B",             // .env.dev, .env.example, development fallback
        "Heimdall_AES256_GCM_Staging_Key_2026_Secure32B!"   // .env.staging, docker-compose.staging.yml (until r9)
    };

    /// <summary>Whether <paramref name="value"/> is one of <paramref name="published"/> (compared after trimming).</summary>
    public static bool IsPublished(IEnumerable<string> published, string? value)
    {
        ArgumentNullException.ThrowIfNull(published);
        string trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length > 0 && published.Contains(trimmed, StringComparer.Ordinal);
    }
}
