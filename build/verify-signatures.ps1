#Requires -Version 5.1
<#
.SYNOPSIS
    Checks that a release's executables are signed by the expected certificate (WP 8B).

.DESCRIPTION
    For each file, reads the Authenticode signature and fails unless
      - the file is signed and its hash matches the signature (not "NotSigned" or "HashMismatch"),
      - the signer certificate is the expected one: its SHA-1 or SHA-256 thumbprint equals
        -Thumbprint, or it is the certificate in -CertificatePath,
      - with -RequireTimestamp, the signature carries an RFC 3161 timestamp.

    The chain is not required to be trusted: a self-signed certificate is not trusted on a
    build runner or on most users' machines, so Windows reports such a signature as
    "UnknownError" (untrusted root) rather than "Valid". Comparing the signer's thumbprint is
    what proves the file was signed with our key.

    With -Version it checks the release that build/pack.ps1 wrote to <OutputDir>\releases:
      - the installer (*-Setup.exe);
      - LocalMcp.exe, local-mcp-bridge.exe, LocalMcp.ScriptWorker.exe and the updater
        (Squirrel.exe) inside the full package (*-<Version>-full.nupkg, lib/app/), which is
        what the installer and the updater install;
      - the same three executables and Update.exe in the portable zip, which must also hold
        project/project.json: pack.ps1 adds it after vpk has signed and zipped the files, and
        it is what makes an unpacked copy a portable project (docs/portable.md). The file is
        not signed; the check is that it is there.
    The publish folder (<OutputDir>\publish) is not checked: vpk signs copies of its files
    while packing and leaves the folder itself unsigned.

    -Path checks the given files instead, for example a downloaded installer.

.EXAMPLE
    ./build/verify-signatures.ps1 -Thumbprint 0123...ABCD -Version 1.2.3 -OutputDir artifacts

.EXAMPLE
    # A downloaded installer against the certificate attached to the release:
    ./build/verify-signatures.ps1 -Path .\LocalMcp-win-Setup.exe -CertificatePath .\local-mcp-codesign.cer
#>
[CmdletBinding(DefaultParameterSetName = 'Thumbprint')]
param(
    # SHA-1 (40 hex digits, as in the certificate store) or SHA-256 (64) thumbprint of the
    # expected signer certificate. Spaces and colons are ignored.
    [Parameter(Mandatory = $true, ParameterSetName = 'Thumbprint')]
    [string] $Thumbprint,

    # The expected signer certificate (.cer, public part).
    [Parameter(Mandatory = $true, ParameterSetName = 'Certificate')]
    [string] $CertificatePath,

    # Files to check instead of a release in -OutputDir.
    [string[]] $Path,

    # pack.ps1's output folder. Relative paths are relative to the repository root.
    [string] $OutputDir = 'artifacts',

    # The release in <OutputDir>\releases to check (the previous release's full package may sit
    # next to it). Needed unless -Path is given.
    [string] $Version,

    # Also require an RFC 3161 timestamp on every signature.
    [switch] $RequireTimestamp
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$executables = @('LocalMcp.exe', 'local-mcp-bridge.exe', 'LocalMcp.ScriptWorker.exe')

function Get-Sha256Thumbprint([System.Security.Cryptography.X509Certificates.X509Certificate2] $Certificate) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        ([BitConverter]::ToString($sha.ComputeHash($Certificate.RawData))).Replace('-', '')
    }
    finally {
        $sha.Dispose()
    }
}

# The expected certificate, as SHA-1 and/or SHA-256.
$expectedSha1 = $null
$expectedSha256 = $null
if ($PSCmdlet.ParameterSetName -eq 'Certificate') {
    $expected = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path -LiteralPath $CertificatePath).ProviderPath
    $expectedSha1 = $expected.Thumbprint.ToUpperInvariant()
    $expectedSha256 = Get-Sha256Thumbprint $expected
    Write-Host "Expected signer: $($expected.Subject), SHA-256 $expectedSha256"
}
else {
    $normalized = ($Thumbprint -replace '[\s:]', '').ToUpperInvariant()
    if ($normalized -match '^[0-9A-F]{40}$') { $expectedSha1 = $normalized }
    elseif ($normalized -match '^[0-9A-F]{64}$') { $expectedSha256 = $normalized }
    else { throw 'Thumbprint must be 40 (SHA-1) or 64 (SHA-256) hexadecimal digits.' }
    Write-Host "Expected signer thumbprint: $normalized"
}

function Test-ExpectedSigner([System.Security.Cryptography.X509Certificates.X509Certificate2] $Certificate) {
    ($expectedSha1 -and $Certificate.Thumbprint.ToUpperInvariant() -eq $expectedSha1) -or
        ($expectedSha256 -and (Get-Sha256Thumbprint $Certificate) -eq $expectedSha256)
}

# The files to check: display name and path on disk.
$targets = New-Object System.Collections.Generic.List[object]
$failures = New-Object System.Collections.Generic.List[string]
# Checks that are not a file's signature (an entry that must be in the portable zip).
$otherChecks = 0
$extracted = $null
try {
    if ($Path) {
        foreach ($p in $Path) {
            $targets.Add([pscustomobject]@{ Name = $p; File = (Resolve-Path -LiteralPath $p).ProviderPath })
        }
    }
    else {
        if (-not $Version) {
            throw 'Give -Version (the release to check in -OutputDir) or -Path (the files to check).'
        }
        if (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
            $OutputDir = Join-Path $repo $OutputDir
        }
        $releasesDir = Join-Path $OutputDir 'releases'

        function Get-OneFile([string] $Filter) {
            $found = @(Get-ChildItem -LiteralPath $releasesDir -Filter $Filter -File -ErrorAction SilentlyContinue)
            if ($found.Count -ne 1) {
                throw "Expected one $Filter in $releasesDir, found $($found.Count)."
            }
            $found[0]
        }

        $setup = Get-OneFile '*-Setup.exe'
        $targets.Add([pscustomobject]@{ Name = $setup.Name; File = $setup.FullName })

        $archives = @(
            @{ File = (Get-OneFile "*-$Version-full.nupkg"); Entries = @($executables | ForEach-Object { "lib/app/$_" }) + 'lib/app/Squirrel.exe'; Holds = @() },
            @{ File = (Get-OneFile '*-Portable.zip'); Entries = @($executables | ForEach-Object { "current/$_" }) + 'Update.exe'; Holds = @('project/project.json') }
        )
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $extracted = Join-Path ([System.IO.Path]::GetTempPath()) ('local-mcp-verify-' + [Guid]::NewGuid().ToString('N'))
        [void] (New-Item -ItemType Directory -Path $extracted)
        $index = 0
        foreach ($archive in $archives) {
            $zip = [System.IO.Compression.ZipFile]::OpenRead($archive.File.FullName)
            try {
                foreach ($name in $archive.Entries) {
                    $entry = $zip.Entries | Where-Object { $_.FullName -eq $name } | Select-Object -First 1
                    $index++
                    $target = Join-Path $extracted ("$index-" + [System.IO.Path]::GetFileName($name))
                    if ($entry) {
                        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
                    }
                    $targets.Add([pscustomobject]@{ Name = "$($archive.File.Name)!$name"; File = $target })
                }
                foreach ($name in $archive.Holds) {
                    $otherChecks++
                    if ($zip.Entries | Where-Object { $_.FullName -eq $name }) {
                        Write-Host "OK  $($archive.File.Name)!$($name): present."
                    }
                    else {
                        $failures.Add("$($archive.File.Name)!$($name): missing.")
                    }
                }
            }
            finally {
                $zip.Dispose()
            }
        }
    }

    foreach ($target in $targets) {
        if (-not (Test-Path -LiteralPath $target.File -PathType Leaf)) {
            $failures.Add("$($target.Name): missing.")
            continue
        }

        $signature = Get-AuthenticodeSignature -LiteralPath $target.File
        $status = "$($signature.Status)"
        $signer = $signature.SignerCertificate
        if ($status -in @('NotSigned', 'HashMismatch', 'NotSupportedFileFormat', 'Incompatible') -or -not $signer) {
            $failures.Add("$($target.Name): $status.")
            continue
        }
        if (-not (Test-ExpectedSigner $signer)) {
            $failures.Add("$($target.Name): signed by '$($signer.Subject)' (SHA-1 $($signer.Thumbprint)), not by the expected certificate.")
            continue
        }
        if ($RequireTimestamp -and -not $signature.TimeStamperCertificate) {
            $failures.Add("$($target.Name): signed by the expected certificate but not timestamped.")
            continue
        }

        $timestamp = if ($signature.TimeStamperCertificate) { 'timestamped' } else { 'no timestamp' }
        Write-Host "OK  $($target.Name): signed by '$($signer.Subject)', $timestamp (Windows status: $status)."
    }
}
finally {
    if ($extracted) { Remove-Item -Recurse -Force -LiteralPath $extracted -ErrorAction SilentlyContinue }
}

if ($failures.Count -gt 0) {
    foreach ($failure in $failures) { Write-Host "BAD $failure" -ForegroundColor Red }
    throw "Signature check failed: $($failures.Count) of $($targets.Count + $otherChecks) checks."
}
Write-Host "All $($targets.Count) files are signed by the expected certificate." -ForegroundColor Green
