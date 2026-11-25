using System.Text.RegularExpressions;

namespace Heimdall.Shared.Data;

/// <summary>
/// Kinds of objects a task description or comment can mention (<see cref="TaskMentions"/>). Each kind is one entry in
/// the backend's mention registry (a resolver that checks visibility and names the target).
/// </summary>
public static class TaskMentionKinds
{
    /// <summary>A person (<c>auth.user.id</c>).</summary>
    public const string User = "user";
    /// <summary>A maintenance ticket (GUID).</summary>
    public const string Ticket = "ticket";
    /// <summary>A station / machine (GUID).</summary>
    public const string Machine = "machine";
    /// <summary>An inventory item that is not a station (GUID).</summary>
    public const string Part = "part";
    /// <summary>Another board task (GUID).</summary>
    public const string Task = "task";
    /// <summary>A client PC / controller (GUID).</summary>
    public const string Client = "client";
    /// <summary>A machine group (line, project, fleet ...; GUID).</summary>
    public const string MachineGroup = "machine-group";
    /// <summary>A personnel group (team, shift crew; GUID).</summary>
    public const string PersonnelGroup = "personnel-group";

    public static readonly IReadOnlyList<string> All = new[] { User, Ticket, Machine, Part, Task, Client, MachineGroup, PersonnelGroup };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["user"] = User,
        ["person"] = User,
        ["people"] = User,
        ["users"] = User,
        ["ticket"] = Ticket,
        ["tickets"] = Ticket,
        ["machine"] = Machine,
        ["machines"] = Machine,
        ["station"] = Machine,
        ["stations"] = Machine,
        ["part"] = Part,
        ["parts"] = Part,
        ["inventory"] = Part,
        ["item"] = Part,
        ["task"] = Task,
        ["tasks"] = Task,
        ["client"] = Client,
        ["clients"] = Client,
        ["controller"] = Client,
        ["controllers"] = Client,
        ["client-pc"] = Client,
        ["machine-group"] = MachineGroup,
        ["machinegroup"] = MachineGroup,
        ["machine_group"] = MachineGroup,
        ["machine-groups"] = MachineGroup,
        ["personnel-group"] = PersonnelGroup,
        ["personnelgroup"] = PersonnelGroup,
        ["personnel_group"] = PersonnelGroup,
        ["personnel-groups"] = PersonnelGroup,
        ["team"] = PersonnelGroup
    };

    /// <summary>The canonical kind for a name or alias (case-insensitive; "station" is machine, "controller" client), or null.</summary>
    public static string? Normalize(string? kind) =>
        kind != null && Aliases.TryGetValue(kind.Trim(), out var canonical) ? canonical : null;
}

/// <summary>A mention token found in a text: canonical kind (null when unknown), target id and the token's label.</summary>
/// <param name="Kind">Canonical kind, or null when the token names an unknown kind.</param>
/// <param name="RawKind">The kind as written.</param>
/// <param name="Id">Target id as written (trimmed).</param>
/// <param name="Label">The label as written (display only; the server re-resolves the target's name).</param>
/// <param name="Token">The whole token text.</param>
public sealed record TaskMentionToken(string? Kind, string RawKind, string Id, string Label, string Token);

/// <summary>A resolved mention as the API and Lua return it.</summary>
/// <param name="Kind">Canonical kind (<see cref="TaskMentionKinds"/>).</param>
/// <param name="Id">Target id.</param>
/// <param name="Label">The target's name as the server resolved it.</param>
/// <param name="Url">A web path to open the target when the backend knows one (tasks), else null (the client builds it).</param>
/// <param name="CommentId">The comment holding the mention; null for the task's description.</param>
public sealed record TaskMentionRef(string Kind, string Id, string Label, string? Url, Guid? CommentId = null);

/// <summary>
/// The inline mention grammar of task descriptions and comments: <c>@[label](kind:id)</c>.
/// <list type="bullet">
///   <item><c>label</c>: 1 to 255 characters, no <c>[</c>, <c>]</c> or line break. Display only: the server
///   re-resolves the target and stores its current name.</item>
///   <item><c>kind</c>: a <see cref="TaskMentionKinds"/> name or alias (case-insensitive).</item>
///   <item><c>id</c>: 1 to 128 characters without whitespace, brackets or parentheses (a GUID, a user id).</item>
/// </list>
/// Text that does not match is plain text. At most <see cref="MaxMentionsPerText"/> tokens of one text are considered;
/// the rest stay plain text.
/// </summary>
public static partial class TaskMentions
{
    public const int MaxLabelLength = 255;
    public const int MaxIdLength = 128;
    /// <summary>Most mention tokens read from one description or comment.</summary>
    public const int MaxMentionsPerText = 50;

    [GeneratedRegex(@"@\[(?<label>[^\[\]\r\n]{1,255})\]\((?<kind>[A-Za-z][A-Za-z_-]{0,31}):(?<id>[^\s()\[\]]{1,128})\)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TokenPattern();

    /// <summary>The mention tokens of <paramref name="text"/> in order (at most <see cref="MaxMentionsPerText"/>).</summary>
    public static IReadOnlyList<TaskMentionToken> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf("@[", StringComparison.Ordinal) < 0) return Array.Empty<TaskMentionToken>();
        var result = new List<TaskMentionToken>();
        try
        {
            foreach (Match match in TokenPattern().Matches(text))
            {
                if (result.Count >= MaxMentionsPerText) break;
                var rawKind = match.Groups["kind"].Value;
                result.Add(new TaskMentionToken(TaskMentionKinds.Normalize(rawKind), rawKind, match.Groups["id"].Value.Trim(),
                    match.Groups["label"].Value.Trim(), match.Value));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological text is treated as having no (further) mentions.
        }
        return result;
    }

    /// <summary>
    /// The token for a target: <c>@[label](kind:id)</c>, or null when the kind is unknown or the id unusable. The label is
    /// cleaned (brackets and line breaks become spaces, at most <see cref="MaxLabelLength"/> characters; empty: the id).
    /// </summary>
    public static string? Token(string? kind, string? id, string? label)
    {
        var canonical = TaskMentionKinds.Normalize(kind);
        var target = id?.Trim();
        if (canonical == null || string.IsNullOrEmpty(target) || target.Length > MaxIdLength
            || target.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '[' or ']'))
        {
            return null;
        }
        var clean = new string((label ?? string.Empty).Select(c => c is '[' or ']' or '\r' or '\n' ? ' ' : c).ToArray()).Trim();
        if (clean.Length == 0) clean = target;
        if (clean.Length > MaxLabelLength) clean = clean[..MaxLabelLength].TrimEnd();
        return $"@[{clean}]({canonical}:{target})";
    }

    /// <summary>
    /// The stored form of a target id: GUID kinds as lower-case <c>D</c> format (null when not a GUID), user ids trimmed.
    /// </summary>
    public static string? NormalizeId(string kind, string? id)
    {
        var trimmed = id?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxIdLength) return null;
        if (kind == TaskMentionKinds.User) return trimmed;
        return Guid.TryParse(trimmed, out var guid) ? guid.ToString("D") : null;
    }

    /// <summary>
    /// A <c>kind:id</c> filter value (REST <c>mentions=</c>, Lua <c>tasks.list{ mentions = }</c>) as canonical kind and
    /// stored id, or null when the kind is unknown or the id unusable.
    /// </summary>
    public static (string Kind, string Id)? ParseFilter(string? value)
    {
        var text = value?.Trim();
        var colon = text?.IndexOf(':') ?? -1;
        if (text == null || colon <= 0) return null;
        var kind = TaskMentionKinds.Normalize(text[..colon]);
        if (kind == null) return null;
        var id = NormalizeId(kind, text[(colon + 1)..]);
        return id == null ? null : (kind, id);
    }

    /// <summary>The web path of a target when the backend knows one (board tasks), else null.</summary>
    public static string? Url(string kind, string id) => kind switch
    {
        TaskMentionKinds.Task => $"/dashboard/tasks?task={Uri.EscapeDataString(id)}",
        _ => null
    };
}
