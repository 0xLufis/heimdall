using System;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.Extensions.Logging;

namespace Heimdall.Infrastructure.Security;

/// <summary>
/// The backend's single signing key for everything an agent must verify: queued agent commands
/// (<see cref="QueuedAgentCommand"/>, envelope signature over <see cref="CommandEnvelope"/>) and plugin
/// manifests. RSA-SHA256 with PKCS#1 v1.5 padding, base64 encoded - what the agent's
/// <c>CommandAuthenticator</c> checks against its <c>ServerPublicKey</c>.
/// </summary>
public interface ICommandSigner
{
    /// <summary>True when signing works (a configured key, or a temporary key where that is allowed).</summary>
    bool CanSign { get; }

    /// <summary>True when the key was generated at start-up (Development / Test without a configured key).</summary>
    bool IsTemporaryKey { get; }

    /// <summary>The public key agents configure as <c>ServerPublicKey</c> (PKCS#1 PEM).</summary>
    string PublicKeyPem { get; }

    /// <summary>Signs raw bytes. Throws <see cref="SigningKeyUnavailableException"/> when <see cref="CanSign"/> is false.</summary>
    byte[] SignData(byte[] data);

    /// <summary>Verifies a signature made by <see cref="SignData"/>.</summary>
    bool VerifyData(byte[] data, byte[] signature);

    /// <summary>Base64 signature over the UTF-8 bytes of a command payload (legacy, version 1).</summary>
    string SignPayload(string payload);

    /// <summary>
    /// Whether queued commands also carry the legacy payload-only signature
    /// (<see cref="CommandSigner.LegacySignaturesEnvironmentVariable"/>): the compatibility window for
    /// agents that cannot verify envelope signatures yet. Such a signature can be replayed against those agents.
    /// </summary>
    bool EmitsLegacySignatures { get; }
}
