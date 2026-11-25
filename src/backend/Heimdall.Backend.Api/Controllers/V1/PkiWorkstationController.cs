using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services.Pki;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Kiosk terminal workstation identity for the BFF (production path): the TLS-terminating reverse
/// proxy verifies the workstation's client certificate, the BFF forwards the PEM here and allows the
/// terminal only for the stations returned. No user session (the kiosk has none), but the caller must
/// be the BFF (<see cref="BffServiceKey"/>): the answer reveals station bindings, so it is not open to
/// any holder of a valid certificate.
/// </summary>
[ApiController]
[Route("api/v1/pki")]
[AllowAnonymous]
[Heimdall.Backend.Api.Security.RequireBffServiceKey]
[EnableRateLimiting(RateLimitPolicies.WorkstationIdentity)]
[PlatformModule(PlatformModuleId.Core)]
public class PkiWorkstationController : ControllerBase
{
    private readonly PkiService _pki;

    public PkiWorkstationController(PkiService pki) => _pki = pki;

    /// <summary>
    /// Validates a computer certificate (<c>certificatePem</c>), or takes a client PC the BFF authenticated itself
    /// (<c>clientPcId</c>, token kiosks), and returns the mapped ClientPc and its bound stations. Limits: per kiosk
    /// (<see cref="ReporterRateLimits.KioskIdentity"/>: its certificate or client PC id), refused lookups per forwarded
    /// client address (<see cref="ReporterRateLimits.KioskStationMiss"/>), and the HTTP policy
    /// <see cref="RateLimitPolicies.WorkstationIdentity"/> per address; kiosks behind one NAT address do not share one budget.
    /// </summary>
    [HttpPost("workstation-identity")]
    public async Task<IActionResult> ResolveWorkstation([FromBody] WorkstationIdentityRequest request)
    {
        WorkstationIdentity identity;
        if (!string.IsNullOrWhiteSpace(request?.CertificatePem))
        {
            if (request.CertificatePem.Length > 20_000) return BadRequest(new { Message = "CertificatePem is too large (max 20 kB)." });
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.CertificatePem)), 0, 16).ToLowerInvariant();
            if (this.ReporterLimitExceeded(ReporterCategories.KioskIdentity, $"cert:{digest}") is { } limited) return limited;
            identity = await _pki.ResolveWorkstationAsync(request.CertificatePem);
        }
        else if (request?.ClientPcId is { } clientPcId)
        {
            if (this.ReporterLimitExceeded(ReporterCategories.KioskIdentity, $"pc:{clientPcId:D}") is { } limited) return limited;
            identity = await _pki.ResolveWorkstationByClientPcAsync(clientPcId)
                       ?? new WorkstationIdentity(false, "Unknown", "No registered client PC has this id.", null, Array.Empty<string>());
        }
        else
        {
            return BadRequest(new { Message = "certificatePem or clientPcId is required." });
        }
        // A refused lookup counts against the client address, whatever kiosk it claimed; an answered one never does.
        if (!identity.Valid && this.KioskMissLimitExceeded() is { } missLimited) return missLimited;
        return Ok(new
        {
            identity.Valid,
            identity.Status,
            identity.Reason,
            ClientPcId = identity.Computer?.ClientPcId,
            Hostname = identity.Computer?.Hostname,
            MappedBy = identity.Computer?.MappedBy,
            identity.StationKeys
        });
    }
}

