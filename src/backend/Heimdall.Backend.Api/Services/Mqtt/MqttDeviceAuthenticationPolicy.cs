namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Mqtt;
using MQTTnet.Protocol;

/// <summary>The embedded broker's listener a connection arrived on.</summary>
public enum MqttListenerKind
{
    /// <summary>Plain TCP (<see cref="MqttOptions.EmbeddedBrokerPort"/>, 1883): the shared agent key, the backend's own client.</summary>
    Plain,

    /// <summary>TLS with a required client certificate (<see cref="MqttOptions.TlsPort"/>, 8883): device certificates.</summary>
    Tls
}

/// <summary>How an agent session proved its device identity.</summary>
public enum MqttDeviceCredential
{
    /// <summary>A device certificate of the Heimdall CA (TLS listener).</summary>
    Certificate,

    /// <summary>The fleet-wide shared agent key plus a user name naming the device (plain listener, migration mode only).</summary>
    SharedKey
}

/// <summary>Outcome of the server-side check of a client certificate (<see cref="IMqttDeviceAuthenticator.CheckCertificateAsync"/>).</summary>
/// <param name="Valid">Trusted, registered, not revoked, bound to its device and organisation.</param>
/// <param name="MachineIdentifier">The device the certificate binds (also set for some refusals, for the log).</param>
/// <param name="Reason">Why it is refused; null when valid.</param>
public sealed record MqttDeviceCertificateCheck(bool Valid, string? MachineIdentifier, string? Reason)
{
    public static MqttDeviceCertificateCheck Accepted(string machineIdentifier) => new(true, machineIdentifier, null);
    public static MqttDeviceCertificateCheck Refused(string reason, string? machineIdentifier = null) => new(false, machineIdentifier, reason);
}

/// <summary>What the broker knows about an agent connection when it decides (everything but the backend's own client).</summary>
/// <param name="Mode">The configured <see cref="MqttOptions.DeviceAuthentication"/>.</param>
/// <param name="Listener">Where the connection arrived.</param>
/// <param name="UserName">The CONNECT user name (may be null).</param>
/// <param name="SharedKey">The password checked against the shared agent key (plain listener only).</param>
/// <param name="Certificate">The checked client certificate; null when none was presented.</param>
/// <param name="DevicePinned">Whether the device the user name names has once connected with a certificate.</param>
/// <param name="RequireAgentIdentity"><see cref="MqttOptions.RequireAgentIdentity"/>: false admits legacy user names.</param>
public sealed record MqttDeviceAuthenticationRequest(
    MqttDeviceAuthenticationMode Mode,
    MqttListenerKind Listener,
    string? UserName,
    AgentKeyDecision SharedKey,
    MqttDeviceCertificateCheck? Certificate,
    bool DevicePinned,
    bool RequireAgentIdentity = true);

/// <summary>The broker's answer to an agent CONNECT.</summary>
/// <param name="Admitted">Whether the connection is accepted.</param>
/// <param name="Identity">The session identity the topic ACL enforces (null when refused).</param>
/// <param name="Credential">How the device proved itself (null when refused or for a legacy session).</param>
/// <param name="ReasonCode">The CONNACK reason.</param>
/// <param name="Reason">Why it is refused, or a warning to log for an admitted shared-key session.</param>
public sealed record MqttDeviceAuthenticationDecision(
    bool Admitted,
    MqttClientIdentity? Identity,
    MqttDeviceCredential? Credential,
    MqttConnectReasonCode ReasonCode,
    string? Reason)
{
    public static MqttDeviceAuthenticationDecision Refuse(MqttConnectReasonCode code, string reason) => new(false, null, null, code, reason);
}

/// <summary>
/// Which agent connections the embedded broker admits and as which device (security review r10 C-1). Pure: the broker
/// gathers the facts (listener, user name, shared-key result, certificate check, pin) and applies the decision.
/// <list type="bullet">
/// <item>TLS listener: the device is the one the certificate names. The user name may be empty, the legacy
/// <c>heimdall_agent</c> or <c>heimdall_agent:{that device}</c>; a user name naming another device, or any other user
/// name, is refused. The password is not used.</item>
/// <item>Plain listener, <see cref="MqttDeviceAuthenticationMode.CertificateOrSharedKey"/>: the shared key and a user name
/// naming the device, as before, unless that device is pinned to its certificate. Legacy user names only with
/// <see cref="MqttOptions.RequireAgentIdentity"/> off.</item>
/// <item>Plain listener, <see cref="MqttDeviceAuthenticationMode.CertificateOnly"/>: no agent.</item>
/// </list>
/// </summary>
public static class MqttDeviceAuthenticationPolicy
{
    public static MqttDeviceAuthenticationDecision Decide(MqttDeviceAuthenticationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Listener == MqttListenerKind.Tls ? DecideTls(request) : DecidePlain(request);
    }

    private static MqttDeviceAuthenticationDecision DecideTls(MqttDeviceAuthenticationRequest request)
    {
        if (request.Certificate is not { } certificate)
            return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.NotAuthorized, "no client certificate on the TLS listener");
        if (!certificate.Valid || string.IsNullOrEmpty(certificate.MachineIdentifier))
            return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.NotAuthorized, $"device certificate refused: {certificate.Reason ?? "no device identity"}");

        var identity = MqttClientIdentity.ForAgent(certificate.MachineIdentifier);
        var user = request.UserName;
        bool userFits = string.IsNullOrEmpty(user)
            || string.Equals(user, MqttUserNames.LegacyAgentUserName, StringComparison.Ordinal)
            || (MqttUserNames.TryParseAgentUserName(user, out var named)
                && string.Equals(MqttTopics.SanitizeIdentifier(named), identity.MachineTopicId, StringComparison.Ordinal));
        if (!userFits)
            return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.BadUserNameOrPassword,
                $"the user name does not name the device of the certificate ('{certificate.MachineIdentifier}')");

        return new MqttDeviceAuthenticationDecision(true, identity, MqttDeviceCredential.Certificate, MqttConnectReasonCode.Success, null);
    }

    private static MqttDeviceAuthenticationDecision DecidePlain(MqttDeviceAuthenticationRequest request)
    {
        if (request.Mode == MqttDeviceAuthenticationMode.CertificateOnly)
            return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.NotAuthorized,
                "agents connect only with a device certificate on the TLS listener (MQTT_DEVICE_AUTHENTICATION=CertificateOnly)");

        switch (request.SharedKey)
        {
            case AgentKeyDecision.Accepted:
            case AgentKeyDecision.AcceptedDevelopmentBypass:
                break;
            case AgentKeyDecision.RejectedNoKeyConfigured:
                return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.NotAuthorized, "HEIMDALL_AGENT_KEY is not configured");
            default:
                return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.BadUserNameOrPassword, "wrong agent key");
        }

        if (MqttUserNames.TryParseAgentUserName(request.UserName, out var machineIdentifier))
        {
            if (request.DevicePinned)
                return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.NotAuthorized,
                    $"device '{machineIdentifier}' has connected with its device certificate before; the shared agent key no longer admits it");
            return new MqttDeviceAuthenticationDecision(true, MqttClientIdentity.ForAgent(machineIdentifier), MqttDeviceCredential.SharedKey,
                MqttConnectReasonCode.Success,
                $"device '{machineIdentifier}' connected with the shared agent key, which proves no device identity; give it a device certificate");
        }

        if (!request.RequireAgentIdentity)
            return new MqttDeviceAuthenticationDecision(true, MqttClientIdentity.Legacy, null, MqttConnectReasonCode.Success,
                "agent without a device binding (legacy user name)");

        return MqttDeviceAuthenticationDecision.Refuse(MqttConnectReasonCode.NotAuthorized,
            $"the user name must be '{MqttUserNames.AgentUserNamePrefix}<machineIdentifier>' (agent older than the topic ACL: upgrade it, or set MQTT_REQUIRE_AGENT_IDENTITY=false for the upgrade window)");
    }
}
