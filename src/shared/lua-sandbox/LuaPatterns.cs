namespace Heimdall.Lua.Sandbox;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MoonSharp.Interpreter;

/// <summary>
/// <c>string.find</c>, <c>string.match</c>, <c>string.gmatch</c> and <c>string.gsub</c> of the sandbox: Lua 5.2's pattern
/// matcher (<c>lstrlib.c</c>), ported so that it can be governed. MoonSharp's own matcher runs inside one CLR call the
/// instruction guard cannot interrupt: a backtracking pattern (<c>string.rep('a*', 30) .. 'b'</c> against a few thousand
/// characters) spins for hours, and a thread the host abandoned keeps spinning (security review r8 F3); its
/// <c>gsub</c> builds a result of any size before the memory budget is looked at (F2). This matcher
/// <list type="bullet">
/// <item>calls <see cref="LuaSandboxGuard.Checkpoint"/> every <see cref="CheckpointSteps"/> steps, so the call ends at its
/// time budget, on cancellation, and as soon as the host abandons it (<see cref="LuaSandboxGuard.Abort"/>);</item>
/// <item>refuses a <c>gsub</c> result longer than the subject plus <see cref="LuaSandboxOptions.MaxStringLength"/>
/// characters before it is built.</item>
/// </list>
/// The semantics are Lua 5.2's (the dialect MoonSharp implements), on UTF-16 code units as MoonSharp's strings are,
/// with MoonSharp's character classes (.NET char categories).
/// </summary>
public static class LuaPatterns
{
    /// <summary>Steps (matcher calls and loop iterations) between two budget checks.</summary>
    public const int CheckpointSteps = 1024;

    /// <summary>Without a guard (a host that never attaches one) a single call stops after this many steps.</summary>
    public const long UnguardedStepLimit = 50_000_000;

    private const int MaxCaptures = 32;
    private const int MaxMatchDepth = 200;
    private const int CapUnfinished = -1;
    private const int CapPosition = -2;
    private const char Esc = '%';
    private const string Specials = "^$*+?.([%-";

    /// <summary>Replaces <c>find</c>, <c>match</c>, <c>gmatch</c> and <c>gsub</c> of <paramref name="stringLib"/>.</summary>
    public static void Install(Table stringLib, LuaSandboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(stringLib);
        ArgumentNullException.ThrowIfNull(options);
        int maxGrowth = options.MaxStringLength;
        stringLib["find"] = DynValue.NewCallback((ctx, args) => FindAux(ctx, args, find: true), "find");
        stringLib["match"] = DynValue.NewCallback((ctx, args) => FindAux(ctx, args, find: false), "match");
        stringLib["gmatch"] = DynValue.NewCallback(GMatch, "gmatch");
        stringLib["gsub"] = DynValue.NewCallback((ctx, args) => GSub(ctx, args, maxGrowth), "gsub");
    }

    // ------------------------------------------------------------------ the library functions

    private static DynValue FindAux(ScriptExecutionContext ctx, CallbackArguments args, bool find)
    {
        string name = find ? "find" : "match";
        string s = CheckString(args, 0, name);
        string p = CheckString(args, 1, name);
        long init = PosRelat(OptInteger(args, 2, name, 1), s.Length);
        if (init < 1) init = 1;
        else if (init > s.Length + 1) return DynValue.Nil;

        if (find && ((args.Count > 3 && args[3].CastToBool()) || NoSpecials(p)))
        {
            int at = s.IndexOf(p, (int)init - 1, StringComparison.Ordinal);
            if (at < 0) return DynValue.Nil;
            return DynValue.NewTuple(DynValue.NewNumber(at + 1), DynValue.NewNumber(at + p.Length));
        }

        var ms = new MatchState(s, p, Steps.For(ctx));
        int s1 = (int)init - 1;
        int pStart = 0;
        bool anchor = p.Length > 0 && p[0] == '^';
        if (anchor) pStart = 1;
        do
        {
            ms.Reset();
            int res = ms.Match(s1, pStart);
            if (res >= 0)
            {
                if (find)
                {
                    var values = new List<DynValue> { DynValue.NewNumber(s1 + 1), DynValue.NewNumber(res) };
                    ms.PushCaptures(values, -1, 0);
                    return DynValue.NewTuple(values.ToArray());
                }
                var captures = new List<DynValue>();
                ms.PushCaptures(captures, s1, res);
                return Tuple(captures);
            }
        }
        while (s1++ < s.Length && !anchor);
        return DynValue.Nil;
    }

    private static DynValue GMatch(ScriptExecutionContext ctx, CallbackArguments args)
    {
        string s = CheckString(args, 0, "gmatch");
        string p = CheckString(args, 1, "gmatch");
        int position = 0;
        return DynValue.NewCallback((innerCtx, _) =>
        {
            var ms = new MatchState(s, p, Steps.For(innerCtx));
            for (int src = position; src <= s.Length; src++)
            {
                ms.Reset();
                int e = ms.Match(src, 0);
                if (e >= 0)
                {
                    position = e == src ? e + 1 : e;   // an empty match moves on at least one position
                    var captures = new List<DynValue>();
                    ms.PushCaptures(captures, src, e);
                    return Tuple(captures);
                }
            }
            position = s.Length + 1;
            return DynValue.Nil;
        }, "gmatch_iterator");
    }

    private static DynValue GSub(ScriptExecutionContext ctx, CallbackArguments args, int maxGrowth)
    {
        string src = CheckString(args, 0, "gsub");
        string p = CheckString(args, 1, "gsub");
        var repl = args.Count > 2 ? args[2] : DynValue.Nil;
        if (repl.Type is not (DataType.Number or DataType.String or DataType.Function or DataType.ClrFunction or DataType.Table))
            throw new ScriptRuntimeException($"bad argument #3 to 'gsub' (string/function/table expected, got {TypeName(repl)})");
        string? replText = repl.Type is DataType.String or DataType.Number ? repl.CastToString() : null;
        long maxReplacements = OptInteger(args, 3, "gsub", (long)src.Length + 1);
        long maxLength = (long)src.Length + maxGrowth;

        var steps = Steps.For(ctx);
        var ms = new MatchState(src, p, steps);
        bool anchor = p.Length > 0 && p[0] == '^';
        int pStart = anchor ? 1 : 0;
        var b = new StringBuilder();
        int s = 0;
        long n = 0;

        void Add(string text) => AddSpan(text.AsSpan());

        void AddSpan(ReadOnlySpan<char> text)
        {
            if (b.Length + (long)text.Length > maxLength)
                throw new ScriptRuntimeException(string.Create(CultureInfo.InvariantCulture,
                    $"string.gsub result exceeds the subject's length plus {maxGrowth} characters."));
            b.Append(text);
        }

        while (n < maxReplacements)
        {
            ms.Reset();
            int e = ms.Match(s, pStart);
            if (e >= 0)
            {
                n++;
                AddValue(ctx, ms, repl, replText, s, e, Add, steps);
            }
            if (e >= 0 && e > s) s = e;
            else if (s < src.Length) AddSpan(src.AsSpan(s++, 1));
            else break;
            if (anchor) break;
        }
        AddSpan(src.AsSpan(s));
        return DynValue.NewTuple(DynValue.NewString(b.ToString()), DynValue.NewNumber(n));
    }

    private static void AddValue(ScriptExecutionContext ctx, MatchState ms, DynValue repl, string? replText, int s, int e, Action<string> add, Steps steps)
    {
        if (replText != null)
        {
            AddReplacementString(ms, replText, s, e, add);
            return;
        }
        DynValue value;
        if (repl.Type == DataType.Table)
        {
            var key = new List<DynValue>();
            ms.PushOneCapture(key, 0, s, e);
            value = repl.Table.Get(key[0]);
        }
        else
        {
            var captures = new List<DynValue>();
            ms.PushCaptures(captures, s, e);
            // A function replacement runs Lua from this CLR frame: under the guard, counted against the callback depth.
            var guard = steps.Guard ?? throw new InvalidOperationException("Sandbox guard missing.");
            using (guard.EnterCallback())
            {
                value = ctx.GetScript().Call(repl, captures.ToArray());
            }
            if (value.Type == DataType.Tuple) value = value.Tuple is { Length: > 0 } tuple ? tuple[0] : DynValue.Nil;
        }
        if (!value.CastToBool())
        {
            add(ms.Source.Substring(s, e - s));   // false / nil: keep the original match
            return;
        }
        if (value.Type is not (DataType.String or DataType.Number))
            throw new ScriptRuntimeException($"invalid replacement value (a {TypeName(value)})");
        add(value.CastToString());
    }

    private static void AddReplacementString(MatchState ms, string news, int s, int e, Action<string> add)
    {
        int start = 0;
        for (int i = 0; i < news.Length; i++)
        {
            if (news[i] != Esc) continue;
            if (i > start) add(news[start..i]);
            i++;
            char c = i < news.Length ? news[i] : '\0';
            if (!IsDigit(c))
            {
                if (c != Esc) throw new ScriptRuntimeException("invalid use of '%' in replacement string");
                add("%");
            }
            else if (c == '0')
            {
                add(ms.Source.Substring(s, e - s));
            }
            else
            {
                var capture = new List<DynValue>();
                ms.PushOneCapture(capture, c - '1', s, e);
                add(capture[0].CastToString());
            }
            start = i + 1;
        }
        if (start < news.Length) add(news[start..]);
    }

    // ------------------------------------------------------------------ helpers

    private static DynValue Tuple(List<DynValue> values) =>
        values.Count == 1 ? values[0] : DynValue.NewTuple(values.ToArray());

    private static string TypeName(DynValue value) => value.Type switch
    {
        DataType.ClrFunction => "function",
        DataType.Void => "no value",
        _ => value.Type.ToLuaTypeString()
    };

    private static string CheckString(CallbackArguments args, int index, string function)
    {
        var value = index < args.Count ? args[index] : DynValue.Void;
        if (value.Type == DataType.String) return value.String;
        if (value.Type == DataType.Number) return value.CastToString();
        throw new ScriptRuntimeException($"bad argument #{index + 1} to '{function}' (string expected, got {TypeName(value)})");
    }

    private static long OptInteger(CallbackArguments args, int index, string function, long fallback)
    {
        if (index >= args.Count || args[index].IsNil()) return fallback;
        double? number = args[index].CastToNumber();
        if (number is not { } n || double.IsNaN(n))
            throw new ScriptRuntimeException($"bad argument #{index + 1} to '{function}' (number expected, got {TypeName(args[index])})");
        if (n >= long.MaxValue) return long.MaxValue;
        if (n <= long.MinValue) return long.MinValue;
        return (long)n;
    }

    private static long PosRelat(long pos, int length) =>
        pos >= 0 ? pos : -pos > length ? 0 : length + pos + 1;

    private static bool NoSpecials(string p) => p.IndexOfAny(Specials.ToCharArray()) < 0;

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    // Character classes as MoonSharp answers them (.NET's char categories, so 'é' is a letter and '=' is not
    // punctuation): the same results scripts got before this matcher replaced MoonSharp's (LuaSandboxBoundsTests).
    private static bool IsAlpha(int c) => char.IsLetter((char)c);
    private static bool IsLower(int c) => char.IsLower((char)c);
    private static bool IsUpper(int c) => char.IsUpper((char)c);
    private static bool IsCntrl(int c) => char.IsControl((char)c);
    private static bool IsSpace(int c) => char.IsWhiteSpace((char)c);
    private static bool IsPunct(int c) => char.IsPunctuation((char)c);
    private static bool IsXDigit(int c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
    private static bool IsGraph(int c) => !char.IsControl((char)c) && !char.IsWhiteSpace((char)c);

    private static bool MatchClass(int c, int cl)
    {
        bool res;
        switch (char.ToLowerInvariant((char)cl))
        {
            case 'a': res = IsAlpha(c); break;
            case 'c': res = IsCntrl(c); break;
            case 'd': res = char.IsDigit((char)c); break;
            case 'g': res = IsGraph(c); break;
            case 'l': res = IsLower(c); break;
            case 'p': res = IsPunct(c); break;
            case 's': res = IsSpace(c); break;
            case 'u': res = IsUpper(c); break;
            case 'w': res = char.IsLetterOrDigit((char)c); break;
            case 'x': res = IsXDigit(c); break;
            case 'z': res = c == 0; break;
            default: return cl == c;
        }
        if (cl is >= 'A' and <= 'Z') res = !res;
        return res;
    }

    /// <summary>Counts steps and asks the guard every <see cref="CheckpointSteps"/>.</summary>
    private sealed class Steps
    {
        private long _count;

        private Steps(LuaSandboxGuard? guard) => Guard = guard;

        public LuaSandboxGuard? Guard { get; }

        public static Steps For(ScriptExecutionContext ctx) => new(LuaSandboxGuard.For(ctx.GetScript()));

        public void Step()
        {
            if ((++_count % CheckpointSteps) != 0) return;
            if (Guard != null) Guard.Checkpoint();
            else if (_count > UnguardedStepLimit) throw new ScriptRuntimeException("pattern too complex (step limit)");
        }
    }

    /// <summary>Lua 5.2's <c>MatchState</c> and matcher; indices instead of pointers, -1 = no match (NULL).</summary>
    private sealed class MatchState
    {
        private readonly string _p;
        private readonly Steps _steps;
        private readonly int[] _captureInit = new int[MaxCaptures];
        private readonly int[] _captureLen = new int[MaxCaptures];
        private int _level;
        private int _matchDepth;

        public MatchState(string source, string pattern, Steps steps)
        {
            Source = source;
            _p = pattern;
            _steps = steps;
        }

        public string Source { get; }

        public void Reset()
        {
            _level = 0;
            _matchDepth = MaxMatchDepth;
        }

        private char S(int i) => i < Source.Length ? Source[i] : '\0';
        private char P(int i) => i < _p.Length ? _p[i] : '\0';

        private int CheckCapture(int l)
        {
            l -= '1';
            if (l < 0 || l >= _level || _captureLen[l] == CapUnfinished)
                throw new ScriptRuntimeException(string.Create(CultureInfo.InvariantCulture, $"invalid capture index %{l + 1}"));
            return l;
        }

        private int CaptureToClose()
        {
            int level = _level;
            for (level--; level >= 0; level--)
            {
                if (_captureLen[level] == CapUnfinished) return level;
            }
            throw new ScriptRuntimeException("invalid pattern capture");
        }

        private int ClassEnd(int p)
        {
            char c = P(p++);
            if (c == Esc)
            {
                if (p >= _p.Length) throw new ScriptRuntimeException("malformed pattern (ends with '%')");
                return p + 1;
            }
            if (c == '[')
            {
                if (P(p) == '^') p++;
                do
                {
                    if (p >= _p.Length) throw new ScriptRuntimeException("malformed pattern (missing ']')");
                    _steps.Step();
                    if (P(p++) == Esc && p < _p.Length) p++;
                }
                while (P(p) != ']');
                return p + 1;
            }
            return p;
        }

        private bool MatchBracketClass(int c, int p, int ec)
        {
            bool sig = true;
            if (P(p + 1) == '^')
            {
                sig = false;
                p++;
            }
            while (++p < ec)
            {
                if (P(p) == Esc)
                {
                    p++;
                    if (MatchClass(c, P(p))) return sig;
                }
                else if (P(p + 1) == '-' && p + 2 < ec)
                {
                    p += 2;
                    if (P(p - 2) <= c && c <= P(p)) return sig;
                }
                else if (P(p) == c)
                {
                    return sig;
                }
            }
            return !sig;
        }

        private bool SingleMatch(int s, int p, int ep)
        {
            if (s >= Source.Length) return false;
            int c = Source[s];
            return P(p) switch
            {
                '.' => true,
                Esc => MatchClass(c, P(p + 1)),
                '[' => MatchBracketClass(c, p, ep - 1),
                _ => P(p) == c
            };
        }

        private int MatchBalance(int s, int p)
        {
            if (p >= _p.Length - 1) throw new ScriptRuntimeException("malformed pattern (missing arguments to '%b')");
            if (s >= Source.Length || Source[s] != P(p)) return -1;
            char b = P(p);
            char e = P(p + 1);
            int cont = 1;
            while (++s < Source.Length)
            {
                _steps.Step();
                if (Source[s] == e)
                {
                    if (--cont == 0) return s + 1;
                }
                else if (Source[s] == b)
                {
                    cont++;
                }
            }
            return -1;
        }

        private int MaxExpand(int s, int p, int ep)
        {
            int i = 0;
            while (SingleMatch(s + i, p, ep))
            {
                _steps.Step();
                i++;
            }
            while (i >= 0)
            {
                int res = Match(s + i, ep + 1);
                if (res >= 0) return res;
                i--;
            }
            return -1;
        }

        private int MinExpand(int s, int p, int ep)
        {
            for (; ; )
            {
                int res = Match(s, ep + 1);
                if (res >= 0) return res;
                if (SingleMatch(s, p, ep)) s++;
                else return -1;
            }
        }

        private int StartCapture(int s, int p, int what)
        {
            int level = _level;
            if (level >= MaxCaptures) throw new ScriptRuntimeException("too many captures");
            _captureInit[level] = s;
            _captureLen[level] = what;
            _level = level + 1;
            int res = Match(s, p);
            if (res < 0) _level--;
            return res;
        }

        private int EndCapture(int s, int p)
        {
            int l = CaptureToClose();
            _captureLen[l] = s - _captureInit[l];
            int res = Match(s, p);
            if (res < 0) _captureLen[l] = CapUnfinished;
            return res;
        }

        private int MatchCapture(int s, int l)
        {
            l = CheckCapture(l);
            int len = _captureLen[l];
            // A position capture '()' has no text: Lua 5.2 compares (size_t)-2 characters there, which never fits, so
            // '%n' of it does not match (security review r9 R1: the negative length threw ArgumentOutOfRangeException).
            if (len < 0) return -1;
            if (Source.Length - s >= len && string.CompareOrdinal(Source, _captureInit[l], Source, s, len) == 0) return s + len;
            return -1;
        }

        /// <summary>Lua 5.2's <c>match</c>: the end of the match of <c>p</c> at <c>s</c>, or -1.</summary>
        public int Match(int s, int p)
        {
            _steps.Step();
            if (_matchDepth-- == 0) throw new ScriptRuntimeException("pattern too complex");
            while (true)
            {
                if (p >= _p.Length) break;
                bool dflt = false;
                switch (_p[p])
                {
                    case '(':
                        s = P(p + 1) == ')' ? StartCapture(s, p + 2, CapPosition) : StartCapture(s, p + 1, CapUnfinished);
                        break;
                    case ')':
                        s = EndCapture(s, p + 1);
                        break;
                    case '$':
                        if (p + 1 != _p.Length)
                        {
                            dflt = true;
                            break;
                        }
                        s = s == Source.Length ? s : -1;
                        break;
                    case Esc:
                        switch (P(p + 1))
                        {
                            case 'b':
                                s = MatchBalance(s, p + 2);
                                if (s >= 0)
                                {
                                    p += 4;
                                    continue;
                                }
                                break;
                            case 'f':
                                {
                                    p += 2;
                                    if (P(p) != '[') throw new ScriptRuntimeException("missing '[' after '%f' in pattern");
                                    int ep = ClassEnd(p);
                                    char previous = s == 0 ? '\0' : Source[s - 1];
                                    if (!MatchBracketClass(previous, p, ep - 1) && MatchBracketClass(S(s), p, ep - 1))
                                    {
                                        p = ep;
                                        continue;
                                    }
                                    s = -1;
                                    break;
                                }
                            case >= '0' and <= '9':
                                s = MatchCapture(s, P(p + 1));
                                if (s >= 0)
                                {
                                    p += 2;
                                    continue;
                                }
                                break;
                            default:
                                dflt = true;
                                break;
                        }
                        break;
                    default:
                        dflt = true;
                        break;
                }
                if (!dflt) break;

                int end = ClassEnd(p);
                char next = P(end);
                if (!SingleMatch(s, p, end))
                {
                    if (next is '*' or '?' or '-')
                    {
                        p = end + 1;
                        continue;
                    }
                    s = -1;
                    break;
                }
                if (next == '?')
                {
                    int res = Match(s + 1, end + 1);
                    if (res >= 0)
                    {
                        s = res;
                        break;
                    }
                    p = end + 1;
                    continue;
                }
                if (next == '+')
                {
                    s = MaxExpand(s + 1, p, end);
                    break;
                }
                if (next == '*')
                {
                    s = MaxExpand(s, p, end);
                    break;
                }
                if (next == '-')
                {
                    s = MinExpand(s, p, end);
                    break;
                }
                s++;
                p = end;
            }
            _matchDepth++;
            return s;
        }

        /// <summary>Lua's <c>push_onecapture</c>: capture <paramref name="i"/>, the whole match for 0 without captures.</summary>
        public void PushOneCapture(List<DynValue> values, int i, int s, int e)
        {
            if (i >= _level)
            {
                if (i == 0) values.Add(DynValue.NewString(Source.Substring(s, e - s)));
                else throw new ScriptRuntimeException("invalid capture index");
                return;
            }
            int l = _captureLen[i];
            if (l == CapUnfinished) throw new ScriptRuntimeException("unfinished capture");
            values.Add(l == CapPosition
                ? DynValue.NewNumber(_captureInit[i] + 1)
                : DynValue.NewString(Source.Substring(_captureInit[i], l)));
        }

        /// <summary>Lua's <c>push_captures</c>; <paramref name="s"/> = -1 (find) adds no whole match.</summary>
        public void PushCaptures(List<DynValue> values, int s, int e)
        {
            int levels = _level == 0 && s >= 0 ? 1 : _level;
            for (int i = 0; i < levels; i++) PushOneCapture(values, i, s, e);
        }
    }
}
