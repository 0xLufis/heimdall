namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <inheritdoc />
/// <remarks>
/// Singleton. The database context factory and <see cref="PkiService"/> are scoped, so every database access opens a scope.
/// </remarks>
public sealed class MqttDeviceAuthenticator : IMqttDeviceAuthenticator, IDisposable
{
    /// <summary>How long the trusted CAs and the server certificate are reused before they are read again.</summary>
    public static readonly TimeSpan TrustCacheLifetime = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan ServerCertificateRecheck = TimeSpan.FromHours(1);
    private const int RecentDeviceDays = 30;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<MqttDeviceAuthenticator> _logger;
    private readonly MqttDeviceAuthenticationSettings _settings;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _pinned = new(StringComparer.Ordinal);

    private volatile IReadOnlyList<TrustedCa> _trustedCas = Array.Empty<TrustedCa>();
    private DateTimeOffset _trustLoadedAt = DateTimeOffset.MinValue;
    private X509Certificate2? _serverCertificate;
    private DateTimeOffset _serverCertificateCheckedAt = DateTimeOffset.MinValue;

    public MqttDeviceAuthenticator(IServiceScopeFactory scopes, IOptions<MqttOptions> options, IConfiguration configuration, ILogger<MqttDeviceAuthenticator> logger)
    {
        _scopes = scopes;
        _logger = logger;
        _settings = MqttDeviceAuthenticationSettings.Resolve(options.Value, configuration);
    }

    /// <inheritdoc />
    public async Task<X509Certificate2> GetServerCertificateAsync(CancellationToken cancellationToken = default)
    {
        var current = _serverCertificate;
        if (current != null && DateTimeOffset.UtcNow - _serverCertificateCheckedAt < ServerCertificateRecheck) return current;

        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = _serverCertificate;
            if (current != null && DateTimeOffset.UtcNow - _serverCertificateCheckedAt < ServerCertificateRecheck) return current;

            X509Certificate2 loaded;
            if (!string.IsNullOrEmpty(_settings.TlsCertificatePath))
            {
                loaded = X509CertificateLoader.LoadPkcs12FromFile(_settings.TlsCertificatePath, _settings.TlsCertificatePassword);
                if (!loaded.HasPrivateKey)
                {
                    loaded.Dispose();
                    throw new InvalidOperationException($"{_settings.TlsCertificatePath} holds no private key for the MQTT broker certificate.");
                }
            }
            else
            {
                using var scope = _scopes.CreateScope();
                var pki = scope.ServiceProvider.GetRequiredService<PkiService>();
                loaded = await pki.GetOrCreateMqttBrokerCertificateAsync(_settings.TlsHostNames).ConfigureAwait(false);
            }

            loaded = UsableForTls(loaded);
            if (current == null || !string.Equals(current.Thumbprint, loaded.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("MQTT TLS listener uses the server certificate {Subject} ({Thumbprint}), valid until {NotAfter:u}",
                    loaded.Subject, loaded.Thumbprint, loaded.NotAfter.ToUniversalTime());
                // The previous certificate may still be in use by a handshake in progress; it is left to the GC.
                _serverCertificate = loaded;
            }
            else
            {
                loaded.Dispose();
            }

            _serverCertificateCheckedAt = DateTimeOffset.UtcNow;
            return _serverCertificate!;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>Schannel cannot use an ephemeral key for a TLS server; a PKCS#12 round trip gives it a usable one.</summary>
    private static X509Certificate2 UsableForTls(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows()) return certificate;
        using (certificate)
        {
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
        }
    }

    /// <inheritdoc />
    public async Task RefreshTrustAsync(CancellationToken cancellationToken = default)
    {
        if (DateTimeOffset.UtcNow - _trustLoadedAt < TrustCacheLifetime) return;
        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow - _trustLoadedAt < TrustCacheLifetime) return;
            using var scope = _scopes.CreateScope();
            var pki = scope.ServiceProvider.GetRequiredService<PkiService>();
            _trustedCas = await pki.LoadTrustedCasAsync().ConfigureAwait(false);
            _trustLoadedAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <inheritdoc />
    public bool IsTrustedClientCertificate(X509Certificate2 certificate, IEnumerable<X509Certificate2>? intermediates, out string? reason)
    {
        if (MqttDeviceCertificate.TryReadMachineIdentifier(certificate, out reason) == null) return false;
        var chain = CertificateChainValidator.Validate(certificate, _trustedCas, intermediates);
        if (!chain.IsValid)
        {
            reason = $"{chain.Status}: {chain.Reason}";
            return false;
        }

        if (!TrustSources.IsHeimdall(chain.IssuerSource))
        {
            reason = "the certificate was not issued by a Heimdall CA";
            return false;
        }

        reason = null;
        return true;
    }

    /// <inheritdoc />
    public async Task<MqttDeviceCertificateCheck> CheckCertificateAsync(X509Certificate2 certificate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var machineIdentifier = MqttDeviceCertificate.TryReadMachineIdentifier(certificate, out var identityReason);
        if (machineIdentifier == null) return MqttDeviceCertificateCheck.Refused(identityReason ?? "no device identity");

        using var scope = _scopes.CreateScope();
        var pki = scope.ServiceProvider.GetRequiredService<PkiService>();
        var validation = await pki.ValidateAsync(certificate.ExportCertificatePem()).ConfigureAwait(false);
        if (!validation.Valid) return MqttDeviceCertificateCheck.Refused($"{validation.Status}: {validation.Reason}", machineIdentifier);
        // An external CA (Active Directory, imported) is trusted for kiosk and user mapping, but its administrators choose the
        // names it signs: only the Heimdall CA, whose issuance is bound to client PCs and registered, makes MQTT identities.
        if (!validation.HeimdallIssued) return MqttDeviceCertificateCheck.Refused("the certificate was not issued by a Heimdall CA", machineIdentifier);

        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var thumbprint = certificate.Thumbprint;
        var record = await db.ClientCertificates.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.Thumbprint == thumbprint)
            .Select(c => new { c.Status, c.OrganizationId, c.ClientPcId })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (record == null || !string.Equals(record.Status, "Active", StringComparison.Ordinal))
            return MqttDeviceCertificateCheck.Refused("the certificate is not an active entry of the certificate registry", machineIdentifier);

        var pc = await db.ClientPcs.AsNoTracking().IgnoreQueryFilters().WithMachineIdentifier(machineIdentifier)
            .Select(p => new { p.Id, p.OrganizationId })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (record.ClientPcId is { } issuedFor && pc?.Id != issuedFor)
            return MqttDeviceCertificateCheck.Refused("the certificate was issued for another client PC than the one with its machine identifier", machineIdentifier);
        // A tenant may issue a certificate only for one of its own client PCs (PkiService); the PC must still be one when the
        // device connects, and the identifier is compared exactly, as ingestion does, so another organisation's device whose
        // identifier differs only in letter case is not reachable either.
        if (record.OrganizationId != null && !string.Equals(pc?.OrganizationId, record.OrganizationId, StringComparison.Ordinal))
            return MqttDeviceCertificateCheck.Refused("the certificate's organisation does not own the client PC of this device", machineIdentifier);

        return MqttDeviceCertificateCheck.Accepted(machineIdentifier);
    }

    /// <inheritdoc />
    public async Task<bool> IsPinnedAsync(string machineIdentifier, CancellationToken cancellationToken = default)
    {
        using var scope = _scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var pinned = await db.MqttDevicePins.AsNoTracking().AnyAsync(p => p.MachineIdentifier == machineIdentifier, cancellationToken).ConfigureAwait(false);
        if (pinned) _pinned.TryAdd(machineIdentifier, 0);
        else _pinned.TryRemove(machineIdentifier, out _);
        return pinned;
    }

    /// <inheritdoc />
    public bool IsPinnedCached(string machineIdentifier) => _pinned.ContainsKey(machineIdentifier);

    /// <inheritdoc />
    public async Task PinAsync(string machineIdentifier, string thumbprint, CancellationToken cancellationToken = default)
    {
        _pinned.TryAdd(machineIdentifier, 0);
        using var scope = _scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var pin = await db.MqttDevicePins.FirstOrDefaultAsync(p => p.MachineIdentifier == machineIdentifier, cancellationToken).ConfigureAwait(false);
            if (pin == null)
            {
                db.MqttDevicePins.Add(new MqttDevicePin { MachineIdentifier = machineIdentifier, PinnedAt = now, LastCertificateAt = now, CertificateThumbprint = thumbprint });
                _logger.LogInformation("MQTT device {MachineIdentifier} connected with its device certificate for the first time; the shared agent key no longer admits it", machineIdentifier);
            }
            else
            {
                pin.LastCertificateAt = now;
                pin.CertificateThumbprint = thumbprint;
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Two connections of the device inserted at once: the second updates the row the first created.
            }
        }
    }

    /// <inheritdoc />
    public async Task LoadPinsAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var ids = await db.MqttDevicePins.AsNoTracking().Select(p => p.MachineIdentifier).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in ids) _pinned.TryAdd(id, 0);
    }

    /// <inheritdoc />
    public async Task<MqttDevicePinCounts> CountAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var pinned = await db.MqttDevicePins.CountAsync(cancellationToken).ConfigureAwait(false);
        var since = DateTimeOffset.UtcNow.AddDays(-RecentDeviceDays);
        var unpinned = await db.ClientPcs.IgnoreQueryFilters()
            .Where(p => p.MachineIdentifier != null && p.LastOnline != null && p.LastOnline > since
                && !db.MqttDevicePins.Any(pin => pin.MachineIdentifier == p.MachineIdentifier))
            .CountAsync(cancellationToken).ConfigureAwait(false);
        return new MqttDevicePinCounts(pinned, unpinned, RecentDeviceDays);
    }

    public void Dispose()
    {
        _refresh.Dispose();
        _serverCertificate?.Dispose();
    }
}
