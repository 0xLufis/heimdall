namespace Heimdall.Backend.Api.Security;

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

/// <summary>How an agent's HTTP call proved its device.</summary>
public enum AgentCredential
{
    /// <summary>A request signature with the device certificate's key (<see cref="DeviceRequestSignature"/>).</summary>
    DeviceCertificate,

    /// <summary>The fleet-wide shared agent key; the device is only claimed.</summary>
    SharedKey,

    /// <summary>Development / Test without a configured key (<see cref="AgentKeyDecision.AcceptedDevelopmentBypass"/>).</summary>
    DevelopmentBypass
}

/// <summary>The outcome of authenticating an agent's HTTP call.</summary>
/// <param name="Admitted">Whether the call may proceed.</param>
/// <param name="MachineIdentifier">The device: from the verified certificate, else as claimed (may be null for a claim-less call).</param>
/// <param name="Credential">How it proved itself; null when refused.</param>
/// <param name="StatusCode">The refusal's status.</param>
/// <param name="Error">The refusal's body.</param>
public sealed record AgentCallerResult(bool Admitted, string? MachineIdentifier, AgentCredential? Credential, int StatusCode, ApiError? Error)
{
    public static AgentCallerResult Admit(string? machineIdentifier, AgentCredential credential) => new(true, machineIdentifier, credential, StatusCodes.Status200OK, null);

    public static AgentCallerResult Refuse(int statusCode, ErrorCode code, string message) => new(false, null, null, statusCode, new ApiError(code, message));

    /// <summary>The answer for a refused call (401 as <see cref="UnauthorizedObjectResult"/>); null when admitted.</summary>
    public IActionResult? Refusal => Admitted ? null
        : StatusCode == StatusCodes.Status401Unauthorized ? new UnauthorizedObjectResult(Error) : new ObjectResult(Error) { StatusCode = StatusCode };
}

/// <summary>Outcome of <see cref="DeviceRequestVerifier.VerifyAsync"/>.</summary>
public sealed record DeviceSignatureVerification(bool Valid, string? MachineIdentifier, string? Thumbprint, string? Reason)
{
    public static DeviceSignatureVerification Refused(string reason, string? thumbprint = null) => new(false, null, thumbprint, reason);
}

/// <summary>
/// Verifies a <see cref="DeviceRequestSignature"/>: all four headers, a timestamp within
/// <see cref="DeviceRequestSignature.MaxClockSkew"/>, the RSA-PSS signature over method, path, timestamp, nonce and body hash
/// with the presented certificate's key, a nonce not seen before (kept twice the skew), and then the certificate itself with
/// the MQTT broker's own check (<see cref="IMqttDeviceAuthenticator.CheckCertificateAsync"/>: Heimdall CA chain, validity,
/// registry, revocation, client PC and organisation). The device is the one the certificate names. Singleton; the nonce
/// cache is in memory, per backend instance.
/// </summary>
public sealed class DeviceRequestVerifier
{
    /// <summary>The largest body a signed request may have (crash reports are at most 256 KiB).</summary>
    public const int MaxSignedBodyBytes = 1024 * 1024;

    private const int MaxNonces = 200_000;
    private readonly IMqttDeviceAuthenticator _devices;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nonces = new(StringComparer.Ordinal);
    private long _lastSweep;

    public DeviceRequestVerifier(IMqttDeviceAuthenticator devices, TimeProvider? clock = null)
    {
        _devices = devices;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Whether the request carries any of the signature headers (then it is judged by the signature alone).</summary>
    public static bool IsSigned(HttpRequest? request) =>
        request != null && DeviceRequestSignature.Headers.Any(h => request.Headers.ContainsKey(h));

    public async Task<DeviceSignatureVerification> VerifyAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? Single(string name) => request.Headers[name] is { Count: 1 } values ? values[0] : null;
        var certificateText = Single(DeviceRequestSignature.CertificateHeader);
        var timestampText = Single(DeviceRequestSignature.TimestampHeader);
        var nonce = Single(DeviceRequestSignature.NonceHeader);
        var signatureText = Single(DeviceRequestSignature.SignatureHeader);
        if (certificateText == null || timestampText == null || nonce == null || signatureText == null)
            return DeviceSignatureVerification.Refused("the device signature needs exactly one each of " + string.Join(", ", DeviceRequestSignature.Headers));

        var now = _clock.GetUtcNow();
        if (!long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
            || Math.Abs(now.ToUnixTimeSeconds() - timestamp) > (long)DeviceRequestSignature.MaxClockSkew.TotalSeconds)
            return DeviceSignatureVerification.Refused($"the timestamp is more than {DeviceRequestSignature.MaxClockSkew.TotalMinutes:0} minutes from the server's clock (check the agent host's time)");
        if (nonce.Length is < 16 or > 64 || !nonce.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return DeviceSignatureVerification.Refused("the nonce must be 16 to 64 base64url characters");

        X509Certificate2 certificate;
        byte[] signature;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certificateText));
            signature = Convert.FromBase64String(signatureText);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return DeviceSignatureVerification.Refused("the certificate or the signature is not valid base64 / DER");
        }

        using (certificate)
        {
            var body = await ReadBodyAsync(request, cancellationToken);
            if (body == null) return DeviceSignatureVerification.Refused($"a signed request's body is at most {MaxSignedBodyBytes} bytes", certificate.Thumbprint);

            var text = DeviceRequestSignature.StringToSign(request.Method, DeviceRequestSignature.CanonicalPath(request.PathBase.Add(request.Path).Value ?? "/", request.QueryString.Value),
                timestamp, nonce, body);
            if (!DeviceRequestSignature.VerifySignature(certificate, text, signature))
                return DeviceSignatureVerification.Refused("the signature does not match the request and the certificate's key", certificate.Thumbprint);

            // Only a correctly signed request uses up its nonce, so nobody can burn another device's nonces.
            if (!RememberNonce(certificate.Thumbprint + ":" + nonce, now))
                return DeviceSignatureVerification.Refused("the nonce was used before (replayed request)", certificate.Thumbprint);

            var check = await _devices.CheckCertificateAsync(certificate, cancellationToken);
            if (!check.Valid || string.IsNullOrEmpty(check.MachineIdentifier))
                return DeviceSignatureVerification.Refused($"device certificate refused: {check.Reason ?? "no device identity"}", certificate.Thumbprint);
            return new DeviceSignatureVerification(true, check.MachineIdentifier, certificate.Thumbprint, null);
        }
    }

    /// <summary>The whole body (buffered, rewound for model binding), or null when it is larger than allowed.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        request.Body.Position = 0;
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            if (buffer.Length > MaxSignedBodyBytes) return null;
        }
        request.Body.Position = 0;
        return buffer.ToArray();
    }

    private bool RememberNonce(string key, DateTimeOffset now)
    {
        var retention = DeviceRequestSignature.MaxClockSkew * 2;
        var sweepDue = now.ToUnixTimeSeconds() - Interlocked.Read(ref _lastSweep) > 60;
        if (sweepDue || _nonces.Count >= MaxNonces)
        {
            Interlocked.Exchange(ref _lastSweep, now.ToUnixTimeSeconds());
            foreach (var (nonce, seen) in _nonces)
            {
                if (now - seen > retention) _nonces.TryRemove(nonce, out _);
            }
        }
        // Still full of live nonces: refuse rather than forget one that could then be replayed (fail closed).
        if (_nonces.Count >= MaxNonces) return false;
        return _nonces.TryAdd(key, now);
    }
}

/// <summary>
/// Authenticates an agent's HTTP call (crash telemetry, recipe events, machine-raised tickets). A call that carries a
/// <see cref="DeviceRequestSignature"/> is judged by it alone: valid, and the device is the certificate's (a claim in the
/// body or header naming another device is refused); invalid, and it is refused, never retried with the shared key. A call
/// without one presents the shared agent key (<see cref="AgentKeyPolicy"/>), and then <c>MQTT_DEVICE_AUTHENTICATION</c>
/// decides, as on the broker: <c>CertificateOrSharedKey</c> admits it with a warning unless the claimed device is pinned
/// to its certificate (the broker's pin table); <c>CertificateOnly</c> refuses it.
/// </summary>
public sealed class AgentRequestAuthenticator
{
    private const int MaxWarnedDevices = 10_000;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;
    private readonly IMqttDeviceAuthenticator? _devices;
    private readonly DeviceRequestVerifier? _verifier;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    /// <param name="configuration">Agent key and <c>MQTT_DEVICE_AUTHENTICATION</c>.</param>
    /// <param name="environment">Development / Test bypass of the agent key.</param>
    /// <param name="options">The <c>Mqtt</c> section (<c>Mqtt:DeviceAuthentication</c>).</param>
    /// <param name="devices">The pin table; without it no device counts as pinned.</param>
    /// <param name="verifier">Request signatures; without it a signed call is refused.</param>
    /// <param name="logger">Logger.</param>
    public AgentRequestAuthenticator(IConfiguration? configuration, IHostEnvironment? environment, IOptions<MqttOptions>? options = null,
        IMqttDeviceAuthenticator? devices = null, DeviceRequestVerifier? verifier = null, ILogger<AgentRequestAuthenticator>? logger = null)
    {
        _configuration = configuration;
        _environment = environment;
        _devices = devices;
        _verifier = verifier;
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        Mode = MqttDeviceAuthenticationSettings.Resolve(options?.Value ?? new MqttOptions(), configuration ?? new ConfigurationBuilder().Build()).Mode;
    }

    /// <summary><c>MQTT_DEVICE_AUTHENTICATION</c>, which governs the agent HTTP endpoints as well.</summary>
    public MqttDeviceAuthenticationMode Mode { get; }

    private bool DevelopmentOrTest => _environment?.IsDevelopmentOrTest() ?? false;

    /// <summary>Authenticates a call to an agent-only endpoint.</summary>
    /// <param name="http">The request (null in controller unit tests: no signature).</param>
    /// <param name="presentedAgentKey">The <see cref="AgentCredentials.HttpHeaderName"/> header.</param>
    /// <param name="claimedMachineIdentifier">The device the call names (body or header).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<AgentCallerResult> AuthenticateAsync(HttpContext? http, string? presentedAgentKey, string? claimedMachineIdentifier, CancellationToken cancellationToken = default)
    {
        if (DeviceRequestVerifier.IsSigned(http?.Request)) return await VerifySignedAsync(http!, claimedMachineIdentifier, cancellationToken);

        var decision = AgentKeyPolicy.Decide(_configuration?[AgentCredentials.KeyEnvironmentVariable], presentedAgentKey, DevelopmentOrTest);
        if (decision is not (AgentKeyDecision.Accepted or AgentKeyDecision.AcceptedDevelopmentBypass))
            return AgentCallerResult.Refuse(StatusCodes.Status401Unauthorized, ErrorCode.InvalidAgentKey, "A valid agent key or device signature is required.");
        return await SharedKeyCallerAsync(decision == AgentKeyDecision.Accepted ? AgentCredential.SharedKey : AgentCredential.DevelopmentBypass, claimedMachineIdentifier, cancellationToken);
    }

    /// <summary>A signed call: the signature alone decides, and the device is the certificate's.</summary>
    public async Task<AgentCallerResult> VerifySignedAsync(HttpContext http, string? claimedMachineIdentifier, CancellationToken cancellationToken = default)
    {
        if (_verifier == null)
            return AgentCallerResult.Refuse(StatusCodes.Status401Unauthorized, ErrorCode.InvalidAgentKey, "Device signatures are not available in this backend.");
        var verification = await _verifier.VerifyAsync(http.Request, cancellationToken);
        if (!verification.Valid)
        {
            _logger.LogWarning("Refused signed agent call {Method} {Path} from {Remote} (certificate {Thumbprint}): {Reason}",
                http.Request.Method, http.Request.Path, http.Connection.RemoteIpAddress, verification.Thumbprint ?? "-", verification.Reason);
            return AgentCallerResult.Refuse(StatusCodes.Status401Unauthorized, ErrorCode.InvalidAgentKey, $"Device signature refused: {verification.Reason}.");
        }
        if (!string.IsNullOrWhiteSpace(claimedMachineIdentifier) && !string.Equals(claimedMachineIdentifier.Trim(), verification.MachineIdentifier, StringComparison.Ordinal))
        {
            _logger.LogWarning("Refused signed agent call {Method} {Path}: the certificate of {Device} names it, the request claims {Claimed}",
                http.Request.Method, http.Request.Path, verification.MachineIdentifier, Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(claimedMachineIdentifier));
            return AgentCallerResult.Refuse(StatusCodes.Status403Forbidden, ErrorCode.AccessDenied, "The request names another device than its certificate.");
        }
        return AgentCallerResult.Admit(verification.MachineIdentifier, AgentCredential.DeviceCertificate);
    }

    /// <summary>
    /// A call admitted by the shared key (or the Development bypass): refused in <c>CertificateOnly</c>, and for a claimed
    /// device that is pinned to its certificate; otherwise admitted with a warning (once per device and process).
    /// </summary>
    public async Task<AgentCallerResult> SharedKeyCallerAsync(AgentCredential credential, string? claimedMachineIdentifier, CancellationToken cancellationToken = default)
    {
        if (Mode == MqttDeviceAuthenticationMode.CertificateOnly)
            return AgentCallerResult.Refuse(StatusCodes.Status401Unauthorized, ErrorCode.InvalidAgentKey,
                $"The shared agent key is not accepted ({MqttDeviceAuthenticationSettings.ModeVariable}=CertificateOnly): sign the request with the device certificate.");

        var claimed = string.IsNullOrWhiteSpace(claimedMachineIdentifier) ? null : claimedMachineIdentifier.Trim();
        if (claimed != null && _devices != null && await _devices.IsPinnedAsync(MqttTopics.SanitizeIdentifier(claimed), cancellationToken))
            return AgentCallerResult.Refuse(StatusCodes.Status401Unauthorized, ErrorCode.InvalidAgentKey,
                "This device has connected with its device certificate; the shared agent key no longer admits it. Sign the request with the device certificate.");

        if (credential == AgentCredential.SharedKey && claimed != null && _warned.Count < MaxWarnedDevices && _warned.TryAdd(claimed, 0))
        {
            _logger.LogWarning("Agent HTTP call for device {Device} with the shared agent key, which proves no device identity; the agent signs its calls once it has a device certificate",
                Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(claimed));
        }
        return AgentCallerResult.Admit(claimed, credential);
    }
}
