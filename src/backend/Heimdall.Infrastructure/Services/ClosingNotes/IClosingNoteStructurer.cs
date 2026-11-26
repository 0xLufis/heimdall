namespace Heimdall.Infrastructure.Services.ClosingNotes;

using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Turns a technician's free-text closing note into the structured fields (Issue, Immediate action, Root cause,
/// Long-term action). This is the seam for a future converter (an AI model, a rule engine); the backend registers only
/// <see cref="NullClosingNoteStructurer"/>, which is never available.
///
/// An implementation is registered in place of the null one (<c>Program.cs</c>, next to the ticket services) and must
/// treat the free text as untrusted input. Its proposal is shown to a person, who confirms or edits it before anything
/// is saved; a converted note is stored with source <c>Converted</c>, <see cref="ConverterId"/> and whether a person
/// reviewed it (docs/architecture/SYSTEM_ARCHITECTURE.md, "Ticket closing notes").
/// </summary>
public interface IClosingNoteStructurer
{
    /// <summary>Whether proposals can be asked for now (the capability the web app reads).</summary>
    bool IsAvailable { get; }

    /// <summary>Opaque identifier of this converter (vendor, model, version), stored on the notes it converted; null when unavailable.</summary>
    string? ConverterId { get; }

    /// <summary>Proposes the structured fields for <paramref name="request"/>, or answers <see cref="ClosingNoteProposal.Unavailable"/>.</summary>
    Task<ClosingNoteProposal> ProposeAsync(ClosingNoteStructuringRequest request, CancellationToken cancellationToken = default);
}
