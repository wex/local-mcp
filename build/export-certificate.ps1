#Requires -Version 5.1
<#
.SYNOPSIS
    Exports the code-signing certificate's public part and writes the release notes'
    "Signature" section (WP 8B).

.DESCRIPTION
    Takes the signing certificate from the current user's store by thumbprint (as the release
    workflow imports it) or from an existing .cer file, and
      - writes its public part, DER-encoded, to -OutputPath (local-mcp-codesign.cer; never the
        private key),
      - prints its subject, validity and SHA-256 and SHA-1 thumbprints,
      - with -NotesPath, writes the Markdown "Signature" section that the workflow appends to
        the GitHub release's notes,
      - returns an object with Subject, NotAfter, Sha256 and Sha1.

.EXAMPLE
    ./build/export-certificate.ps1 -Thumbprint 0123...ABCD -OutputPath artifacts/local-mcp-codesign.cer -NotesPath artifacts/signature.md

.EXAMPLE
    # The section for a certificate you already have:
    ./build/export-certificate.ps1 -CertificatePath .\local-mcp-codesign.cer -NotesPath .\signature.md
#>
[CmdletBinding(DefaultParameterSetName = 'Store')]
param(
    # SHA-1 thumbprint of the certificate in Cert:\CurrentUser\My.
    [Parameter(Mandatory = $true, ParameterSetName = 'Store')]
    [string] $Thumbprint,

    # An existing .cer file instead of the store.
    [Parameter(Mandatory = $true, ParameterSetName = 'File')]
    [string] $CertificatePath,

    # Where to write the public certificate (store mode). Relative paths are relative to the
    # repository root.
    [Parameter(ParameterSetName = 'Store')]
    [string] $OutputPath = 'artifacts/local-mcp-codesign.cer',

    # Where to write the release notes section; none when empty.
    [string] $NotesPath,

    # The "Trusting the certificate" section the notes link to.
    [string] $DocsUrl = 'https://github.com/wex/local-mcp/blob/main/docs/release.md#trusting-the-certificate'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
function Resolve-RepoPath([string] $Path) {
    if ([System.IO.Path]::IsPathRooted($Path)) { $Path } else { Join-Path $repo $Path }
}

if ($PSCmdlet.ParameterSetName -eq 'Store') {
    $normalized = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    if ($normalized -notmatch '^[0-9A-F]{40}$') {
        throw 'Thumbprint must be the 40-digit SHA-1 thumbprint of a certificate in Cert:\CurrentUser\My.'
    }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$normalized" -ErrorAction SilentlyContinue
    if (-not $certificate) {
        throw "No certificate with thumbprint $normalized in Cert:\CurrentUser\My."
    }

    $OutputPath = Resolve-RepoPath $OutputPath
    $directory = Split-Path -Parent $OutputPath
    if ($directory -and -not (Test-Path -LiteralPath $directory)) {
        [void] (New-Item -ItemType Directory -Path $directory)
    }
    # X509ContentType.Cert: the public certificate only, DER-encoded.
    [System.IO.File]::WriteAllBytes($OutputPath, $certificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    Write-Host "Wrote the public certificate to $OutputPath."
}
else {
    $certificate = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path -LiteralPath $CertificatePath).ProviderPath
}

$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $sha256 = ([BitConverter]::ToString($sha.ComputeHash($certificate.RawData))).Replace('-', '')
}
finally {
    $sha.Dispose()
}
$sha1 = $certificate.Thumbprint.ToUpperInvariant()
$notAfter = $certificate.NotAfter.ToUniversalTime().ToString('yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)

Write-Host "Certificate:          $($certificate.Subject)"
Write-Host "Valid until:          $notAfter"
Write-Host "SHA-256 thumbprint:   $sha256"
Write-Host "SHA-1 thumbprint:     $sha1"

if ($NotesPath) {
    $notes = @(
        '## Signature',
        '',
        'The installer and the programs in this release are signed with the local-mcp code-signing certificate:',
        '',
        "- Subject: ``$($certificate.Subject)``",
        "- SHA-256 thumbprint: ``$sha256``",
        "- SHA-1 thumbprint (what Windows shows as ""Thumbprint""): ``$sha1``",
        "- Valid until $notAfter",
        '- Public certificate: `local-mcp-codesign.cer`, attached to this release',
        '',
        'The certificate is self-signed, so Windows does not trust it by itself and SmartScreen still warns. To check a download, compare its signer with the thumbprint above, in PowerShell:',
        '',
        '```powershell',
        "(Get-AuthenticodeSignature .\LocalMcp-win-Setup.exe).SignerCertificate.GetCertHashString('SHA256')",
        '```',
        '',
        "or under the file's Properties, Digital Signatures, Details, View Certificate, Details. See [Trusting the certificate]($DocsUrl) for how to make Windows trust it.",
        ''
    ) -join "`n"
    $NotesPath = Resolve-RepoPath $NotesPath
    [System.IO.File]::WriteAllText($NotesPath, $notes, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Wrote the release notes section to $NotesPath."
}

[pscustomobject]@{
    Subject  = $certificate.Subject
    NotAfter = $notAfter
    Sha256   = $sha256
    Sha1     = $sha1
}
