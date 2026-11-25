namespace Heimdall.Lua.Sandbox;

using System.Collections.Generic;

/// <summary>
/// Bounded, thread-safe capture of a script's <c>print</c> output: at most <c>maxLines</c> lines and <c>maxChars</c>
/// characters; the first line beyond either is replaced by <c>[output truncated]</c> and everything after it is dropped.
/// </summary>
public sealed class LuaOutputBuffer
{
    /// <summary>The marker line written once when the output was cut.</summary>
    public const string TruncatedMarker = "[output truncated]";

    private readonly int _maxLines;
    private readonly int _maxChars;
    private readonly List<string> _lines = new();
    private int _chars;
    private bool _truncated;

    public LuaOutputBuffer(int maxLines, int maxChars)
    {
        _maxLines = maxLines;
        _maxChars = maxChars;
    }

    /// <summary>A copy of the captured lines.</summary>
    public List<string> Lines
    {
        get { lock (_lines) return new List<string>(_lines); }
    }

    /// <summary>Whether output was cut.</summary>
    public bool Truncated
    {
        get { lock (_lines) return _truncated; }
    }

    public void Append(string line)
    {
        lock (_lines)
        {
            if (_truncated) return;
            int remaining = _maxChars - _chars;
            if (_lines.Count >= _maxLines || remaining <= 0)
            {
                _lines.Add(TruncatedMarker);
                _truncated = true;
                return;
            }
            line = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(line, remaining);
            _lines.Add(line);
            _chars += line.Length;
        }
    }

    public override string ToString()
    {
        lock (_lines) return string.Join("\n", _lines);
    }
}
