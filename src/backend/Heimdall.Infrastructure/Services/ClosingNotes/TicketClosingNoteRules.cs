namespace Heimdall.Infrastructure.Services.ClosingNotes;

using System;
using System.Collections.Generic;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;

/// <summary>
/// The closing note's rules, shared by the REST endpoints, the Lua provider and the machine auto-close: a person
/// resolves with at least Issue and Immediate action; Root cause and Long-term action (and the free text) can be filled
/// or amended afterwards, also on a closed ticket, each change recorded in the change history; scripts and machines
/// record free text only, and only on a ticket that has no note yet.
/// </summary>
public static class TicketClosingNoteRules
{
    /// <summary>History field of a closing note replaced by a new resolve.</summary>
    public const string ReplacedHistoryField = "closingNote";

    /// <summary>History fields of the amended parts, by part.</summary>
    public static readonly IReadOnlyDictionary<string, string> AmendHistoryFields = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["issue"] = "closingNoteIssue",
        ["immediateAction"] = "closingNoteImmediateAction",
        ["rootCause"] = "closingNoteRootCause",
        ["longTermAction"] = "closingNoteLongTermAction",
        ["freeText"] = "closingNoteFreeText"
    };

    /// <summary>The text trimmed; null when empty or blank.</summary>
    public static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Whether <paramref name="ticket"/> carries a closing note (structured, free text, or both).</summary>
    public static bool HasNote(MaintenanceTicket ticket) =>
        ticket.ClosingNoteSource != null || ticket.ClosingNoteIssue != null || ticket.ClosingNoteImmediateAction != null || ticket.ClosingNoteFreeText != null;

    /// <summary>
    /// Why <paramref name="fields"/> and <paramref name="freeText"/> cannot resolve a ticket, or null when they can:
    /// Issue and Immediate action are required, every part has a length limit.
    /// </summary>
    public static string? ResolveRefusal(ClosingNoteFields fields, string? freeText)
    {
        if (Clean(fields.Issue) == null || Clean(fields.ImmediateAction) == null)
            return "A closing note needs the issue and the immediate action.";
        return LengthRefusal(fields, freeText);
    }

    private static string? LengthRefusal(ClosingNoteFields fields, string? freeText)
    {
        foreach (var (name, value) in new[] { ("issue", fields.Issue), ("immediateAction", fields.ImmediateAction), ("rootCause", fields.RootCause), ("longTermAction", fields.LongTermAction) })
        {
            if (Clean(value)?.Length > TicketClosingNoteLimits.FieldMaxLength)
                return $"{name} has at most {TicketClosingNoteLimits.FieldMaxLength} characters.";
        }
        return Clean(freeText)?.Length > TicketClosingNoteLimits.FreeTextMaxLength
            ? $"freeText has at most {TicketClosingNoteLimits.FreeTextMaxLength} characters."
            : null;
    }

    /// <summary>
    /// Writes the note a person resolves with onto the tracked <paramref name="ticket"/> (source Manual). A note it
    /// already had (an earlier resolution before a reopen) is replaced, and the history keeps what it said.
    /// </summary>
    /// <exception cref="ClosingNoteRequiredException">Issue or Immediate action is missing.</exception>
    /// <exception cref="ArgumentException">A part is too long.</exception>
    public static void ApplyOnResolve(MaintenanceTicket ticket, ClosingNoteFields fields, string? freeText, string actor, DateTimeOffset now)
    {
        var refusal = ResolveRefusal(fields, freeText);
        if (refusal != null)
        {
            if (Clean(fields.Issue) == null || Clean(fields.ImmediateAction) == null) throw new ClosingNoteRequiredException(refusal);
            throw new ArgumentException(refusal);
        }
        if (HasNote(ticket))
        {
            TicketAuditTrail.AppendChange(ticket, actor, ReplacedHistoryField, Summary(ticket), null, "Closing note replaced by a new resolution", now);
        }
        ticket.ClosingNoteIssue = Clean(fields.Issue);
        ticket.ClosingNoteImmediateAction = Clean(fields.ImmediateAction);
        ticket.ClosingNoteRootCause = Clean(fields.RootCause);
        ticket.ClosingNoteLongTermAction = Clean(fields.LongTermAction);
        ticket.ClosingNoteFreeText = Clean(freeText);
        ticket.ClosingNoteSource = ClosingNoteSources.Manual;
        ticket.ClosingNoteConverterId = null;
        ticket.ClosingNoteReviewed = null;
        Recorded(ticket, actor, now);
    }

    /// <summary>
    /// Records <paramref name="freeText"/> as the closing note of the tracked <paramref name="ticket"/> when it has none
    /// (a Lua script or a machine closing it with a text); the structured fields stay empty for a person to fill. False
    /// when nothing was written (no text, or the ticket has a note already, which is never overwritten).
    /// </summary>
    public static bool ApplyFreeTextOnly(MaintenanceTicket ticket, string? freeText, string actor, DateTimeOffset now)
    {
        var text = Clean(freeText);
        if (text == null || HasNote(ticket)) return false;
        ticket.ClosingNoteFreeText = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(text, TicketClosingNoteLimits.FreeTextMaxLength);
        ticket.ClosingNoteSource = ClosingNoteSources.Manual;
        Recorded(ticket, actor, now);
        return true;
    }

    /// <summary>
    /// Amends the note of the tracked <paramref name="ticket"/>: a null part stays as it is, an empty one clears it
    /// (Issue and Immediate action cannot be cleared once set). Each changed part is recorded in the change history
    /// with its old and new text. Returns whether anything changed.
    /// </summary>
    /// <exception cref="ClosingNoteRequiredException">The ticket has no closing note to amend (resolve it first).</exception>
    /// <exception cref="ArgumentException">A required part would be cleared, or a part is too long.</exception>
    public static bool Amend(MaintenanceTicket ticket, ClosingNoteFields fields, string? freeText, string actor, DateTimeOffset now)
    {
        if (!HasNote(ticket)) throw new ClosingNoteRequiredException("The ticket has no closing note yet; resolve it with one first.");
        var lengths = LengthRefusal(fields, freeText);
        if (lengths != null) throw new ArgumentException(lengths);
        if ((fields.Issue != null && Clean(fields.Issue) == null && ticket.ClosingNoteIssue != null) ||
            (fields.ImmediateAction != null && Clean(fields.ImmediateAction) == null && ticket.ClosingNoteImmediateAction != null))
        {
            throw new ArgumentException("The issue and the immediate action cannot be cleared.");
        }

        var changed = false;
        void Set(string part, string? requested, Func<string?> get, Action<string?> set)
        {
            if (requested == null) return;
            var value = Clean(requested);
            var old = get();
            if (string.Equals(old, value, StringComparison.Ordinal)) return;
            set(value);
            TicketAuditTrail.AppendChange(ticket, actor, AmendHistoryFields[part], old, value, "Closing note amended", now);
            changed = true;
        }
        Set("issue", fields.Issue, () => ticket.ClosingNoteIssue, v => ticket.ClosingNoteIssue = v);
        Set("immediateAction", fields.ImmediateAction, () => ticket.ClosingNoteImmediateAction, v => ticket.ClosingNoteImmediateAction = v);
        Set("rootCause", fields.RootCause, () => ticket.ClosingNoteRootCause, v => ticket.ClosingNoteRootCause = v);
        Set("longTermAction", fields.LongTermAction, () => ticket.ClosingNoteLongTermAction, v => ticket.ClosingNoteLongTermAction = v);
        Set("freeText", freeText, () => ticket.ClosingNoteFreeText, v => ticket.ClosingNoteFreeText = v);
        if (changed)
        {
            ticket.ClosingNoteSource ??= ClosingNoteSources.Manual;
            // A person editing a converted note has reviewed it.
            if (ticket.ClosingNoteSource == ClosingNoteSources.Converted) ticket.ClosingNoteReviewed = true;
            Recorded(ticket, actor, now);
        }
        return changed;
    }

    private static void Recorded(MaintenanceTicket ticket, string actor, DateTimeOffset now)
    {
        ticket.ClosingNoteRecordedBy = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(actor, 255);
        ticket.ClosingNoteRecordedAt = now;
    }

    /// <summary>The note in one line for the history (Issue, else the free text).</summary>
    private static string? Summary(MaintenanceTicket ticket) => ticket.ClosingNoteIssue ?? ticket.ClosingNoteFreeText;
}

/// <summary>
/// Resolving needs a closing note with the issue and the immediate action (<c>ClosingNoteRequired</c>), or an
/// amendment found no note to amend.
/// </summary>
public sealed class ClosingNoteRequiredException(string message) : Exception(message);
