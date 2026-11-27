using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Mqtt;
using MQTTnet.Protocol;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Device authentication of the embedded broker (security review r10 C-1): which identity a certificate binds, and the
/// decision for user name / certificate mismatches, pinned devices and the two modes.
/// </summary>
public class MqttDeviceAuthenticationPolicyTests
{
    private const MqttDeviceAuthenticationMode Mixed = MqttDeviceAuthenticationMode.CertificateOrSharedKey;
    private const MqttDeviceAuthenticationMode CertificateOnly = MqttDeviceAuthenticationMode.CertificateOnly;

    private static MqttDeviceAuthenticationDecision Decide(MqttDeviceAuthenticationMode mode, MqttListenerKind listener, string? user,
        AgentKeyDecision key = AgentKeyDecision.Accepted, MqttDeviceCertificateCheck? certificate = null, bool pinned = false, bool requireIdentity = true) =>
        MqttDeviceAuthenticationPolicy.Decide(new MqttDeviceAuthenticationRequest(mode, listener, user, key, certificate, pinned, requireIdentity));

    // ------------------------------------------------------------------ TLS listener

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("heimdall_agent")]
    [InlineData("heimdall_agent:HW-A")]
    public void Tls_ValidCertificate_BindsTheCertificatesDevice(string? user)
    {
        foreach (var mode in new[] { Mixed, CertificateOnly })
        {
            var decision = Decide(mode, MqttListenerKind.Tls, user, AgentKeyDecision.RejectedBadCredentials, MqttDeviceCertificateCheck.Accepted("HW-A"));
            Assert.True(decision.Admitted);
            Assert.Equal(MqttConnectReasonCode.Success, decision.ReasonCode);
            Assert.Equal(MqttDeviceCredential.Certificate, decision.Credential);
            Assert.Equal(MqttClientIdentity.ForAgent("HW-A"), decision.Identity);
        }
    }

    [Theory]
    [InlineData("heimdall_agent:HW-B")]
    [InlineData("heimdall_agent:hw-a")]
    [InlineData("heimdall_backend")]
    [InlineData("someone")]
    public void Tls_UserNameNamingAnotherDeviceOrRole_IsRefused(string user)
    {
        var decision = Decide(Mixed, MqttListenerKind.Tls, user, certificate: MqttDeviceCertificateCheck.Accepted("HW-A"));
        Assert.False(decision.Admitted);
        Assert.Null(decision.Identity);
        Assert.Equal(MqttConnectReasonCode.BadUserNameOrPassword, decision.ReasonCode);
    }

    [Fact]
    public void Tls_WithoutOrWithAnInvalidCertificate_IsRefused_WhateverTheKey()
    {
        var none = Decide(Mixed, MqttListenerKind.Tls, "heimdall_agent:HW-A", AgentKeyDecision.Accepted, certificate: null);
        Assert.False(none.Admitted);
        Assert.Equal(MqttConnectReasonCode.NotAuthorized, none.ReasonCode);

        var invalid = Decide(Mixed, MqttListenerKind.Tls, "heimdall_agent:HW-A", AgentKeyDecision.Accepted,
            MqttDeviceCertificateCheck.Refused("revoked", "HW-A"));
        Assert.False(invalid.Admitted);
        Assert.Equal(MqttConnectReasonCode.NotAuthorized, invalid.ReasonCode);
        Assert.Contains("revoked", invalid.Reason, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ plain listener

    [Fact]
    public void Plain_Mixed_SharedKey_AdmitsTheNamedDevice_WithAWarning()
    {
        var decision = Decide(Mixed, MqttListenerKind.Plain, "heimdall_agent:HW-A");
        Assert.True(decision.Admitted);
        Assert.Equal(MqttDeviceCredential.SharedKey, decision.Credential);
        Assert.Equal(MqttClientIdentity.ForAgent("HW-A"), decision.Identity);
        Assert.False(string.IsNullOrEmpty(decision.Reason));
    }

    [Fact]
    public void Plain_Mixed_SharedKey_ForAPinnedDevice_IsRefused()
    {
        var decision = Decide(Mixed, MqttListenerKind.Plain, "heimdall_agent:HW-A", pinned: true);
        Assert.False(decision.Admitted);
        Assert.Equal(MqttConnectReasonCode.NotAuthorized, decision.ReasonCode);
        Assert.Contains("certificate", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AgentKeyDecision.RejectedBadCredentials, MqttConnectReasonCode.BadUserNameOrPassword)]
    [InlineData(AgentKeyDecision.RejectedNoKeyConfigured, MqttConnectReasonCode.NotAuthorized)]
    public void Plain_Mixed_WrongOrUnconfiguredKey_IsRefused(AgentKeyDecision key, MqttConnectReasonCode expected)
    {
        var decision = Decide(Mixed, MqttListenerKind.Plain, "heimdall_agent:HW-A", key);
        Assert.False(decision.Admitted);
        Assert.Equal(expected, decision.ReasonCode);
    }

    [Fact]
    public void Plain_CertificateOnly_AdmitsNoAgent()
    {
        foreach (var user in new[] { "heimdall_agent:HW-A", "heimdall_agent", null })
        {
            var decision = Decide(CertificateOnly, MqttListenerKind.Plain, user, AgentKeyDecision.Accepted, requireIdentity: false);
            Assert.False(decision.Admitted);
            Assert.Equal(MqttConnectReasonCode.NotAuthorized, decision.ReasonCode);
        }
    }

    [Fact]
    public void Plain_Mixed_LegacyUserName_OnlyWithoutRequiredIdentity()
    {
        Assert.False(Decide(Mixed, MqttListenerKind.Plain, "heimdall_agent").Admitted);
        var legacy = Decide(Mixed, MqttListenerKind.Plain, "heimdall_agent", requireIdentity: false);
        Assert.True(legacy.Admitted);
        Assert.Equal(MqttClientKind.LegacyAgent, legacy.Identity!.Kind);
    }

    // ------------------------------------------------------------------ identity in the certificate

    private static X509Certificate2 Leaf(Action<SubjectAlternativeNameBuilder>? san, bool clientAuth = true, bool ca = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=device", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        var usages = new OidCollection();
        usages.Add(new Oid(clientAuth ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1"));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        if (san != null)
        {
            var builder = new SubjectAlternativeNameBuilder();
            san(builder);
            request.CertificateExtensions.Add(builder.Build());
        }
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    [Fact]
    public void Certificate_WithOneMachineUri_BindsThatDevice()
    {
        using var cert = Leaf(s => { s.AddDnsName("ipc-07.plant.example"); s.AddUri(new Uri("urn:heimdall:machine:HW%20IPC-07")); });
        Assert.Equal("HW IPC-07", MqttDeviceCertificate.TryReadMachineIdentifier(cert, out var reason) is { } id ? id : reason);
    }

    [Fact]
    public void Certificate_WithOnlyAHostName_BindsNoDevice()
    {
        // A tenant can get a certificate for one of its host names (or, before A3-2 was fixed, a wildcard): never an MQTT identity.
        using var hostOnly = Leaf(s => s.AddDnsName("mqtt.plant.example"));
        Assert.Null(MqttDeviceCertificate.TryReadMachineIdentifier(hostOnly, out var reason));
        Assert.Contains("names no device", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Certificate_WithWrongUsage_TwoDevices_ACa_TheServerOrAWildcard_BindsNoDevice()
    {
        using var serverAuthOnly = Leaf(s => s.AddUri(new Uri("urn:heimdall:machine:HW-A")), clientAuth: false);
        Assert.Null(MqttDeviceCertificate.TryReadMachineIdentifier(serverAuthOnly, out var usage));
        Assert.Contains("clientAuth", usage, StringComparison.Ordinal);

        using var two = Leaf(s => { s.AddUri(new Uri("urn:heimdall:machine:HW-A")); s.AddUri(new Uri("urn:heimdall:machine:HW-B")); });
        Assert.Null(MqttDeviceCertificate.TryReadMachineIdentifier(two, out _));

        using var ca = Leaf(s => s.AddUri(new Uri("urn:heimdall:machine:HW-A")), ca: true);
        Assert.Null(MqttDeviceCertificate.TryReadMachineIdentifier(ca, out _));

        using var server = Leaf(s => s.AddUri(new Uri("urn:heimdall:machine:heimdall-server")));
        Assert.Null(MqttDeviceCertificate.TryReadMachineIdentifier(server, out _));

        using var wildcard = Leaf(s => s.AddUri(new Uri("urn:heimdall:machine:%2B")));
        Assert.Null(MqttDeviceCertificate.TryReadMachineIdentifier(wildcard, out _));
    }
}
