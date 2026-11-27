namespace Heimdall.Agent.Daemon.Infrastructure;

using System;
using System.Collections.Generic;
using System.Net.Http;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Security;

/// <summary>
/// How the agent authenticates its HTTP calls to the backend (crash telemetry, recipe events): with a usable MQTT device
/// certificate it signs each request with the device key (<see cref="DeviceRequestSignature"/>) and sends no shared key;
/// without one it sends the shared agent key (<see cref="AgentCredentials.HttpHeaderName"/>) as before. The backend must
/// know the signature (same release or newer) before agents with certificates are updated.
/// </summary>
public sealed class AgentRequestCredentials
{
    private readonly MqttDeviceCertificateStore? _store;
    private readonly IConfigurationService _config;
    private readonly TimeProvider _clock;

    /// <param name="store">The device certificate; null: always the shared key.</param>
    /// <param name="config">Where the pushed certificate (<c>MqttClientCertificatePem</c>) is.</param>
    /// <param name="clock">Time for the signature's timestamp.</param>
    public AgentRequestCredentials(MqttDeviceCertificateStore? store, IConfigurationService config, TimeProvider? clock = null)
    {
        _store = store;
        _config = config;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// What the next call authenticates with, for remembering a refusal: <c>cert:{thumbprint}</c> when it will be signed,
    /// otherwise the shared key itself (callers hash it).
    /// </summary>
    public string CurrentCredential()
    {
        using var certificate = _store?.TryLoad(_config.Config.MqttClientCertificatePem, DateTime.Now, out _);
        return certificate != null ? "cert:" + certificate.Thumbprint : AgentKey.Current();
    }

    /// <summary>
    /// The authentication headers of a request to <paramref name="requestUri"/> with <paramref name="body"/> (the exact bytes
    /// sent): the device signature when the agent has a usable certificate, else the shared agent key.
    /// </summary>
    public IReadOnlyDictionary<string, string> HeadersFor(HttpMethod method, Uri requestUri, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(requestUri);
        using var certificate = _store?.TryLoad(_config.Config.MqttClientCertificatePem, DateTime.Now, out _);
        if (certificate != null && requestUri.IsAbsoluteUri)
        {
            return DeviceRequestSignature.Sign(certificate, method.Method, requestUri, body, _clock.GetUtcNow());
        }
        return new Dictionary<string, string> { [AgentCredentials.HttpHeaderName] = AgentKey.Current() };
    }

    /// <summary>Whether <paramref name="headers"/> (from <see cref="HeadersFor"/>) carry a device signature.</summary>
    public static bool IsSigned(IReadOnlyDictionary<string, string> headers) => headers.ContainsKey(DeviceRequestSignature.SignatureHeader);
}
