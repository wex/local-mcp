#Requires -Version 5.1
<#
.SYNOPSIS
    Builds a local-mcp release: publishes the app and packs it with Velopack (WP 3B/3C).

.DESCRIPTION
    1. Publishes LocalMcp.App self-contained for win-x64 (Release). The script worker and the
       bridge are referenced executables, so the SDK publishes them next to LocalMcp.exe,
       self-contained like the app: LocalMcp.ScriptWorker.exe runs on the runtime files in the
       same folder (its runtimeconfig.json lists "includedFrameworks", and WorkerOptions sets
       no DOTNET_ROOT when the app is self-contained).
    2. Publishes the bridge with Native AOT and puts local-mcp-bridge.exe over the JIT copy, so
       clients launch a small native exe that starts fast (SPEC 4.1).
    3. Checks the folder, then runs `vpk pack` (the vpk version is pinned in
       .config/dotnet-tools.json) with --icon assets/local-mcp.ico for Setup.exe. Signing
       happens in vpk when -SignParams or -AzureTrustedSignFile is given.

    Runtime version: every publish passes RuntimeFrameworkVersion=$RuntimeVersion. That pins
    the .NET runtime shipped inside the app (Microsoft.NETCore.App and
    Microsoft.WindowsDesktop.App) and the Native AOT compiler (Microsoft.DotNet.ILCompiler) to
    one patched version, whatever SDK builds the release. Without it an older SDK (10.0.202 on
    the development machine) ships runtime 10.0.6 and its ILCompiler 10.0.6, which NuGetAudit
    rejects (GHSA-p3jp-9v83-76w9, fixed in 10.0.14). Raise the default with each .NET patch
    release; see docs/release.md.

    Output: <OutputDir>\publish (the app folder) and <OutputDir>\releases (Setup.exe, the full
    and delta .nupkg packages, releases.win.json, the portable zip). Put the previous release's
    packages in <OutputDir>\releases first (vpk download github) to get delta packages.

.EXAMPLE
    ./build/pack.ps1 -Version 0.1.0

.EXAMPLE
    ./build/pack.ps1 -Version 0.1.0 -OutputDir C:\temp\release -SignParams '/f cert.pfx /p secret /fd sha256 /tr http://timestamp.digicert.com /td sha256'
#>
[CmdletBinding()]
param(
    # Release version, SemVer 2 without a leading "v": 1.2.3 or 1.2.3-beta.1.
    [Parameter(Mandatory = $true)]
    [string] $Version,

    # Where the publish folder and the Velopack releases go. Relative paths are relative to
    # the repository root.
    [string] $OutputDir = 'artifacts',

    # .NET runtime patch version shipped in the release (see the description).
    [string] $RuntimeVersion = '10.0.16',

    # Velopack package id. It is also the install folder name under %LocalAppData%; never
    # change it after the first release, or installed copies stop receiving updates.
    # Velopack installs into %LocalAppData%\<PackId> and deletes that folder on reinstall and
    # uninstall. It must not be 'local-mcp': %LocalAppData%\local-mcp is the app's data folder
    # (AppPaths.DataDirectory: activity log, workspaces). Never change it after the first
    # release: installed copies update only within the same pack id.
    [string] $PackId = 'LocalMcp',

    # Parameters for signtool.exe, passed to vpk --signParams. Signs every binary, Setup.exe
    # and Update.exe.
    [string] $SignParams,

    # Azure Trusted Signing metadata.json, passed to vpk --azureTrustedSignFile.
    [string] $AzureTrustedSignFile,

    # Markdown release notes shown by the updater, passed to vpk --releaseNotes.
    [string] $ReleaseNotes,

    # Publish and check only; do not run vpk.
    [switch] $NoPack
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$runtime = 'win-x64'
$repo = Split-Path -Parent $PSScriptRoot

function Invoke-Native {
    param([Parameter(Mandatory = $true)][string] $Command, [string[]] $Arguments = @())
    Write-Host "> $Command $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command failed with exit code $LASTEXITCODE."
    }
}

function Assert-File {
    param([string] $Path, [string] $What)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Release check failed: $What is missing ($Path)."
    }
}

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$') {
    throw "Version '$Version' is not SemVer 2 (expected 1.2.3 or 1.2.3-beta.1, without a leading 'v')."
}
if ($SignParams -and $AzureTrustedSignFile) {
    throw 'Give either -SignParams or -AzureTrustedSignFile, not both.'
}

if (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repo $OutputDir
}
$publishDir = Join-Path $OutputDir 'publish'
$releasesDir = Join-Path $OutputDir 'releases'
$bridgeDir = Join-Path $OutputDir 'bridge-aot'
# The app icon (build/make-icon.ps1). LocalMcp.exe and the bridge embed it at build time
# (<ApplicationIcon>); vpk puts it on Setup.exe and Update.exe.
$icon = Join-Path $repo 'assets\local-mcp.ico'

# Native AOT links with the MSVC tools, which it finds through vcvarsall.bat; parts of
# vcvarsall call vswhere.exe from PATH, which a plain shell (not a VS developer prompt) may
# lack.
$vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path (Join-Path $vsInstaller 'vswhere.exe')) -and ($env:PATH -notlike "*$vsInstaller*")) {
    $env:PATH = "$vsInstaller;$env:PATH"
}

$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$common = @(
    '-c', 'Release',
    '-r', $runtime,
    "-p:Version=$Version",
    "-p:RuntimeFrameworkVersion=$RuntimeVersion"
)

Push-Location $repo
try {
    Assert-File $icon 'the app icon'

    foreach ($dir in @($publishDir, $bridgeDir)) {
        if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    }

    Write-Host "== Publishing local-mcp $Version ($runtime, self-contained, .NET $RuntimeVersion)" -ForegroundColor Cyan
    Invoke-Native dotnet (@('publish', 'src/LocalMcp.App/LocalMcp.App.csproj', '--self-contained', '-o', $publishDir) + $common)

    Write-Host '== Publishing the bridge with Native AOT' -ForegroundColor Cyan
    Invoke-Native dotnet (@('publish', 'src/LocalMcp.Bridge/LocalMcp.Bridge.csproj', '-p:PublishAot=true', '-o', $bridgeDir) + $common)
    Copy-Item -Force (Join-Path $bridgeDir 'local-mcp-bridge.exe') (Join-Path $publishDir 'local-mcp-bridge.exe')
    # The JIT apphost's settings; the native exe does not read them. local-mcp-bridge.dll stays:
    # LocalMcp.deps.json lists it (the app references the bridge project).
    Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $publishDir 'local-mcp-bridge.runtimeconfig.json')
    Remove-Item -Recurse -Force $bridgeDir

    Write-Host '== Checking the publish folder' -ForegroundColor Cyan
    Assert-File (Join-Path $publishDir 'LocalMcp.exe') 'the app'
    Assert-File (Join-Path $publishDir 'hostfxr.dll') 'the bundled .NET runtime'
    Assert-File (Join-Path $publishDir 'LocalMcp.ScriptWorker.exe') 'the script worker'
    Assert-File (Join-Path $publishDir 'local-mcp-bridge.exe') 'the bridge'

    $workerConfig = Get-Content -Raw (Join-Path $publishDir 'LocalMcp.ScriptWorker.runtimeconfig.json') | ConvertFrom-Json
    if (-not ($workerConfig.runtimeOptions.PSObject.Properties.Name -contains 'includedFrameworks')) {
        throw 'Release check failed: the script worker is framework-dependent; it would not start on a machine without .NET.'
    }

    $bridge = Join-Path $publishDir 'local-mcp-bridge.exe'
    $isManaged = $true
    try { [void][System.Reflection.AssemblyName]::GetAssemblyName($bridge) } catch [System.BadImageFormatException] { $isManaged = $false }
    if ($isManaged) {
        throw 'Release check failed: local-mcp-bridge.exe is a managed apphost, not the Native AOT build.'
    }

    $bridgeMb = [Math]::Round((Get-Item $bridge).Length / 1MB, 1)
    $folderMb = [Math]::Round(((Get-ChildItem -Recurse -File $publishDir | Measure-Object Length -Sum).Sum) / 1MB, 0)
    Write-Host "   LocalMcp.exe, LocalMcp.ScriptWorker.exe (self-contained), local-mcp-bridge.exe (Native AOT, $bridgeMb MB); folder $folderMb MB"

    if ($NoPack) {
        Write-Host "Published to $publishDir (no package: -NoPack)."
        return
    }

    Write-Host "== Packing with Velopack ($PackId $Version)" -ForegroundColor Cyan
    Invoke-Native dotnet @('tool', 'restore')
    $vpk = @(
        'vpk', 'pack',
        '--packId', $PackId,
        '--packVersion', $Version,
        '--packDir', $publishDir,
        '--mainExe', 'LocalMcp.exe',
        '--packTitle', 'local-mcp',
        '--packAuthors', 'local-mcp',
        '--icon', $icon,
        '--runtime', $runtime,
        '--outputDir', $releasesDir
    )
    if ($ReleaseNotes) { $vpk += @('--releaseNotes', $ReleaseNotes) }
    if ($SignParams) { $vpk += @('--signParams', $SignParams) }
    if ($AzureTrustedSignFile) { $vpk += @('--azureTrustedSignFile', $AzureTrustedSignFile) }

    # Keep the signing secret out of the log line Invoke-Native prints.
    $shown = ($vpk -join ' ')
    if ($SignParams) { $shown = $shown.Replace($SignParams, '***') }
    Write-Host "> dotnet $shown" -ForegroundColor DarkGray
    & dotnet @vpk
    if ($LASTEXITCODE -ne 0) {
        throw "vpk pack failed with exit code $LASTEXITCODE."
    }

    $setup = Get-ChildItem -Path $releasesDir -Filter '*Setup.exe' | Select-Object -First 1
    if (-not $setup) {
        throw "Release check failed: vpk produced no Setup.exe in $releasesDir."
    }
    Write-Host "Release $Version is in $releasesDir (installer: $($setup.Name))." -ForegroundColor Green
}
finally {
    Pop-Location
}
