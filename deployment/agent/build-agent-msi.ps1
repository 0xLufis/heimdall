<#
.SYNOPSIS
    Builds the Heimdall Edge Agent MSI installer for enterprise MDM (Intune / SCCM).
.DESCRIPTION
    Publishes the agent (win-x64, self-contained, single file, release build) and compiles
    deployment/agent/wix/HeimdallAgent.wxs with the WiX v4 CLI.

    The MSI and the agent binary carry -Version, so a newer MSI replaces an installed one (Windows Installer
    compares the first three parts: raise them for every build that should upgrade, e.g. from CI).

    The MSI takes no properties: it installs the binary and the HeimdallAgent service (recovery actions and the
    %ProgramData%\Heimdall permissions as install-service.ps1). Deploy the agent's agent.json and environment
    separately, as for a scripted install (docs/guide/EDGE_AGENT_GUIDE.md, sections 3 and 4):
        msiexec /i HeimdallAgent.msi /quiet
    On write-filtered devices run the installed Set-HeimdallUwfExclusions.ps1 once afterwards.
.PARAMETER Version
    Product version major.minor.build[.revision] (at most 255.255.65535, Windows Installer's limits). Default: the
    FileVersion in Directory.Build.props.
#>
param (
    [string]$Configuration = "Release",
    [string]$Version,
    # Default set below: Windows PowerShell 5.1 leaves the script root empty in param() defaults.
    [string]$OutputDir
)

$ErrorActionPreference = "Stop"

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..\..")).Path
if (-not $OutputDir) {
    # HeimdallAgent.wxs takes the binary from dist\agent-msi\publish (relative to the repository root).
    $OutputDir = Join-Path $RepoRoot "dist\agent-msi"
}

if (-not $Version) {
    [xml]$props = Get-Content -LiteralPath (Join-Path $RepoRoot "Directory.Build.props") -Raw
    $Version = @($props.Project.PropertyGroup | ForEach-Object { $_.FileVersion } | Where-Object { $_ })[0]
}
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
    throw "Version must be major.minor.build[.revision] (digits only), not '$Version'."
}
$parts = @($Version.Split('.') | ForEach-Object { [int]$_ })
if ($parts[0] -gt 255 -or $parts[1] -gt 255 -or $parts[2] -gt 65535) {
    throw "Windows Installer allows at most 255.255.65535 in the first three parts of a version, not '$Version'."
}

Write-Host ">> Publishing Standalone Windows Edge Agent $Version..."
dotnet publish (Join-Path $RepoRoot "src\agent\Heimdall.Agent.Daemon\Heimdall.Agent.Daemon.csproj") `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:Version=$Version `
    -p:FileVersion=$Version `
    -p:AssemblyVersion=$Version `
    -o "$OutputDir\publish"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit code $LASTEXITCODE)." }

Write-Host ">> Compiling WiX MSI Package..."
if (Get-Command wix -ErrorAction SilentlyContinue) {
    Push-Location $RepoRoot
    try {
        wix build (Join-Path $ScriptDir "wix\HeimdallAgent.wxs") `
            -d "ProductVersion=$Version" `
            -o "$OutputDir\HeimdallAgent.msi"
        if ($LASTEXITCODE -ne 0) { throw "wix build failed (exit code $LASTEXITCODE)." }
    } finally {
        Pop-Location
    }
    Write-Host ">> MSI created successfully: $OutputDir\HeimdallAgent.msi ($Version)"
} else {
    Write-Host "Note: WiX toolset CLI not detected on build host. Manifest ready for automated CI runner."
}
