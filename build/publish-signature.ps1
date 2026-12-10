#Requires -Version 5.1
<#
.SYNOPSIS
    Attaches the public code-signing certificate to a GitHub release and adds the "Signature"
    section to its notes (WP 8B).

.DESCRIPTION
    Runs after `vpk upload` in the release workflow, with GH_TOKEN set:
      1. `gh release upload <Tag> <CertificatePath> --clobber` (local-mcp-codesign.cer);
      2. reads the release notes, replaces the "## Signature" section if there is one (a re-run)
         or appends -NotesPath's section at the end, keeping everything else as it is, and
         saves them with `gh release edit --notes-file`.

    -DryRun reads the release but changes nothing: it prints the notes it would save.

.EXAMPLE
    ./build/publish-signature.ps1 -Repository wex/local-mcp -Tag v1.2.3 -CertificatePath artifacts/local-mcp-codesign.cer -NotesPath artifacts/signature.md

.EXAMPLE
    ./build/publish-signature.ps1 -Repository wex/local-mcp -Tag v0.5.0 -CertificatePath x.cer -NotesPath signature.md -DryRun
#>
[CmdletBinding()]
param(
    # owner/name of the repository.
    [Parameter(Mandatory = $true)]
    [string] $Repository,

    # The release's tag, e.g. v1.2.3.
    [Parameter(Mandatory = $true)]
    [string] $Tag,

    # The public certificate to attach (export-certificate.ps1).
    [Parameter(Mandatory = $true)]
    [string] $CertificatePath,

    # The Markdown section to add (export-certificate.ps1 -NotesPath). Starts with "## Signature".
    [Parameter(Mandatory = $true)]
    [string] $NotesPath,

    # Read only; print the notes that would be saved.
    [switch] $DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$heading = '## Signature'

function Merge-ReleaseNotes([string] $Body, [string] $Section) {
    $Section = $Section.Replace("`r`n", "`n").Trim()
    $lines = @($Body.Replace("`r`n", "`n").Split("`n"))
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i].TrimEnd() -eq $heading) { $start = $i; break }
    }
    if ($start -lt 0) {
        $kept = $Body.Replace("`r`n", "`n").TrimEnd()
        if ($kept.Length -eq 0) { return $Section + "`n" }
        return $kept + "`n`n" + $Section + "`n"
    }

    # Replace the old section, up to the next heading of the same or a higher level.
    $end = $lines.Count
    for ($i = $start + 1; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^#{1,2} ') { $end = $i; break }
    }
    $before = if ($start -gt 0) { ($lines[0..($start - 1)] -join "`n").Trim() } else { '' }
    $after = if ($end -lt $lines.Count) { ($lines[$end..($lines.Count - 1)] -join "`n").Trim() } else { '' }
    $parts = @($before, $Section, $after) | Where-Object { $_.Length -gt 0 }
    return ($parts -join "`n`n") + "`n"
}

if ($Repository -notmatch '^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$') {
    throw "Repository '$Repository' is not owner/name."
}
$certificate = (Resolve-Path -LiteralPath $CertificatePath).ProviderPath
$section = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $NotesPath).ProviderPath)
if (-not $section.TrimStart().StartsWith($heading)) {
    throw "$NotesPath does not start with '$heading'."
}

$previousEncoding = [Console]::OutputEncoding
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
try {
    $body = @(& gh release view $Tag --repo $Repository --json body --jq '.body')
    if ($LASTEXITCODE -ne 0) {
        throw "Could not read the release $Tag of $Repository (gh exit code $LASTEXITCODE)."
    }
}
finally {
    [Console]::OutputEncoding = $previousEncoding
}
$notes = Merge-ReleaseNotes ($body -join "`n") $section

if ($DryRun) {
    Write-Host "Dry run: would attach $certificate to $Tag and save these notes:"
    Write-Host $notes
    return
}

& gh release upload $Tag $certificate --repo $Repository --clobber
if ($LASTEXITCODE -ne 0) {
    throw "Could not attach the certificate to the release $Tag (gh exit code $LASTEXITCODE)."
}

$notesFile = Join-Path ([System.IO.Path]::GetTempPath()) ('local-mcp-notes-' + [Guid]::NewGuid().ToString('N') + '.md')
try {
    [System.IO.File]::WriteAllText($notesFile, $notes, (New-Object System.Text.UTF8Encoding($false)))
    & gh release edit $Tag --repo $Repository --notes-file $notesFile | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Could not update the notes of the release $Tag (gh exit code $LASTEXITCODE)."
    }
}
finally {
    Remove-Item -LiteralPath $notesFile -ErrorAction SilentlyContinue
}
Write-Host "Attached $([System.IO.Path]::GetFileName($certificate)) to $Tag and added the '$heading' section to its notes."
