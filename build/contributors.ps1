#Requires -Version 5.1
<#
.SYNOPSIS
    Writes the About page's contributors file from the GitHub API (WP 8B).

.DESCRIPTION
    Reads repos/<Repository>/contributors with the GitHub CLI (every page), keeps users only
    (type "User"; bots and anonymous contributors are left out) and writes
    src/LocalMcp.App/Features/About/contributors.json, which the app embeds:

        {
          "schemaVersion": 1,
          "repository": "https://github.com/<owner>/<name>",
          "contributors": [ { "contributions": 12, "login": "...", "url": "https://github.com/..." } ]
        }

    Most contributions first, then by login. No e-mail addresses or avatars are written.

    The release workflow runs it before the build with its GITHUB_TOKEN in GH_TOKEN and does
    not commit the result. Locally it uses your `gh auth login`; commit the file by hand when
    you want to refresh the checked-in copy.

    Fails (exit code 1) when the API cannot be read or returns no contributor, so a release
    never ships an empty or stale list by accident. The token is never printed.

.EXAMPLE
    ./build/contributors.ps1

.EXAMPLE
    ./build/contributors.ps1 -Repository wex/local-mcp -OutputPath C:\temp\contributors.json
#>
[CmdletBinding()]
param(
    # owner/name of the repository. Default: GITHUB_REPOSITORY (set in Actions), else wex/local-mcp.
    [string] $Repository = $(if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'wex/local-mcp' }),

    # Where to write the file. Relative paths are relative to the repository root.
    [string] $OutputPath = 'src/LocalMcp.App/Features/About/contributors.json'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
if (-not [System.IO.Path]::IsPathRooted($OutputPath)) {
    $OutputPath = Join-Path $repo $OutputPath
}

if ($Repository -notmatch '^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$') {
    throw "Repository '$Repository' is not owner/name."
}
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw 'The GitHub CLI (gh) is not installed or not on PATH.'
}

# Logins and URLs are ASCII, but read gh's output as UTF-8 whatever the console code page.
$previousEncoding = [Console]::OutputEncoding
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
try {
    $repositoryUrl = & gh api "repos/$Repository" --jq '.html_url'
    if ($LASTEXITCODE -ne 0) {
        throw "Could not read the repository $Repository from the GitHub API (gh exit code $LASTEXITCODE)."
    }

    # One tab-separated line per contributor, across every page. (No double quotes in the jq
    # program: Windows PowerShell 5.1 passes them to native programs badly.)
    $lines = @(& gh api --paginate "repos/$Repository/contributors?per_page=100" --jq '.[] | [.login, .type, .html_url, .contributions] | @tsv')
    if ($LASTEXITCODE -ne 0) {
        throw "Could not read the contributors of $Repository from the GitHub API (gh exit code $LASTEXITCODE)."
    }
}
finally {
    [Console]::OutputEncoding = $previousEncoding
}

$repositoryUrl = "$repositoryUrl".Trim()
if ($repositoryUrl -notmatch '^https://github\.com/[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$') {
    throw "The GitHub API returned an unexpected repository address: '$repositoryUrl'."
}

$contributors = New-Object System.Collections.Generic.List[object]
$leftOut = 0
foreach ($line in $lines) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $fields = $line.Split("`t")
    if ($fields.Count -ne 4) {
        throw "Unexpected line from the GitHub API: '$line'."
    }
    $login, $type, $url, $count = $fields

    if ($type -ne 'User' -or $login.EndsWith('[bot]')) {
        $leftOut++
        continue
    }
    # The app links only https://github.com/<login> (AboutLinks); anything else would be dropped there.
    if ($login -notmatch '^[A-Za-z0-9][A-Za-z0-9-]{0,38}$' -or $url -cne "https://github.com/$login") {
        Write-Warning "Left out contributor '$login': unexpected login or profile address '$url'."
        $leftOut++
        continue
    }
    $contributions = 0
    if (-not [int]::TryParse($count, [ref] $contributions) -or $contributions -lt 0) {
        throw "Contributor '$login' has an invalid contribution count '$count'."
    }
    $contributors.Add([pscustomobject]@{ Login = $login; Url = $url; Contributions = $contributions })
}

if ($contributors.Count -eq 0) {
    throw "The GitHub API returned no user contributors for $Repository; refusing to write an empty list."
}

# Most contributions first, then by login (as the app orders them).
$sorted = @($contributors |
    Sort-Object -Property @{ Expression = { $_.Contributions }; Descending = $true },
                          @{ Expression = { $_.Login.ToLowerInvariant() } },
                          @{ Expression = { $_.Login } })

function ConvertTo-JsonText([string] $Value) {
    $builder = New-Object System.Text.StringBuilder
    [void] $builder.Append('"')
    foreach ($c in $Value.ToCharArray()) {
        switch ($c) {
            '"' { [void] $builder.Append('\"') }
            '\' { [void] $builder.Append('\\') }
            default {
                if ([int] $c -lt 0x20) { [void] $builder.AppendFormat('\u{0:x4}', [int] $c) }
                else { [void] $builder.Append($c) }
            }
        }
    }
    [void] $builder.Append('"')
    $builder.ToString()
}

# Written by hand so the file is byte-for-byte the same in Windows PowerShell and PowerShell 7.
$entries = foreach ($c in $sorted) {
    @(
        '    {',
        "      `"contributions`": $($c.Contributions),",
        "      `"login`": $(ConvertTo-JsonText $c.Login),",
        "      `"url`": $(ConvertTo-JsonText $c.Url)",
        '    }'
    ) -join "`n"
}
$json = @(
    '{',
    '  "schemaVersion": 1,',
    "  `"repository`": $(ConvertTo-JsonText $repositoryUrl),",
    '  "contributors": [',
    ($entries -join ",`n"),
    '  ]',
    '}',
    ''
) -join "`n"

$directory = Split-Path -Parent $OutputPath
if ($directory -and -not (Test-Path -LiteralPath $directory)) {
    [void] (New-Item -ItemType Directory -Path $directory)
}
[System.IO.File]::WriteAllText($OutputPath, $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Wrote $($sorted.Count) contributors of $Repository to $OutputPath ($leftOut left out: bots, anonymous or invalid)."
