namespace Heimdall.Backend.Api.Dtos;

// Request / response types of AgentCommandController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Configuration to push to an agent; the backend signs it (a client-supplied signature is not accepted).</summary>
public class AgentConfigUpdateDto
{
    public object Config { get; set; } = null!;
}
