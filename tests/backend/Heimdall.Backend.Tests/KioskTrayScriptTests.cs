using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The Windows tray scripts (<c>infra/windows/tray</c>) open the agent's visible kiosk window in the operator's
/// session. There is no PowerShell on the build host, so these tests pin the scripts' text: what they trust, what they
/// send and how they quote. The scripts themselves (Windows PowerShell 5.1, Get-NetTCPConnection, the CIM service
/// query, Start-Process) run only on Windows and are not exercised here.
/// </summary>
public class KioskTrayScriptTests
{
    private const string Terminal = "Start-HeimdallTerminal.ps1";
    private const string Runner = "HeimdallTrayRunner.ps1";

    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "infra", "windows"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Script(string name) => File.ReadAllText(Path.Combine(RepoRoot(), "infra", "windows", "tray", name));

    /// <summary>The script without its comments (<c>&lt;# ... #&gt;</c> blocks and whole-line <c>#</c> comments).</summary>
    private static string Code(string name)
    {
        string withoutBlocks = Regex.Replace(Script(name), "<#.*?#>", string.Empty, RegexOptions.Singleline);
        return string.Join('\n', withoutBlocks.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
    }

    /// <summary>A function's text, from <c>function Name</c> to the first line that is only <c>}</c>.</summary>
    private static string Function(string code, string name)
    {
        var match = Regex.Match(code, $@"^function {Regex.Escape(name)}\b.*?^\}}", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(match.Success, $"function {name} not found");
        return match.Value;
    }

    // ---------------------------------------------------------------- the agent's launch spec (review plugins-09)

    [Theory]
    [InlineData(Terminal)]
    [InlineData(Runner)]
    public void LaunchSpec_IsRequestedWithoutTheLocalApiKey(string name)
    {
        var requests = Code(name).Split('\n').Where(line => line.Contains("/api/kiosk/launch-spec", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(requests);
        Assert.All(requests, line =>
        {
            Assert.DoesNotContain("-Headers", line, StringComparison.Ordinal);
            Assert.DoesNotContain("Local-Key", line, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(Terminal, "if ($spec -and -not (Test-AgentListener $AgentUrl $AgentServiceName)) {")]
    [InlineData(Runner, "if (-not (Test-AgentListener $agentUrl \"HeimdallAgent\")) { return $null }")]
    public void LaunchSpec_IsUsedOnlyWhenTheAgentServiceAloneHoldsItsPort(string name, string guard)
    {
        // While the agent is stopped any local user could listen on 127.0.0.1:5998 and hand out a program to start.
        string code = Code(name);
        string check = Function(code, "Test-AgentListener");
        Assert.Contains("Get-CimInstance -ClassName Win32_Service -Filter \"Name='$ServiceName'\"", check);
        Assert.Contains("if (-not $service -or -not $service.ProcessId) { return $false }", check);
        Assert.Contains("Get-NetTCPConnection -State Listen -LocalPort $port", check);
        Assert.Contains("Select-Object -ExpandProperty OwningProcess -Unique", check);
        // Every listener on the port: a squatter on 127.0.0.1 next to the agent's 0.0.0.0 binding counts too.
        Assert.Contains("$owners.Count -gt 0 -and @($owners | Where-Object { $_ -ne $service.ProcessId }).Count -eq 0", check);
        Assert.Contains("} catch {\n        return $false", check); // no service, no listener, no cmdlet: not trusted

        int guardAt = code.IndexOf(guard, StringComparison.Ordinal);
        Assert.True(guardAt > code.IndexOf("/api/kiosk/launch-spec", StringComparison.Ordinal), "the spec is checked after it is fetched");
    }

    [Fact]
    public void BothScripts_CheckTheListenerTheSameWay() =>
        Assert.Equal(Function(Code(Terminal), "Test-AgentListener"), Function(Code(Runner), "Test-AgentListener"));

    [Fact]
    public void Terminal_ReadsTheSpecOnlyAfterTheListenerCheck()
    {
        string code = Code(Terminal);
        int guard = code.IndexOf("Test-AgentListener $AgentUrl $AgentServiceName", StringComparison.Ordinal);
        Assert.True(guard > 0);
        foreach (string use in new[] { "$spec.enabled", "$spec.mode", "$spec.problems", "$spec.browserPath", "$spec.arguments", "$spec.devToolsPort" }
                     .Where(u => code.Contains(u, StringComparison.Ordinal)))
        {
            Assert.True(code.IndexOf(use, StringComparison.Ordinal) > guard, $"{use} is read before the listener check");
        }
    }

    [Fact]
    public void Terminal_StartsTheSpecsBrowserOnlyWhenItIsEdgeOrChromeUnderProgramFiles()
    {
        string code = Code(Terminal);
        string trusted = Function(code, "Test-TrustedBrowserPath");
        Assert.Contains("try { $full = [IO.Path]::GetFullPath($Path) } catch { return $false }", trusted); // '..' cannot leave Program Files
        Assert.Contains("@('msedge.exe', 'chrome.exe') -notcontains [IO.Path]::GetFileName($full)", trusted);
        Assert.Contains("foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}))", trusted);
        Assert.Contains("$full.StartsWith($root.TrimEnd('\\') + '\\', [StringComparison]::OrdinalIgnoreCase)", trusted);

        // The spec's browser is taken only through that check; otherwise the script's own Find-Browser list.
        var fromSpec = Regex.Matches(code, @"\$BrowserPath\s*=\s*\$spec\.\w+").Select(m => m.Value).ToList();
        Assert.Equal(new[] { "$BrowserPath = $spec.browserPath" }, fromSpec);
        Assert.Contains("if (Test-TrustedBrowserPath $spec.browserPath) { $BrowserPath = $spec.browserPath }", code);
        Assert.Contains("if (-not $BrowserPath) { $BrowserPath = Find-Browser }", code);
    }

    // ---------------------------------------------------------------- the token (review plugins-06)

    /// <summary>The branch that starts the agent's spec: from <c>if ($spec) {</c> to the standalone branch's <c>} else {</c>.</summary>
    private static string SpecBranch(string code)
    {
        var match = Regex.Match(code, @"^if \(\$spec\) \{.*?^\} else \{", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(match.Success, "spec branch not found");
        return match.Value;
    }

    [Fact]
    public void AgentHandOff_PutsNoTokenOfItsOwnOnTheBrowserCommandLine()
    {
        // The token reaches the window only through the agent's DevTools navigation; a token of the operator's
        // session alone used to be appended as &token= to the spec's terminal URL.
        string code = Code(Terminal);
        string branch = SpecBranch(code);
        Assert.DoesNotContain("token=", branch, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EscapeDataString", branch, StringComparison.Ordinal);
        Assert.DoesNotContain("$Token.", branch, StringComparison.Ordinal); // its value is not read there
        Assert.Contains("if (-not (Get-SpecValue $spec 'agentNavigates') -and -not [string]::IsNullOrWhiteSpace($Token)) {", branch);
        // Only the standalone branch (no agent, -NoAgent) still puts -Token into its URL.
        string standalone = code[(code.IndexOf(branch, StringComparison.Ordinal) + branch.Length)..];
        Assert.Contains("$query += 'token=' + [uri]::EscapeDataString($Token.Trim())", standalone);
    }

    [Fact]
    public void Header_DescribesTheHandOffAsTokenFree()
    {
        string header = Regex.Match(Script(Terminal), "<#.*?#>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("present the local API key", header, StringComparison.Ordinal);
        Assert.Contains("The spec never carries the workstation token, and this script\n    adds none to it", header);
    }

    [Fact]
    public void Header_SaysThePageSendsTheTokenInAHeader_NotInTheQuery()
    {
        // F1 follow-up: /api/terminal/* ignores ?token= outside dev mode; the page sends X-Terminal-Token.
        string header = Regex.Match(Script(Terminal), "<#.*?#>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("forwards it to /api/terminal/*", header, StringComparison.Ordinal);
        Assert.Contains("in the X-Terminal-Token header; the API ignores ?token= outside dev mode.", header);
        Assert.Contains("removes it from the address bar", header);
    }

    // ---------------------------------------------------------------- quoting (review plugins-07)

    [Theory]
    [InlineData(@"--disk-cache-dir=C:\Kiosk Cache\")]                  // the trailing '\' escaped the closing quote
    [InlineData(@"--foo=x\"" --load-extension=C:\evil")]                // '\"' ended the argument early: a second switch
    [InlineData(@"--user-data-dir=C:\Users\op\AppData\Local\Heimdall\Terminal Browser\")]
    [InlineData(@"say ""hi""")]
    [InlineData(@"two\\ backslashes\\")]
    [InlineData(@"C:\no-space\")]                                      // no space: passed as it is
    [InlineData("https://heimdall.plant.local/terminal/machine/OP10?overlay=1")]
    [InlineData("")]
    public void ConvertToArgument_QuotesLikeTheAgentsCommandLine_AndParsesBackToOneArgument(string value)
    {
        string function = Function(Code(Terminal), "ConvertTo-Argument");
        Assert.Contains("if ($value.Length -gt 0 -and $value -notmatch '[\\s\"]') { return $value }", function);
        var replaces = Regex.Matches(function, @"-replace '([^']*)', '([^']*)'").Select(m => (Pattern: m.Groups[1].Value, Replacement: m.Groups[2].Value)).ToList();
        Assert.Equal(2, replaces.Count);

        // The script's quoting, applied as PowerShell's -replace applies it (.NET regex, case-insensitive).
        string quoted = value.Length > 0 && !Regex.IsMatch(value, "[\\s\"]")
            ? value
            : "\"" + replaces.Aggregate(value, (text, r) => Regex.Replace(text, r.Pattern, r.Replacement, RegexOptions.IgnoreCase)) + "\"";

#pragma warning disable CA1416 // BuildCommandLine is pure string handling
        Assert.Equal(Heimdall.Agent.Daemon.Infrastructure.Plugins.WindowsServiceAccountProcess.BuildCommandLine("msedge.exe", new[] { value }), "msedge.exe " + quoted);
#pragma warning restore CA1416
        Assert.Equal(new[] { value, "--next" }, CommandLineToArgv(quoted + " --next"));
    }

    [Fact]
    public void ProfileAndUrlArguments_AreQuotedByConvertToArgument_NotByHand()
    {
        string code = Code(Terminal);
        Assert.DoesNotContain("--user-data-dir=`\"", code, StringComparison.Ordinal); // a trailing '\' in -UserDataDir broke it
        Assert.Equal(2, Regex.Matches(code, Regex.Escape("ConvertTo-Argument \"--user-data-dir=$UserDataDir\"")).Count);
        Assert.Contains("$browserArgs += (ConvertTo-Argument \"--app=$url\")", code);
        Assert.Contains("$browserArgs += (ConvertTo-Argument $url)", code);
        Assert.Contains("$browserArgs += @($specArgs | ForEach-Object { ConvertTo-Argument $_ })", code);
    }

    /// <summary>The arguments after the program name, split by the CommandLineToArgvW rules.</summary>
    private static List<string> CommandLineToArgv(string commandLine)
    {
        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, started = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int count = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { count++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    // 2n backslashes and a quote: n backslashes, the quote delimits; 2n+1: n backslashes and a literal quote.
                    current.Append('\\', count / 2);
                    if (count % 2 == 1) current.Append('"');
                    else quoted = !quoted;
                }
                else
                {
                    current.Append('\\', count); // backslashes not before a quote are literal
                    i--;
                }
                started = true;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if ((c == ' ' || c == '\t') && !quoted)
            {
                if (started) arguments.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }
        if (started) arguments.Add(current.ToString());
        return arguments;
    }

    // ---------------------------------------------------------------- the runner's status and the local API key (review docs-12)

    [Fact]
    public void Runner_TooltipAndBalloon_ComeFromTheAgentStatus()
    {
        // The tooltip was the fixed text "ADS: 48898 RUN | OPC: Connected" and the start-up balloon always announced an
        // ADS simulation and an OPC client: also on release agents, which have neither, and while the agent was stopped.
        string code = Code(Runner);
        foreach (string invented in new[] { "48898 RUN", "OPC: Connected", "simulation & OPC client active" })
            Assert.DoesNotContain(invented, code, StringComparison.Ordinal);

        // One place sets the tooltip, within the 63 characters .NET Framework accepts.
        Assert.Single(Regex.Matches(code, @"\$notifyIcon\.Text\s*="));
        string setText = Function(code, "Set-TrayText");
        Assert.Contains("if ($Text.Length -gt 63) { $Text = $Text.Substring(0, 60) + \"...\" }", setText);
        Assert.Contains("$notifyIcon.Text = $Text", setText);

        // The status comes from GET /api/status, which needs no key; "Agent not reachable" when it does not answer.
        string getStatus = Function(code, "Get-AgentStatus");
        Assert.Contains("Invoke-RestMethod -Uri \"$agentUrl/api/status\" -TimeoutSec 2", getStatus);
        Assert.Contains("catch { return $null }", getStatus);
        Assert.DoesNotContain("-Headers", getStatus);
        Assert.Contains("if (-not $Status) { return @(\"Agent not reachable\") }", Function(code, "Get-AgentStatusLines"));

        string update = Function(code, "Update-AgentStatus");
        Assert.Contains("$status = Get-AgentStatus", update);
        Assert.Contains("Set-TrayText (\"Heimdall Agent`n\" + ((Get-AgentStatusLines $status) -join \"`n\"))", update);

        // Refreshed on a timer; the start-up balloon says what the status says, or that the agent does not answer.
        Assert.Contains("$statusTimer.add_Tick({ Update-AgentStatus | Out-Null })", code);
        Assert.Contains("$statusTimer.Start()", code);
        int start = code.IndexOf("$startStatus = Update-AgentStatus", StringComparison.Ordinal);
        Assert.True(start > 0);
        string startUp = code[start..];
        Assert.Contains("(Get-AgentStatusLines $startStatus -Long)", startUp);
        Assert.Contains("The agent does not answer on $agentUrl", startUp);
    }

    [Fact]
    public void Runner_ShowsTheAdsToggle_OnlyWhileTheStatusReportsTheSimulation()
    {
        // POST /api/ads/toggle exists only in dev builds running the ADS simulation; /api/status then has an "ads" section.
        string code = Code(Runner);
        Assert.Contains("$itemAds.Visible = $false", code);
        Assert.Contains("$itemAds.Visible = [bool]($status -and $status.ads)", Function(code, "Update-AgentStatus"));
        Assert.Contains("if ($Status.ads) {", Function(code, "Get-AgentStatusLines"));
        Assert.DoesNotContain("Restart Agent Service", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Runner_SendsTheLocalApiKey_OnlyToTheAgentService()
    {
        // Trigger report, ADS toggle and terminal reload sent X-Heimdall-Local-Key to whatever listened on
        // 127.0.0.1:5998 (review tray-runner-key-gate): while the agent is stopped any local user could listen there.
        string code = Code(Runner);
        string action = Function(code, "Invoke-AgentAction");
        int check = action.IndexOf("if (-not (Test-AgentListener $agentUrl \"HeimdallAgent\")) {", StringComparison.Ordinal);
        int key = action.IndexOf("Get-LocalApiHeaders", StringComparison.Ordinal);
        Assert.True(check >= 0 && key > check, "the listener is checked before the key is read and sent");
        Assert.Contains("throw", action[check..key], StringComparison.Ordinal);

        // The key is read and sent nowhere else.
        string elsewhere = code.Replace(action, string.Empty, StringComparison.Ordinal)
            .Replace(Function(code, "Get-LocalApiHeaders"), string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("Get-LocalApiHeaders", elsewhere, StringComparison.Ordinal);
        Assert.DoesNotContain("-Headers", elsewhere, StringComparison.Ordinal);
        Assert.DoesNotContain("Local-Key", elsewhere, StringComparison.Ordinal);
        foreach (string route in new[] { "/api/trigger-report", "/api/ads/toggle", "/api/plugins/heimdall.kiosk-browser/actions/reload" })
            Assert.Contains($"Invoke-AgentAction \"{route}\"", code, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- Windows PowerShell 5.1

    [Theory]
    [InlineData(Terminal)]
    [InlineData(Runner)]
    public void Scripts_StayAscii_AndFreeOfPowerShell7OnlySyntax(string name)
    {
        // Windows PowerShell 5.1 reads a script without BOM in the ANSI code page.
        Assert.True(Script(name).All(c => c < 128), $"{name} is not plain ASCII");
        string code = Code(name);
        foreach (string token in new[] { "??", "?.", "&&", "||", "-Parallel", "-AsHashtable", "-SkipCertificateCheck" })
            Assert.DoesNotContain(token, code, StringComparison.Ordinal);
    }
}
