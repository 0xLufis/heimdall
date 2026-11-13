<#
.SYNOPSIS
    Builds the Heimdall Edge Agent MSI installer for enterprise MDM (Intune / SCCM).
.DESCRIPTION
    Supports silent deployment with custom properties:
    msiexec /i HeimdallAgent.msi /quiet SERVER_URL="https://heimdall.factory.corp:5001" ENROLLMENT_TOKEN="ENR-SECRET-991"
#>
param (
    [string]$Configuration = "Release",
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

Write-Host ">> Publishing Standalone Windows Edge Agent..."
dotnet publish (Join-Path $RepoRoot "src\agent\App.Agent.Daemon\App.Agent.Daemon.csproj") `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -o "$OutputDir\publish"

Write-Host ">> Compiling WiX MSI Package..."
if (Get-Command wix -ErrorAction SilentlyContinue) {
    Push-Location $RepoRoot
    try {
        wix build (Join-Path $ScriptDir "wix\HeimdallAgent.wxs") `
            -o "$OutputDir\HeimdallAgent.msi"
    } finally {
        Pop-Location
    }
    Write-Host ">> MSI created successfully: $OutputDir\HeimdallAgent.msi"
} else {
    Write-Host "Note: WiX toolset CLI not detected on build host. Manifest ready for automated CI runner."
}
