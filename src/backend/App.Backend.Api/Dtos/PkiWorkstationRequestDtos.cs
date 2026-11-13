namespace App.Backend.Api.Dtos;

// Request / response types of PkiWorkstationController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Certificate forwarded by the BFF.</summary>
public class WorkstationIdentityRequest
{
    public string CertificatePem { get; set; } = string.Empty;
}
