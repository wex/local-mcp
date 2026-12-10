#Requires -Version 5.1
<#
.SYNOPSIS
    Regenerates assets/local-mcp.ico from the app's tray icon drawing (WP 4E).

.DESCRIPTION
    The app icon is drawn in code (src/LocalMcp.App/Shell/Tray/AppIcon.cs) for the tray.
    LocalMcp.exe, local-mcp-bridge.exe, Setup.exe and the Start menu shortcut need an .ico
    file, so this script renders AppIcon's running state at 16, 20, 24, 32, 40, 48, 64, 128
    and 256 px (256 as PNG, the rest as 32-bit bitmaps) into assets/local-mcp.ico.

    The rendering and the .ico writer live in the App test project
    (tests/LocalMcp.App.Tests/Shell/IcoFile.cs), which can reach AppIcon. The script runs
    AppIconFileTests with LOCALMCP_WRITE_ICON=1: the tests write the file, then check it.
    Without the variable the same tests fail when the checked-in icon no longer matches the
    drawing, so run this script after changing AppIcon and commit the new .ico.

.EXAMPLE
    ./build/make-icon.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$icon = Join-Path $repo 'assets\local-mcp.ico'

$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

Push-Location $repo
$previous = $env:LOCALMCP_WRITE_ICON
try {
    $env:LOCALMCP_WRITE_ICON = '1'
    & dotnet test --project tests/LocalMcp.App.Tests --filter-class 'LocalMcp.App.Tests.Shell.AppIconFileTests'
    if ($LASTEXITCODE -ne 0) {
        throw "Generating the icon failed (dotnet test exit code $LASTEXITCODE)."
    }
}
finally {
    $env:LOCALMCP_WRITE_ICON = $previous
    Pop-Location
}

Write-Host "Wrote $icon ($((Get-Item $icon).Length) bytes)." -ForegroundColor Green
