namespace Heimdall.Infrastructure.Services.ClosingNotes;

using System.Threading;
using System.Threading.Tasks;

/// <summary>The structurer registered while no converter is configured: never available, proposes nothing.</summary>
public sealed class NullClosingNoteStructurer : IClosingNoteStructurer
{
    /// <summary>Why <see cref="ProposeAsync"/> answers unavailable.</summary>
    public const string UnavailableReason = "No closing-note structurer is configured.";

    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public string? ConverterId => null;

    /// <inheritdoc />
    public Task<ClosingNoteProposal> ProposeAsync(ClosingNoteStructuringRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(ClosingNoteProposal.Unavailable(UnavailableReason));
}
