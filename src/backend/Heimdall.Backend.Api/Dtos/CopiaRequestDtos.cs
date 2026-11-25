namespace Heimdall.Backend.Api.Dtos;

// Request / response types of CopiaController (moved out of the controller file; JSON shapes unchanged).

public record TrackLocalPlcRequest(
    string DeviceId,
    string RepositoryPath,
    string? Branch,
    IReadOnlyList<string>? ModifiedFiles,
    string? CommitMessage
);

public record SyncCloudRequest(
    string SyncId,
    string UserApiKey,
    string? UserEmail,
    string? UserDisplayName
);
