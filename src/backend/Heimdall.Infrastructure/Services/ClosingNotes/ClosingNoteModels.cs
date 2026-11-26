namespace Heimdall.Infrastructure.Services.ClosingNotes;

using System;

/// <summary>
/// The four structured fields of a ticket's closing note. <see cref="Issue"/> and <see cref="ImmediateAction"/> are
/// required when a person resolves a ticket; <see cref="RootCause"/> and <see cref="LongTermAction"/> may follow later.
/// </summary>
public sealed record ClosingNoteFields(string? Issue, string? ImmediateAction, string? RootCause, string? LongTermAction);

/// <summary>
/// What a structurer gets: the technician's free text and the ticket context it may use to fill the fields. It carries
/// no identifiers of people.
/// </summary>
public sealed record ClosingNoteStructuringRequest(
    Guid TicketId,
    string FreeText,
    string Title,
    string? Description,
    string Priority,
    string? StationName,
    string? ErrorCode,
    bool IsLineStop);

/// <summary>
/// A structurer's answer: a proposed note with the identifier of the converter that made it, or "unavailable" (no
/// structurer configured, the model unreachable, the text not convertible). A proposal is never saved as it is: a
/// person confirms or edits it first, and the saved note records source <c>Converted</c>, the converter and that it was
/// reviewed.
/// </summary>
public sealed record ClosingNoteProposal(bool Available, ClosingNoteFields? Fields, string? ConverterId, string? Reason = null)
{
    /// <summary>No proposal; <paramref name="reason"/> says why.</summary>
    public static ClosingNoteProposal Unavailable(string reason) => new(false, null, null, reason);
}
