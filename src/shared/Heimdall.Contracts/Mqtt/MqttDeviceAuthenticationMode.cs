namespace Heimdall.Contracts.Mqtt;

/// <summary>How the embedded MQTT broker authenticates edge agents (<see cref="MqttOptions.DeviceAuthentication"/>).</summary>
public enum MqttDeviceAuthenticationMode
{
    /// <summary>
    /// Migration mode (default): a device certificate on the TLS listener, or the shared agent key with the user name
    /// <c>heimdall_agent:{machineIdentifier}</c> on the plain listener. Every shared-key connection is logged as a
    /// warning; a device that has once connected with a valid certificate is pinned and refused with the shared key.
    /// </summary>
    CertificateOrSharedKey = 0,

    /// <summary>
    /// Only device certificates on the TLS listener. The plain listener admits only the backend's own in-process
    /// ingestion client. Switch to it once every agent of the fleet connects with its certificate.
    /// </summary>
    CertificateOnly = 1
}
