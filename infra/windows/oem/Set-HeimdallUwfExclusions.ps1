<#
.SYNOPSIS
    Excludes the Heimdall agent's persistent files from the Unified Write Filter (UWF).
.DESCRIPTION
    On a write-filtered Windows device (UWF on Windows IoT Enterprise / LTSC) every write lands in an overlay that is
    discarded at restart. The agent's configuration, state and spool must survive restarts, otherwise the agent loses
    its identity, its local API key, its spool encryption key (records spooled before the restart become unreadable),
    its command replay-protection nonces and every telemetry record spooled while the backend was unreachable.

    Does nothing when UWF is not present (no uwfmgr.exe or no UWF_Filter WMI class). Otherwise adds file exclusions for
      * the configuration directory   (agent.json, agent.json.bak)
      * the state directory           (identity.json, session.json, crash.json, recovery-notices.json, outbox\,
                                       spool.key, local-api.key, extension-api.key, command-nonces.json, plugins\)
      * the spool directory           (telemetry spool records, corrupt\, crash_dumps\)
      * the machine DPAPI master keys (%SystemRoot%\System32\Microsoft\Protect\S-1-5-18; spool.key is DPAPI-wrapped
                                       with machine scope and Windows rotates these keys, so a key created in the
                                       overlay would be lost and spool.key could no longer be unwrapped; skip with
                                       -SkipDpapiKeys)
    and, on a domain-joined device, the registry exclusion of the machine account secret
    (HKLM\SECURITY\Policy\Secrets\$MACHINE.ACC) so a machine password change survives restarts (Microsoft's UWF
    guidance for domain members; needed for AD sign-in and certificate auto-enrolment).

    Exclusions take effect after the next restart. Idempotent: an existing exclusion is reported, not duplicated.
    Run elevated, after the agent is installed.
.EXAMPLE
    .\Set-HeimdallUwfExclusions.ps1 -SpoolDir 'C:\Program Files\Heimdall\Agent\telemetry_spool'
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param (
    [string]$ConfigDir = (Join-Path $env:ProgramData 'Heimdall'),
    [string]$StateDir = $(if ($env:HEIMDALL_STATE_DIR) { $env:HEIMDALL_STATE_DIR } else { Join-Path $env:ProgramData 'Heimdall\state' }),
    [string]$SpoolDir = $(if ($env:HEIMDALL_SPOOL_DIR) { $env:HEIMDALL_SPOOL_DIR } else { 'C:\Program Files\Heimdall\Agent\telemetry_spool' }),
    [switch]$SkipDpapiKeys
)

$ErrorActionPreference = 'Stop'

$uwfmgr = Join-Path $env:SystemRoot 'System32\uwfmgr.exe'
$filter = Get-CimInstance -Namespace 'root\standardcimv2\embedded' -ClassName 'UWF_Filter' -ErrorAction SilentlyContinue
if (-not (Test-Path $uwfmgr) -or -not $filter) {
    Write-Host '[Heimdall] Unified Write Filter not present; no exclusions needed.'
    return
}

$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'UWF exclusions need an elevated PowerShell session (Run as Administrator).'
}

Write-Host "[Heimdall] Unified Write Filter present (enabled: $($filter.CurrentEnabled), next session: $($filter.NextEnabled)); adding exclusions..."

# Directories nested in another excluded directory need no exclusion of their own.
$directories = New-Object System.Collections.Generic.List[string]
foreach ($dir in @($ConfigDir, $StateDir, $SpoolDir)) {
    if ([string]::IsNullOrWhiteSpace($dir)) { continue }
    $full = [System.IO.Path]::GetFullPath($dir).TrimEnd('\')
    if ($directories | Where-Object { $full -eq $_ -or $full.StartsWith($_ + '\', [StringComparison]::OrdinalIgnoreCase) }) { continue }
    $directories.Add($full)
}
if (-not $SkipDpapiKeys) {
    $directories.Add((Join-Path $env:SystemRoot 'System32\Microsoft\Protect\S-1-5-18'))
}

# uwfmgr writes UTF-16; read through the console code page every character is followed by a NUL. Strip them,
# otherwise no existing exclusion is ever recognised.
function Get-UwfOutput([string[]]$Arguments) { ((& $uwfmgr @Arguments 2>$null) -join "`n") -replace "`0", '' }

$existing = Get-UwfOutput @('file', 'get-exclusions')
$failures = 0
foreach ($dir in $directories) {
    if (-not (Test-Path $dir)) {
        if ($PSCmdlet.ShouldProcess($dir, 'Create directory')) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    }
    if ($existing -and $existing.IndexOf($dir, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
        Write-Host "  = $dir (already excluded)"
        continue
    }
    if ($PSCmdlet.ShouldProcess($dir, 'uwfmgr file add-exclusion')) {
        & $uwfmgr file add-exclusion "$dir" | Out-Null
        if ($LASTEXITCODE -eq 0) { Write-Host "  + $dir" } else { Write-Warning "uwfmgr file add-exclusion '$dir' failed ($LASTEXITCODE)"; $failures++ }
    }
}

$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction SilentlyContinue
if ($computer -and $computer.PartOfDomain) {
    $secret = 'HKLM\SECURITY\Policy\Secrets\$MACHINE.ACC'
    $existingRegistry = Get-UwfOutput @('registry', 'get-exclusions')
    if ($existingRegistry -and $existingRegistry.IndexOf($secret, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
        Write-Host "  = $secret (already excluded)"
    }
    elseif ($PSCmdlet.ShouldProcess($secret, 'uwfmgr registry add-exclusion')) {
        & $uwfmgr registry add-exclusion "$secret" | Out-Null
        if ($LASTEXITCODE -eq 0) { Write-Host "  + $secret" } else { Write-Warning "uwfmgr registry add-exclusion '$secret' failed ($LASTEXITCODE)"; $failures++ }
    }
}

if ($failures -gt 0) {
    throw "[Heimdall] $failures UWF exclusion(s) could not be added; the agent's state would not survive a restart."
}
Write-Host '[Heimdall] UWF exclusions recorded; they take effect after the next restart.'
