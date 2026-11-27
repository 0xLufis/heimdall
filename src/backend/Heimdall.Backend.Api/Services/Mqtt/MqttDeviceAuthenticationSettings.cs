namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Collections.Generic;
using System.Linq;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Mqtt;
using Microsoft.Extensions.Configuration;

/// <summary>
/// The embedded broker's device-authentication settings after the environment overrides (one place, used by the broker,
/// the device authenticator and the Development port wait): <c>MQTT_DEVICE_AUTHENTICATION</c>, <c>MQTT_TLS_PORT</c>,
/// <c>MQTT_TLS_CERTIFICATE_PATH</c>, <c>MQTT_TLS_CERTIFICATE_PASSWORD</c>, <c>MQTT_TLS_HOSTNAMES</c> over the <c>Mqtt</c>
/// section (<see cref="MqttOptions"/>).
/// </summary>
/// <param name="Mode">How agents authenticate.</param>
/// <param name="TlsPort">Port of the TLS listener; 0 when it is off.</param>
/// <param name="TlsCertificatePath">An operator-provided PKCS#12 server certificate, or null for one from the Heimdall CA.</param>
/// <param name="TlsCertificatePassword">Its password.</param>
/// <param name="TlsHostNames">Host names for the certificate issued from the Heimdall CA.</param>
/// <param name="TlsHostNamesConfigured">False when <see cref="TlsHostNames"/> is the fallback (machine name and localhost).</param>
public sealed record MqttDeviceAuthenticationSettings(
    MqttDeviceAuthenticationMode Mode,
    int TlsPort,
    string? TlsCertificatePath,
    string? TlsCertificatePassword,
    IReadOnlyList<string> TlsHostNames,
    bool TlsHostNamesConfigured)
{
    public const string ModeVariable = "MQTT_DEVICE_AUTHENTICATION";
    public const string TlsPortVariable = "MQTT_TLS_PORT";
    public const string TlsCertificatePathVariable = "MQTT_TLS_CERTIFICATE_PATH";
    public const string TlsCertificatePasswordVariable = "MQTT_TLS_CERTIFICATE_PASSWORD";
    public const string TlsHostNamesVariable = "MQTT_TLS_HOSTNAMES";

    /// <summary>The settings of <paramref name="options"/> with the environment overrides of <paramref name="configuration"/>.</summary>
    /// <exception cref="InvalidOperationException">An unknown <c>MQTT_DEVICE_AUTHENTICATION</c> value (fails the start rather than guessing).</exception>
    public static MqttDeviceAuthenticationSettings Resolve(MqttOptions options, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);

        var mode = options.DeviceAuthentication;
        var modeText = configuration[ModeVariable]?.Trim();
        if (!string.IsNullOrEmpty(modeText))
        {
            if (!Enum.TryParse(modeText, ignoreCase: true, out mode) || !Enum.IsDefined(mode))
                throw new InvalidOperationException($"{ModeVariable} is '{modeText}'; use {nameof(MqttDeviceAuthenticationMode.CertificateOrSharedKey)} or {nameof(MqttDeviceAuthenticationMode.CertificateOnly)}.");
        }

        var tlsPort = options.TlsPort;
        if (int.TryParse(configuration[TlsPortVariable], out var port)) tlsPort = port;
        if (tlsPort is < 0 or > 65535) tlsPort = 0;

        var path = FirstSet(configuration[TlsCertificatePathVariable], options.TlsCertificatePath);
        var password = FirstSet(configuration[TlsCertificatePasswordVariable], options.TlsCertificatePassword);

        var configuredNames = Split(FirstSet(configuration[TlsHostNamesVariable], options.TlsHostNames));
        if (configuredNames.Count == 0) configuredNames = Split(configuration[PkiService.PlatformHostnamesConfigKey]);
        var configured = configuredNames.Count > 0;
        var names = configured ? configuredNames : new List<string> { Environment.MachineName.ToLowerInvariant(), "localhost" };

        return new MqttDeviceAuthenticationSettings(mode, tlsPort, path, password, names.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), configured);
    }

    private static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static List<string> Split(string? value) =>
        (value ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
