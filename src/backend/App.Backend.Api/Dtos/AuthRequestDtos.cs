namespace App.Backend.Api.Dtos;

// Request / response types of AuthController (moved out of the controller file; JSON shapes unchanged).

public class DevLoginRequest
{
    public string? Username { get; set; }
    public string? Role { get; set; }
}
