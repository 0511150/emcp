#Requires -Version 5.1
param(
    [string]$InstallDir = "$env:USERPROFILE\.emcp\bin"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$Dotnet = if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { "$env:USERPROFILE\.dotnet\dotnet.exe" } else { "dotnet" }

Write-Host "Publishing emcp - A TUI for MCP sharing..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

& $Dotnet publish "$RepoRoot\src\Emcp\Emcp.csproj" -c Release -o $InstallDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Add InstallDir to User PATH if missing
$userPath = [Environment]::GetEnvironmentVariable("Path", "User")
$entries = @()
if ($userPath) { $entries = $userPath -split ';' | Where-Object { $_ } }
if ($entries -notcontains $InstallDir) {
    $newPath = ($entries + $InstallDir) -join ';'
    [Environment]::SetEnvironmentVariable("Path", $newPath, "User")
    Write-Host "Added $InstallDir to User PATH (restart terminal to take effect)." -ForegroundColor Green
} else {
    Write-Host "$InstallDir is already in User PATH." -ForegroundColor Green
}

Write-Host "Installed emcp -> $InstallDir\emcp.exe" -ForegroundColor Green
& "$InstallDir\emcp.exe" --version
