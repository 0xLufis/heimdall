namespace Heimdall.Backend.Api.Dtos;

// Request / response types of PkiWorkstationController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Certificate forwarded by the BFF.</summary>
public class WorkstationIdentityRequest
{
    /// <summary>Alternative to the certificate: a client PC the BFF authenticated itself (kiosk token).</summary>
    public Guid? ClientPcId { get; set; }
    public string CertificatePem { get; set; } = string.Empty;
}
