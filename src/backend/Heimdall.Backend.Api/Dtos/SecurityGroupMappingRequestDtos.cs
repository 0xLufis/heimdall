namespace Heimdall.Backend.Api.Dtos;

// Request / response types of SecurityGroupMappingController (moved out of the controller file; JSON shapes unchanged).

public class TestEvaluateRequest
{
    public List<string> GroupIdentifiers { get; set; } = new();
}
