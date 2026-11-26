namespace Heimdall.Backend.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Lua.Sandbox;
using Heimdall.Shared.Lua.Core;
using MoonSharp.Interpreter;
using Xunit;

/// <summary>
/// Security review r8 F2 / F3: the shared sandbox (backend server scripts and agent Lua plugins) bounds the built-ins that
/// allocate or loop inside one CLR call (<c>table.concat</c>, <c>string.gsub</c>, <c>unpack</c>, <c>string.byte</c>, pattern
/// matching), and its pattern matcher (<see cref="LuaPatterns"/>) gives the results MoonSharp's own matcher gives.
/// </summary>
public class LuaSandboxBoundsTests
{
    private static LuaScriptEngine Engine(TimeSpan? time = null) =>
        new(new InMemoryPlantDataProvider(), new LuaSandboxOptions { MaxExecutionTime = time ?? TimeSpan.FromSeconds(5) });

    // ---------------------------------------------------------------- F2: one call, gigabytes

    [Theory]
    [InlineData("local s = string.rep('a', 1000000) local t = {} for i = 1, 1000 do t[i] = s end return #table.concat(t)", "table.concat")]
    [InlineData("local s = string.rep('a', 1000000) return #table.concat({ s, s }, s)", "table.concat")]
    [InlineData("return #table.concat({}, '', 1, 2^40)", "table.concat")]
    [InlineData("local s = string.rep('a', 1000000) return #string.gsub(s, 'a', s)", "string.gsub")]
    [InlineData("local s = string.rep('a', 100000) local big = string.rep('b', 1000000) return #s:gsub('a', { a = big })", "string.gsub")]
    [InlineData("local s = string.rep('a', 10000) local r = '%0%0%0%0%0%0%0%0%0%0' return #s:gsub('a', r):gsub('a', r):gsub('a', r)", "string.gsub")]
    [InlineData("return select('#', unpack({}, 1, 2^30))", "too many results to unpack")]
    [InlineData("return select('#', table.unpack({}, -2^40, 2^40))", "too many results to unpack")]
    [InlineData("return select('#', string.byte(string.rep('a', 1000000), 1, -1))", "string slice too long")]
    [InlineData("local s = string.rep('a', 1000000) local t = {} for i = 1, 300 do t[i] = s end return #string.format(string.rep('%s', 300), unpack(t))", "string.format")]
    public async Task AllocationBombs_InOneCall_FailBeforeTheyAllocate(string code, string reason)
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await Engine().ExecuteAsync(code);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.False(result.Success);
        Assert.Contains(reason, result.Error, StringComparison.Ordinal);
        // The strings the scripts build themselves (a few MB) are allowed; the bomb's gigabytes are not.
        Assert.True(allocated < 256L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");
    }

    [Fact]
    public async Task Print_OfManyLongArguments_IsCutBeforeItIsBuilt()
    {
        // Security review r9 N1: print appended every argument into one StringBuilder before the output buffer cut it.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await Engine().ExecuteAsync("local s = string.rep('a', 1000000) local t = {} for i = 1, 300 do t[i] = s end print(unpack(t)) return 1");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.True(result.Success, result.Error);
        Assert.True(allocated < 256L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");
    }

    [Theory]
    [InlineData("return #string.format('%5.2f|%s|%d', 3.14159, 'abc', 42)", 12)]
    [InlineData("return #table.concat({ string.rep('a', 400000), string.rep('b', 400000) }, ',')", 800001)]
    [InlineData("local t = {} for i = 1, 1000 do t[i] = i end return #table.concat(t, ',', 10, 20)", 32)]
    [InlineData("return select('#', unpack({ 1, 2, 3 }))", 3)]
    [InlineData("local t = {} for i = 1, 100000 do t[i] = 1 end return select('#', unpack(t))", 100000)]
    [InlineData("return #string.gsub(string.rep('a b ', 200000), ' ', '  ')", 1200000)]   // growth of up to the limit is fine
    [InlineData("return select('#', string.byte('hello', 1, -1))", 5)]
    [InlineData("return string.byte('A')", 65)]
    public async Task OrdinaryUse_StaysAllowed(string code, double expected)
    {
        var result = await Engine().ExecuteAsync(code);
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, Convert.ToDouble(result.ReturnValue, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Concat_KeepsLuaSemantics()
    {
        var result = await Engine().ExecuteAsync("""
            local r = {}
            r[1] = table.concat({ 1, 2.5, 'x' }, '-')
            r[2] = table.concat({ 'a', 'b', 'c' }, ', ', 2)
            r[3] = table.concat({}, 'x')
            r[4] = table.concat({ 'a' }, ',', 3, 2)
            return table.concat(r, '|')
            """);
        Assert.True(result.Success, result.Error);
        Assert.Equal("1-2.5-x|b, c||", result.ReturnValue);
        var bad = await Engine().ExecuteAsync("return table.concat({ 'a', {} })");
        Assert.False(bad.Success);
        Assert.Contains("invalid value (at index 2)", bad.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- F3: backtracking inside one CLR call

    [Theory]
    [InlineData("return string.find(string.rep('a', 5000), string.rep('a*', 30) .. 'b')")]
    [InlineData("return string.match(string.rep('a', 5000), string.rep('a-', 30) .. 'b')")]
    [InlineData("return string.gsub(string.rep('a', 5000), string.rep('a*', 30) .. 'b', '')")]
    [InlineData("for x in string.gmatch(string.rep('a', 5000), string.rep('a*', 30) .. 'b') do end return 1")]
    public async Task ABacktrackingPattern_EndsAtTheTimeBudget(string code)
    {
        var watch = Stopwatch.StartNew();
        var result = await Engine(TimeSpan.FromSeconds(1)).ExecuteAsync(code);
        Assert.False(result.Success);
        Assert.Contains("timed out", result.Error, StringComparison.Ordinal);
        // Ended by the budget inside the match, not abandoned after the grace period (or never).
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2.5), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task AnAbandonedMatch_StopsItsThread()
    {
        var options = new LuaSandboxOptions { MaxExecutionTime = TimeSpan.FromMinutes(10) };
        var script = LuaSandbox.CreateScript(options, _ => { });
        var guard = new LuaSandboxGuard(options, CancellationToken.None);
        guard.Attach(script);
        var running = Task.Run(() =>
        {
            guard.Begin();
            return script.DoString("return string.find(string.rep('a', 5000), string.rep('a*', 30) .. 'b')");
        });
        await Task.Delay(300);
        Assert.False(running.IsCompleted);
        guard.Abort("abandoned by the host");   // what both hosts do when they give a call up
        var finished = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(running, finished);
        var ex = await Assert.ThrowsAsync<LuaSandboxViolationException>(() => running);
        Assert.Contains("abandoned", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GsubCallbacks_StillCountAgainstTheCallbackDepth()
    {
        var result = await Engine().ExecuteAsync("""
            local function f(s) return (string.gsub(s, '.', f)) end
            return f('abc')
            """);
        Assert.False(result.Success);
        Assert.Contains("callback depth", result.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- the matcher gives MoonSharp's results

    private const string Driver = """
        local function ser(...)
          local n = select('#', ...)
          local t = {}
          for i = 1, n do local v = select(i, ...); t[#t + 1] = type(v) .. ':' .. tostring(v) end
          return n .. '|' .. table.concat(t, ',')
        end
        function run(kind, s, p, a, b)
          if kind == 'find' then return ser(string.find(s, p, a, b))
          elseif kind == 'match' then return ser(string.match(s, p, a))
          elseif kind == 'gmatch' then
            local parts = {}
            for x, y in string.gmatch(s, p) do parts[#parts + 1] = ser(x, y); if #parts > 50 then break end end
            return table.concat(parts, ';')
          elseif kind == 'gsub' then return ser(string.gsub(s, p, a, b))
          elseif kind == 'gsubf' then return ser(string.gsub(s, p, function(x, y) return '[' .. tostring(x) .. '|' .. tostring(y) .. ']' end, a))
          elseif kind == 'gsubnil' then return ser(string.gsub(s, p, function(x) if x == 'o' then return nil end return false end))
          elseif kind == 'gsubu' then return ser(string.gsub(s, p, string.upper))
          elseif kind == 'gsubt' then return ser(string.gsub(s, p, { hello = 'HI', world = false, a = 1, l = 'L' }))
          elseif kind == 'method' then return ser(s:find(p))
          end
        end
        """;

    public static readonly string[] Subjects =
    {
        "hello world 123", "  trim me  ", "a,b,,c", "key = value", "x(y(z))w", "THE (quick) fox", "héllo wörld Äß",
        "", "aaa", "tab\there\nnew line", "a.b-c+d*e?f[g]h%i", "THE END.", "\u0001ctl\u007f", "12abc34", "'quoted' and \"double\""
    };

    public static readonly string[] Patterns =
    {
        "%a+", "(%d+)", "^%s*(.-)%s*$", "[%w_]+", "%b()", "%f[%w]%w+", "()a()", "(a*(.)%w(%s*))", "[^,]+", "[a-c]+", "%.", "x*",
        "$", "^", ".-b", "([\"'])(.-)%1", "[%]]", "[]]", "o", "l+", "%s", "%S+", "%u+", "%l+", "%p", "%c", "%x+", "%g+", "%z",
        "%A+", "%W", "[%a%d]+", "[^%s]+", "%d?%d", "a-", "(h)(e)", "[%-+]", "^(%w+)", "(%w+)$", "w..ld", "%%", ".", "[a-]",
        "%", "[a", "(()", "%1", "(a)%2", "%bx", "%f", "%f[%w", "((a)", "a)"
    };

    public static IEnumerable<object?[]> Cases()
    {
        foreach (var s in Subjects)
        {
            foreach (var p in Patterns)
            {
                yield return new object?[] { "find", s, p, null, null };
                yield return new object?[] { "match", s, p, null, null };
                yield return new object?[] { "gmatch", s, p, null, null };
                yield return new object?[] { "gsub", s, p, "<%0>", null };
                yield return new object?[] { "gsubf", s, p, null, null };
            }
            yield return new object?[] { "find", s, "o", 6.0, null };
            yield return new object?[] { "find", s, "o", -3.0, null };
            yield return new object?[] { "find", s, "o", 100.0, null };
            yield return new object?[] { "find", s, "%a", 0.0, null };
            yield return new object?[] { "find", s, "a.b", 1.0, true };
            yield return new object?[] { "find", s, "(", 1.0, true };
            yield return new object?[] { "match", s, "(%w+)", 4.0, null };
            yield return new object?[] { "match", s, "(%w+)", -4.0, null };
            yield return new object?[] { "gsub", s, "(%w+)", "%1-%1", null };
            yield return new object?[] { "gsub", s, "%w", "%%", 2.0 };
            yield return new object?[] { "gsub", s, "(%w)(%w)", "%2%1", null };
            yield return new object?[] { "gsub", s, "%w+", "%2", null };
            yield return new object?[] { "gsub", s, "%w+", "%", null };
            yield return new object?[] { "gsub", s, "%w+", 7.0, null };
            yield return new object?[] { "gsub", s, "", "-", null };
            yield return new object?[] { "gsub", s, "^%s+", "", null };
            yield return new object?[] { "gsub", s, "o", "0", 0.0 };
            yield return new object?[] { "gsubnil", s, "%a", null, null };
            yield return new object?[] { "gsubu", s, "%w+", null, null };
            yield return new object?[] { "gsubt", s, "%a+", null, null };
            yield return new object?[] { "gsubt", s, "%a", null, null };
            yield return new object?[] { "method", s, "o", null, null };
        }
    }

    [Fact]
    public void TheMatcher_GivesMoonSharpsResults()
    {
        var options = new LuaSandboxOptions { MaxExecutionTime = TimeSpan.FromSeconds(30) };
        var sandboxed = LuaSandbox.CreateScript(options, _ => { });
        var guard = new LuaSandboxGuard(options, CancellationToken.None);
        guard.Attach(sandboxed);
        sandboxed.DoString(Driver);
        var reference = new Script(CoreModules.Preset_HardSandbox);   // MoonSharp's own string library
        reference.DoString(Driver);

        static string Outcome(Script script, object?[] c)
        {
            var args = new DynValue[5];
            for (int i = 0; i < 5; i++)
            {
                args[i] = c[i] switch
                {
                    null => DynValue.Nil,
                    string text => DynValue.NewString(text),
                    double number => DynValue.NewNumber(number),
                    bool flag => DynValue.NewBoolean(flag),
                    _ => throw new ArgumentException("case")
                };
            }
            try
            {
                return script.Call(script.Globals.Get("run"), args).ToPrintString();
            }
            catch (ScriptRuntimeException)
            {
                return "error";
            }
        }

        var mismatches = new List<string>();
        int count = 0;
        foreach (var c in Cases())
        {
            count++;
            guard.Begin();
            string ours = Outcome(sandboxed, c);
            string theirs = Outcome(reference, c);
            if (ours != theirs) mismatches.Add($"{c[0]}({Show(c[1])}, {Show(c[2])}, {Show(c[3])}, {Show(c[4])}): sandbox {Show(ours)}, MoonSharp {Show(theirs)}");
        }
        Assert.True(count > 1000);
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.GetRange(0, Math.Min(40, mismatches.Count))) + $"\n({mismatches.Count} of {count})");
    }

    [Theory]
    [InlineData("return string.find('abc', '()%1')", "nil")]
    [InlineData("return string.match('abc', '(a)()%2')", "nil")]
    [InlineData("return (string.gsub('abc', '()%1', 'x'))", "abc")]
    [InlineData("return (string.find('abc', '()b'))", "2")]
    public void BackReference_ToAPositionCapture_DoesNotMatch_AsInLua(string code, string expected)
    {
        // Security review r9 R1: '%1' of a position capture compared a negative length: ArgumentOutOfRangeException, a CLR
        // exception instead of Lua 5.2's no-match.
        var options = new LuaSandboxOptions();
        var script = LuaSandbox.CreateScript(options, _ => { });
        var guard = new LuaSandboxGuard(options, CancellationToken.None);
        guard.Attach(script);
        guard.Begin();
        Assert.Equal(expected, script.DoString(code).ToPrintString());
    }

    [Fact]
    public void RandomCapturePatterns_NeverThrowAClrException_AndGiveMoonSharpsResults()
    {
        // Fuzz-style differential (r9 R1): patterns built from capture forms, back references, anchors, sets and
        // quantifiers. The sandbox's matcher may only end with a Lua error (InterpreterException); where MoonSharp's own
        // matcher ends normally too, both give the same result.
        string[] tokens =
        {
            "(", ")", "()", "%1", "%2", "%3", "%0", "a", "b", ".", "%a", "%w", "*", "-", "+", "?", "[ab]", "[^a]", "[%a]", "%b()",
            "%bab", "%f[a]", "%f[%w]", "^", "$", "%", "[", "]", "%(", "%)"
        };
        const string subjectChars = "ab()a ";
        var random = new Random(20261126);
        var options = new LuaSandboxOptions { MaxExecutionTime = TimeSpan.FromSeconds(30) };
        var sandboxed = LuaSandbox.CreateScript(options, _ => { });
        var guard = new LuaSandboxGuard(options, CancellationToken.None);
        guard.Attach(sandboxed);
        sandboxed.DoString(Driver);
        var reference = new Script(CoreModules.Preset_HardSandbox);
        reference.DoString(Driver);
        string[] kinds = { "find", "match", "gmatch", "gsub", "gsubf" };

        var clrExceptions = new List<string>();
        var mismatches = new List<string>();
        int compared = 0;
        for (int n = 0; n < 6000; n++)
        {
            var pattern = new System.Text.StringBuilder();
            int length = random.Next(1, 8);
            for (int t = 0; t < length; t++) pattern.Append(tokens[random.Next(tokens.Length)]);
            var subject = new System.Text.StringBuilder();
            int subjectLength = random.Next(0, 7);
            for (int c = 0; c < subjectLength; c++) subject.Append(subjectChars[random.Next(subjectChars.Length)]);
            string kind = kinds[random.Next(kinds.Length)];
            var args = new[]
            {
                DynValue.NewString(kind), DynValue.NewString(subject.ToString()), DynValue.NewString(pattern.ToString()),
                kind == "gsub" ? DynValue.NewString("<%1>") : DynValue.Nil, DynValue.Nil
            };
            string label = $"{kind}({Show(subject.ToString())}, {Show(pattern.ToString())})";

            string ours;
            guard.Begin();
            try
            {
                ours = sandboxed.Call(sandboxed.Globals.Get("run"), args).ToPrintString();
            }
            catch (InterpreterException)
            {
                ours = "error";
            }
            catch (Exception ex)
            {
                clrExceptions.Add($"{label}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            string theirs;
            try
            {
                theirs = reference.Call(reference.Globals.Get("run"), args).ToPrintString();
            }
            catch (InterpreterException)
            {
                theirs = "error";
            }
            catch (Exception)
            {
                continue; // MoonSharp's own matcher failed outside Lua: nothing to compare with
            }
            compared++;
            if (ours != theirs) mismatches.Add($"{label}: sandbox {Show(ours)}, MoonSharp {Show(theirs)}");
        }
        Assert.True(clrExceptions.Count == 0, string.Join("\n", clrExceptions.GetRange(0, Math.Min(40, clrExceptions.Count))) + $"\n({clrExceptions.Count})");
        Assert.True(compared > 4000, $"only {compared} cases compared");
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.GetRange(0, Math.Min(40, mismatches.Count))) + $"\n({mismatches.Count} of {compared})");
    }

    private static string Show(object? value) => value switch
    {
        null => "nil",
        string text => "'" + text.Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal) + "'",
        double number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "?"
    };
}
