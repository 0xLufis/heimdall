namespace Heimdall.Backend.Api.Dtos;

// Request / response types of AuthController (moved out of the controller file; JSON shapes unchanged).

#if HEIMDALL_DEV
// Dev-only request (HEIMDALL_DEV): not in release builds.
public class DevLoginRequest
{
    public string? Username { get; set; }
    public string? Role { get; set; }
}
#endif
