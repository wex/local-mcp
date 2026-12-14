#Requires -Version 5.1
<#
.SYNOPSIS
    Checks a uv release and prints the values to put in PythonPins (WP 11C).

.DESCRIPTION
    Moving the app's uv pin is a code change (docs/python-runtime.md). This script does the
    checking part and never edits a source file:

      1. Resolves -Version ("latest" asks the GitHub API: `gh` when it is installed, else
         Invoke-RestMethod without a token).
      2. Downloads uv-x86_64-pc-windows-msvc.zip and its .sha256 from the release into a new
         temporary folder.
      3. Checks that the zip's SHA-256 matches the .sha256 file.
      4. Extracts uv.exe (the zip's root entry, as the app does) and checks that its
         Authenticode signature is valid (status "Valid": a trusted chain, not revoked as far as
         Windows knows), and prints the signer.
      5. Lists the CPython versions of the -PythonSeries this uv can install (from the download
         list built into uv; offline, nothing is installed).
      6. Prints the values for src/LocalMcp.Core/Python/PythonPins.cs next to the current ones,
         and deletes the temporary folder.

    Fails (exit code 1) when a download fails, the hash does not match, or the signature is not
    valid. A signer that differs from the current pin is printed as a warning: confirm the
    change (uv's release notes, the certificate) before moving the pin.

    Runs on Windows PowerShell 5.1 and PowerShell 7.

.EXAMPLE
    ./build/update-uv-pin.ps1

.EXAMPLE
    ./build/update-uv-pin.ps1 -Version 0.13.14 -PythonSeries 3.14
#>
[CmdletBinding()]
param(
    # A uv release such as 0.13.14, or "latest".
    [string] $Version = 'latest',

    # The CPython series whose newest patch this uv knows is printed (the app pins one patch of it).
    [string] $PythonSeries = '3.14'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Invoke-WebRequest is very slow on 5.1 with the progress bar.

$repo = Split-Path -Parent $PSScriptRoot
$asset = 'uv-x86_64-pc-windows-msvc.zip'
$pinsFile = Join-Path $repo 'src/LocalMcp.Core/Python/PythonPins.cs'

if ($PSVersionTable.PSVersion.Major -lt 6) {
    # Windows PowerShell 5.1 may default to TLS 1.0, which GitHub refuses.
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}

function Get-LatestVersion {
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if ($gh) {
        $tag = & $gh.Source api repos/astral-sh/uv/releases/latest --jq .tag_name
        if ($LASTEXITCODE -eq 0 -and $tag) {
            return "$tag".Trim()
        }
        Write-Host 'gh could not read the latest release; trying the GitHub API without it.'
    }
    $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/astral-sh/uv/releases/latest' -Headers @{ 'User-Agent' = 'local-mcp-build'; 'Accept' = 'application/vnd.github+json' } -UseBasicParsing
    "$($release.tag_name)".Trim()
}

function Get-CurrentPin([string] $Name) {
    if (-not (Test-Path -LiteralPath $pinsFile)) { return $null }
    $text = [System.IO.File]::ReadAllText($pinsFile)
    $match = [regex]::Match($text, "\b$Name\s*=\s*""?([^"";]*)""?\s*;")
    if ($match.Success) { $match.Groups[1].Value.Trim() } else { $null }
}

function Format-Pin([string] $Line, [string] $Name, [string] $Value) {
    $current = Get-CurrentPin $Name
    $note = if ($null -eq $current) { '(new)' } elseif ($current -eq $Value) { '(unchanged)' } else { "(was $current)" }
    '    {0,-96} // {1}' -f $Line, $note
}

if ($Version -eq 'latest') {
    $Version = Get-LatestVersion
    Write-Host "Latest uv release: $Version"
}
$Version = $Version.Trim().TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "'$Version' is not a uv release version such as 0.13.14."
}
if ($PythonSeries -notmatch '^3\.\d+$') {
    throw "'$PythonSeries' is not a CPython series such as 3.14."
}

$base = "https://github.com/astral-sh/uv/releases/download/$Version"
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ('local-mcp-uv-pin-' + [Guid]::NewGuid().ToString('N'))
[void] (New-Item -ItemType Directory -Path $temp)
try {
    $zip = Join-Path $temp $asset
    $shaFile = "$zip.sha256"
    Write-Host "Downloading $base/$asset"
    Invoke-WebRequest -Uri "$base/$asset" -OutFile $zip -UseBasicParsing -Headers @{ 'User-Agent' = 'local-mcp-build' }
    Invoke-WebRequest -Uri "$base/$asset.sha256" -OutFile $shaFile -UseBasicParsing -Headers @{ 'User-Agent' = 'local-mcp-build' }

    # The .sha256 file is "<hex>  <name>" (or "<hex> *<name>").
    $expected = ([System.IO.File]::ReadAllText($shaFile).Trim() -split '\s+')[0].ToLowerInvariant()
    if ($expected -notmatch '^[0-9a-f]{64}$') {
        throw "The release's $asset.sha256 does not hold a SHA-256."
    }
    $actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "SHA-256 mismatch: the zip is $actual, the release's .sha256 says $expected."
    }
    $zipBytes = (Get-Item -LiteralPath $zip).Length
    Write-Host "SHA-256 matches the release's .sha256: $actual ($zipBytes bytes)"

    # Only the root uv.exe, as the app's downloader does.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $uv = Join-Path $temp 'uv.exe'
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entry = @($archive.Entries | Where-Object { $_.FullName -eq 'uv.exe' })
        if ($entry.Count -ne 1) {
            throw "$asset does not hold uv.exe at its root."
        }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry[0], $uv)
    }
    finally {
        $archive.Dispose()
    }
    $uvBytes = (Get-Item -LiteralPath $uv).Length

    $signature = Get-AuthenticodeSignature -LiteralPath $uv
    if ("$($signature.Status)" -ne 'Valid' -or -not $signature.SignerCertificate) {
        throw "uv.exe's Authenticode signature is not valid: $($signature.Status) ($($signature.StatusMessage))"
    }
    $certificate = $signature.SignerCertificate
    $signer = $certificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false)
    Write-Host "uv.exe ($uvBytes bytes) is signed, status Valid"
    Write-Host "  subject:    $($certificate.Subject)"
    Write-Host "  issuer:     $($certificate.Issuer)"
    Write-Host "  valid:      $($certificate.NotBefore.ToString('yyyy-MM-dd')) to $($certificate.NotAfter.ToString('yyyy-MM-dd'))"
    Write-Host "  thumbprint: $($certificate.Thumbprint)"
    $timestamp = if ($signature.TimeStamperCertificate) { "timestamped by $($signature.TimeStamperCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false))" } else { 'not timestamped' }
    Write-Host "  $timestamp"

    # The CPython patches of the series this uv knows (its built-in download list; no network,
    # nothing installed, every uv folder in the temporary folder).
    $pythonVersion = $null
    $saved = @{}
    $isolated = @{
        UV_NO_CONFIG = '1'; UV_OFFLINE = '1'; UV_CACHE_DIR = (Join-Path $temp 'cache');
        UV_PYTHON_INSTALL_DIR = (Join-Path $temp 'cpython'); UV_PYTHON_BIN_DIR = (Join-Path $temp 'bin');
        UV_TOOL_DIR = (Join-Path $temp 'tools'); UV_TOOL_BIN_DIR = (Join-Path $temp 'bin')
    }
    foreach ($name in $isolated.Keys) {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $isolated[$name], 'Process')
    }
    try {
        $json = & $uv python list $PythonSeries --only-downloads --all-versions --output-format json 2>$null
        if ($LASTEXITCODE -eq 0 -and $json) {
            # Assigned first: Windows PowerShell 5.1's ConvertFrom-Json emits an array as one object.
            $downloads = ($json -join "`n") | ConvertFrom-Json
            $pythonVersion = @($downloads |
                Where-Object { $_.implementation -eq 'cpython' -and $_.os -eq 'windows' -and $_.arch -eq 'x86_64' -and $_.variant -eq 'default' } |
                ForEach-Object { [version] $_.version } |
                Sort-Object -Descending -Unique |
                Select-Object -First 1) -join ''
        }
    }
    catch {
        $pythonVersion = $null
    }
    finally {
        foreach ($name in $isolated.Keys) {
            [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process')
        }
    }
    if ($pythonVersion) {
        Write-Host "Newest CPython $PythonSeries this uv installs: $pythonVersion"
    }
    else {
        Write-Host "Could not list the CPython $PythonSeries versions this uv installs; check with 'uv python list $PythonSeries --only-downloads'." -ForegroundColor Yellow
    }

    $currentSigner = Get-CurrentPin 'UvSigner'
    if ($currentSigner -and $currentSigner -ne $signer) {
        Write-Host "WARNING: the signer changed from '$currentSigner' to '$signer'. Confirm it is uv's publisher before moving the pin." -ForegroundColor Yellow
    }

    Write-Host ''
    Write-Host 'Values for src/LocalMcp.Core/Python/PythonPins.cs:'
    Write-Host ''
    Write-Host (Format-Pin "public const string UvVersion = ""$Version"";" 'UvVersion' $Version)
    Write-Host (Format-Pin "public const string UvSha256 = ""$actual"";" 'UvSha256' $actual)
    Write-Host (Format-Pin "public const string UvSigner = ""$signer"";" 'UvSigner' $signer)
    Write-Host (Format-Pin "public const long UvAssetBytes = $zipBytes;" 'UvAssetBytes' "$zipBytes")
    if ($pythonVersion) {
        Write-Host (Format-Pin "public const string PythonVersion = ""$pythonVersion"";" 'PythonVersion' $pythonVersion)
    }
    Write-Host ''
    Write-Host "uv.exe unpacked is $uvBytes bytes (PythonPins.MaxUvExeBytes is $(Get-CurrentPin 'MaxUvExeBytes'))."
    Write-Host 'Then run the real tests: $env:LOCALMCP_PYTHON_TESTS = ''1''; dotnet test --project tests/LocalMcp.Scripting.Tests'
}
finally {
    Remove-Item -Recurse -Force -LiteralPath $temp -ErrorAction SilentlyContinue
}
