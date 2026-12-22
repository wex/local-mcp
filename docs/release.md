# Releases and updates

local-mcp is installed and updated with [Velopack](https://velopack.io). A release is a
GitHub release of this repository with a `Setup.exe` and Velopack's update packages; the
installed app reads the same releases to update itself.

Pinned versions:

| What | Version | Where |
| --- | --- | --- |
| Velopack library | 1.2.161 | `Directory.Packages.props` |
| `vpk` CLI (local tool) | 1.2.161 | `.config/dotnet-tools.json` (keep equal to the library) |
| .NET runtime shipped in the app | 10.0.16 | `build/pack.ps1`, `-RuntimeVersion` default |

## Cutting a release

1. Make sure `main` is green in CI and contains what should ship.
2. Pick the version (SemVer 2): `1.2.3`, or `1.2.3-beta.1` for a pre-release.
3. Tag the commit and push the tag:

   ```
   git tag v1.2.3
   git push origin v1.2.3
   ```

The `release` workflow (`.github/workflows/release.yml`) does the rest. Watch it under
Actions; when it is green the release is public and installed apps pick it up within a day.

A tag with a pre-release suffix becomes a GitHub pre-release. Installed apps ignore
pre-releases (the updater asks for stable releases only), so a pre-release is for people
who download its `Setup.exe` by hand.

To withdraw a release, delete the GitHub release (and its tag). Apps that already updated
keep that version until the next release.

## What the workflow does

On a `v*.*.*` tag, on `windows-latest`:

1. Checks out the tag; installs the .NET SDK from `global.json` (the newest 10.0 SDK).
2. Turns the tag into the version (`v1.2.3` to `1.2.3`) and fails on anything else.
3. Writes the About page's contributors file from the GitHub API (see "Contributors");
   a failed fetch fails the release.
4. Restores, builds and runs every test in Release, like CI.
5. Downloads the previous release's full package (`vpk download github`), so `vpk pack`
   can build a delta package. On the first release there is none; that is only a warning.
6. If the signing secrets exist, imports the certificate and exports its public part (see
   "Signing").
7. Runs `build/pack.ps1 -Version <version>` (next section).
8. If signing, checks that the release's executables carry our signature and that the
   portable zip holds `project/project.json` (`build/verify-signatures.ps1`), and fails
   before anything is published if not.
9. Uploads the release with `vpk upload github --publish` to a GitHub release named
   `local-mcp <version>` on the tag, with the workflow's `GITHUB_TOKEN`
   (`permissions: contents: write`). No other secret is needed.
10. If signing, attaches `local-mcp-codesign.cer` and adds a "Signature" section to the
    release notes (`build/publish-signature.ps1`).

The release assets:

| File | Purpose |
| --- | --- |
| `LocalMcp-win-Setup.exe` | The installer users download |
| `LocalMcp-win-Portable.zip` | The app in a folder, for use without installing. From v0.10.0 it holds `project/project.json`, so an unpacked copy is a portable project ([portable.md](portable.md)) |
| `LocalMcp-<version>-full.nupkg` | Full update package |
| `LocalMcp-<version>-delta.nupkg` | Delta from the previous release (not on the first release) |
| `releases.win.json`, `RELEASES`, `assets.win.json` | The feed the updater reads |
| `local-mcp-codesign.cer` | The public part of the signing certificate (signed releases, from v0.6.0) |

### Contributors

The About page lists the repository's contributors from
`src/LocalMcp.App/Features/About/contributors.json`, which the app embeds; the page makes
no network call. Before the build, the workflow rewrites the file with
`build/contributors.ps1`, which reads `repos/<owner>/<name>/contributors` (every page) with
`gh api` and the workflow's `GITHUB_TOKEN`, keeps users only (type `User`; bots and
anonymous contributors are left out) and writes:

```json
{
  "schemaVersion": 1,
  "repository": "https://github.com/wex/local-mcp",
  "contributors": [
    { "contributions": 123, "login": "wex", "url": "https://github.com/wex" }
  ]
}
```

Login, profile address and number of contributions (commits) only: no e-mail addresses and
no avatars. The workflow does not commit the file back, so local and CI builds use the copy
checked into the repository. Refresh it by hand now and then:

```
./build/contributors.ps1      # uses your `gh auth login`
git add src/LocalMcp.App/Features/About/contributors.json
```

The script fails when the API cannot be read or lists no user, so a release never ships an
empty list by accident. The app shows only entries whose profile is
`https://github.com/<login>`, and a missing or malformed file hides the section (and logs a
warning) instead of failing.

## Building a release locally

```
./build/pack.ps1 -Version 0.1.0 -OutputDir C:\temp\local-mcp-release
```

Needs the .NET 10 SDK and the Visual Studio C++ build tools (for the Native AOT bridge).
`-NoPack` publishes and checks without running `vpk`. Without `-OutputDir` the output goes
to `artifacts/` in the repository. The script:

1. Publishes `LocalMcp.App` self-contained for `win-x64` into `<OutputDir>\publish`. The
   script worker and the bridge are referenced executables, so the SDK publishes them next
   to `LocalMcp.exe`, self-contained like the app.
2. Publishes the bridge again with `PublishAot=true` and puts that `local-mcp-bridge.exe`
   (about 2 MB, native) over the JIT copy. The Clients page and client configurations point
   at `local-mcp-bridge.exe` next to `LocalMcp.exe`.
3. Checks the folder: `LocalMcp.exe`, the bundled runtime, a self-contained
   `LocalMcp.ScriptWorker.exe`, and a native (not managed) bridge.
4. Runs `vpk pack` (pack id `LocalMcp`, main exe `LocalMcp.exe`) into
   `<OutputDir>\releases`, and checks that a `Setup.exe` came out. `--icon
   assets/local-mcp.ico` gives `Setup.exe` and `Update.exe` the app icon.
5. Adds the entry `project/project.json` with the content `{"format":1}` to
   `LocalMcp-win-Portable.zip` (next section), and checks the zip. `-NoPack` stops before
   step 4, so it makes no zip.

### The portable zip

`vpk pack` writes `LocalMcp-win-Portable.zip` with `local-mcp.exe` (Velopack's stub),
`Update.exe`, an empty `.portable` and the program in `current/`. The app turns portable
mode on when `project\project.json` exists next to its `current\` folder
(`AppPaths.Resolve`), so `pack.ps1` adds that file to the zip: a copy unpacked from a
release is a portable project from its first start, with its data in the folder and no
update check ([portable.md](portable.md)). The file holds only the format version; the
app adds the project's id and name when it first reads it.

- The script opens the zip with `System.IO.Compression.ZipFile` in update mode, which
  works in Windows PowerShell 5.1 and PowerShell 7 and takes a fraction of a second. The
  other entries keep their compressed bytes, so the signed executables inside are
  untouched; `verify-signatures.ps1` checks their signatures after this step. (Windows
  PowerShell 5.1 clears the entries' UTF-8 name flag when it writes the zip again;
  every name in the zip is ASCII, so nothing changes for whoever unpacks it.)
- It fails if there is not exactly one `*-Portable.zip` in `<OutputDir>\releases`, if the
  zip already holds `project/project.json` (it is then left as it was), or if afterwards
  the zip does not hold `.portable`, `local-mcp.exe`, `Update.exe`, `current/LocalMcp.exe`
  and `project/project.json` with exactly that content.
- The update feed is not affected: `releases.win.json` and `RELEASES` name only the
  `.nupkg` packages with their sizes and hashes, and `assets.win.json` lists the zip by
  name only. The packages themselves hold no `project/` folder, so an update never turns
  an installed copy, or a portable copy from v0.9.0 or before, into a portable project.
- The names come from `PortableLayout` in `src/LocalMcp.Core/Contracts/Portable.cs`. If
  they change there, change them in `pack.ps1` and `verify-signatures.ps1` too.

### The icon

`assets/local-mcp.ico` (16, 20, 24, 32, 40, 48, 64, 128 and 256 px) is generated from the
tray icon's drawing (`src/LocalMcp.App/Shell/Tray/AppIcon.cs`, running state) and checked
in. `LocalMcp.exe` and `local-mcp-bridge.exe` embed it (`<ApplicationIcon>`, kept by the
Native AOT publish), the Start menu and desktop shortcuts take it from `LocalMcp.exe`, and
`vpk pack --icon` puts it on `Setup.exe`. After changing the drawing, regenerate and commit
it:

```
./build/make-icon.ps1
```

The script runs `AppIconFileTests` with `LOCALMCP_WRITE_ICON=1`, which renders every size
and writes the file (`tests/LocalMcp.App.Tests/Shell/IcoFile.cs`). Without the variable the
same tests fail when the checked-in icon no longer matches the drawing.

How the parts find each other in the installed folder:

- **Script worker.** `WorkerOptions` starts `LocalMcp.ScriptWorker.exe` from the app's
  folder with an empty environment. The app is self-contained, so no `DOTNET_ROOT` is set;
  the worker's `runtimeconfig.json` lists `includedFrameworks`, so its host loads the
  runtime files that sit in the same folder. Nothing on the machine needs .NET.
- **Bridge.** Clients start `local-mcp-bridge.exe`; it looks for `LocalMcp.exe` in its own
  folder and starts it with `--minimized` when the app is not running.

### Runtime version and the Native AOT compiler

`pack.ps1` passes `RuntimeFrameworkVersion=<RuntimeVersion>` to every publish. That fixes
the runtime inside the app (`Microsoft.NETCore.App` and `Microsoft.WindowsDesktop.App`) and
the Native AOT compiler (`Microsoft.DotNet.ILCompiler`) to one patched version, whatever SDK
builds the release:

- The SDK otherwise ships the runtime it was released with. SDK 10.0.202 (the development
  machine) would ship runtime 10.0.6, which has known vulnerabilities (for example
  GHSA-p3jp-9v83-76w9, fixed in 10.0.14).
- With that SDK the implicit ILCompiler 10.0.6 is flagged by NuGetAudit and the AOT publish
  fails. Pinning a patched version fixes the cause; turning NuGetAudit off would have shipped
  the vulnerable runtime code inside the bridge.

When .NET ships a patch (usually monthly), raise `-RuntimeVersion`'s default in
`build/pack.ps1` and the table above. Any 10.0 SDK can build with a newer runtime; the
packs are downloaded from NuGet.

The script also puts the Visual Studio Installer folder on `PATH` when needed: the C++
tools' `vcvarsall.bat` calls `vswhere.exe` from `PATH`, which a plain shell may not have.

## How updates reach users

- **Install.** `Setup.exe` installs for the current user into `%LocalAppData%\LocalMcp`
  (the app itself in `current\`), adds Start menu and desktop shortcuts and starts the app.
  No administrator rights and no .NET install are needed.
- **Checking.** When the app runs from an installation, it checks the GitHub releases of
  `wex/local-mcp` 30 seconds after start-up and then every 24 hours, anonymously (the
  releases are public). A development build (run from `bin\` or a copied folder) never
  checks; the About page says so.
- **Portable copies.** A portable copy with a `project\` folder (the portable zip from
  v0.10.0, or a copy made with "Create a portable copy") never checks for updates and
  never downloads one, although `Update.exe` is in its folder. It is updated by hand:
  unpack the newer portable zip and move `project\` into it. See
  [portable.md](portable.md#updating). A portable copy from v0.9.0 or before has no
  `project\`; it checks and updates like an installed copy, and stays that way.
- **Downloading.** A newer stable version is downloaded in the background (the delta
  package when possible).
- **Installing only with the user.** Nothing is installed until the user clicks "Restart to
  update" on the About page. The app then starts Velopack's updater, exits normally (every
  agent session ends) and the updater replaces `current\` and starts the new version. A
  downloaded update is not applied silently at the next start either
  (`SetAutoApplyOnStartup(false)` in `Program.cs`); the About page offers it again.
- **Errors** (offline, GitHub rate limit, disk full) are shown on the About page and
  logged; the app keeps running. "Check for updates" retries at once.
- **Running bridges.** Clients may have `local-mcp-bridge.exe` running from `current\`.
  The updater stops processes running from that folder before it replaces it; clients start
  the bridge again on their next call.
- **Uninstall** (Windows Settings, Apps) removes `%LocalAppData%\LocalMcp`, the shortcuts
  and, if it points at this installation, the "Start with Windows" entry. The app's own
  folders stay: settings, profiles and secrets in `%AppData%\local-mcp`, and the activity
  log, saved workspaces and the Python runtime in `%LocalAppData%\local-mcp`. Client
  configurations that point at the bridge are left as they are.

> **Install folder and data folder.** Velopack installs into `%LocalAppData%\<pack id>` and
> deletes that whole folder on uninstall, and `Setup.exe` run over an existing non-empty
> folder offers "overwrite/repair" and then replaces it. That is why the pack id is
> `LocalMcp` and not `local-mcp`, the name of the app's data folder
> (`AppPaths.DataDirectory`). The pack id can never change: installed copies update only
> within the same one.

## Signing

Releases are signed with a self-signed code-signing certificate, held in the repository
secrets since 2026-12-10 (v0.4.0 was the first signed release):

| | |
| --- | --- |
| Subject | `CN=local-mcp` |
| Valid until | 2029-12-10 |
| Thumbprints | In every signed release's notes ("Signature"), from v0.6.0 |
| Public certificate | `local-mcp-codesign.cer`, attached to every signed release from v0.6.0 |

**What it gives.** Every binary of a release (`LocalMcp.exe`, `local-mcp-bridge.exe`,
`LocalMcp.ScriptWorker.exe`, the app's own DLLs, `Update.exe` and `Setup.exe`) carries a
timestamped signature by the same key. Anyone can check that a download has not been
changed since it was built and that two releases come from the same place, by comparing the
signer's thumbprint. Machines that trust the certificate (next section) see `local-mcp` as
a verified publisher.

**What it does not give.** Windows does not trust a self-signed certificate by itself, so
everyone else sees the signature as "not trusted" and SmartScreen still warns on
`Setup.exe` ("Windows protected your PC"). Public trust needs a publicly trusted
certificate through a cloud signing service ("Which kind of certificate" below); the
workflow needs no change for it beyond its signing step.

Without the signing secrets the workflow skips the signing, checking and certificate steps,
and the release is unsigned.

### What the workflow checks

- **Signing certificate.** Imports the PFX, prints the certificate's subject and expiry,
  and exports its public part to `artifacts/local-mcp-codesign.cer` with
  `build/export-certificate.ps1`, which prints the SHA-256 and SHA-1 thumbprints and writes
  the release notes' "Signature" section.
- **Verify signatures** (after `pack.ps1`, before anything is published).
  `build/verify-signatures.ps1` checks `LocalMcp-win-Setup.exe`, and `LocalMcp.exe`,
  `local-mcp-bridge.exe`, `LocalMcp.ScriptWorker.exe` and the updater both inside the full
  package (`lib/app/`, what the installer and the updater install) and in the portable zip.
  Each must be signed, unchanged since signing, timestamped, and signed by the imported
  certificate. The chain is not trusted on the runner (Windows reports `UnknownError`, an
  untrusted root), so the script compares the signer's thumbprint instead of requiring
  `Valid`. The publish folder (`artifacts/publish`) is not checked: `vpk pack` signs copies
  of its files and leaves the folder itself unsigned. The portable zip must also hold
  `project/project.json` (not signed, only present; `pack.ps1` has already checked its
  content).
- **Attach the certificate.** After `vpk upload`, `build/publish-signature.ps1` uploads
  `local-mcp-codesign.cer` to the release and appends the "Signature" section (subject,
  thumbprints, how to check, a link to "Trusting the certificate") to the notes, keeping
  everything already there. Re-running it replaces its own section.

All three scripts run locally too, for example
`./build/verify-signatures.ps1 -Version 1.2.3 -OutputDir C:\temp\local-mcp-release -Thumbprint <sha1>`
after a signed local `pack.ps1`.

### Trusting the certificate

**Check the thumbprint.** The SHA-256 thumbprint is in the release notes' "Signature"
section and stays the same for every release until the certificate is renewed. In
PowerShell, next to the downloaded files:

```
(Get-AuthenticodeSignature .\LocalMcp-win-Setup.exe).SignerCertificate.GetCertHashString('SHA256')
(Get-PfxCertificate .\local-mcp-codesign.cer).GetCertHashString('SHA256')
```

Both must print the thumbprint from the release notes. `Get-AuthenticodeSignature` reports
the status `UnknownError` (the chain ends in a root that is not trusted) until the
certificate is trusted; `HashMismatch` or `NotSigned` means the file is not what was
released. With the repository at hand, `./build/verify-signatures.ps1 -Path
.\LocalMcp-win-Setup.exe -CertificatePath .\local-mcp-codesign.cer` does the same check.
In Explorer: the file's Properties, Digital Signatures, Details, View Certificate, Details
(Windows shows the SHA-1 thumbprint there, also in the release notes).

**Trust it on your own machine** (current user, no administrator rights):

```
Import-Certificate -FilePath .\local-mcp-codesign.cer -CertStoreLocation Cert:\CurrentUser\TrustedPublisher
Import-Certificate -FilePath .\local-mcp-codesign.cer -CertStoreLocation Cert:\CurrentUser\Root
```

Windows asks you to confirm the second one. A self-signed certificate is its own root, so
Authenticode reports the signature as `Valid` only once the certificate is in Trusted Root
Certification Authorities; Trusted Publishers lets policies that ask for a trusted publisher
(for example PowerShell's `AllSigned`, AppLocker and Office) accept it. Trusted People alone
is not enough: Windows still reports an untrusted root. To undo, remove the certificate from
both stores (`certmgr.msc`, or `Remove-Item Cert:\CurrentUser\Root\<sha1>` and
`Cert:\CurrentUser\TrustedPublisher\<sha1>`).

**Trust it on many machines** with Group Policy (Computer Configuration, Policies, Windows
Settings, Security Settings, Public Key Policies: "Trusted Root Certification Authorities"
and "Trusted Publishers") or an Intune trusted certificate profile.

Only do this on machines you manage and if you trust whoever holds the repository secrets:
a trusted root can vouch for anything signed with its key, other certificates included.
SmartScreen may still warn on a downloaded `Setup.exe` even then: its reputation check is
Microsoft's, not the machine's.

### Which kind of certificate

Since June 2023 the CA/Browser Forum requires the private key of every publicly trusted
code-signing certificate (OV and EV) to be generated and kept in a hardware module (a USB
token or an HSM). A CA therefore no longer issues one as an exportable PFX, and the PFX
path below fits only two cases:

| Certificate | Signs? | SmartScreen for other people | Use |
| --- | --- | --- | --- |
| Self-signed (below) | Yes | Still warns: nobody trusts it unless they import it | Internal use, or machines you manage (deploy the certificate with Group Policy or Intune) |
| From your organisation's own CA | Yes | Still warns outside machines that trust that CA | Company-internal distribution |
| Publicly trusted OV/EV | Not as a PFX | Trusted; SmartScreen reputation still builds up over downloads | Use a cloud signing service instead (below) |

For public distribution use a cloud signing service: Azure Artifact Signing (formerly
Trusted Signing; organisations in the EU qualify, individual developers only in the USA and
Canada; a paid Azure subscription, about USD 10 a month for the Basic tier) or a CA's cloud
HSM (for example DigiCert KeyLocker or SSL.com eSigner), whose tools sign from CI.

### Creating a self-signed certificate

On Windows, in PowerShell (no administrator rights needed):

```
$cert = New-SelfSignedCertificate -Type CodeSigningCert `
    -Subject "CN=local-mcp" -FriendlyName "local-mcp code signing" `
    -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
    -KeyExportPolicy Exportable -NotAfter (Get-Date).AddYears(3) `
    -CertStoreLocation Cert:\CurrentUser\My

$password = Read-Host -AsSecureString "Password for the PFX"
Export-PfxCertificate -Cert $cert -FilePath .\codesign.pfx -Password $password
Export-Certificate -Cert $cert -FilePath .\codesign.cer    # public part, for machines that should trust it
```

Keep `codesign.pfx` and its password out of the repository and delete local copies you do
not need; anyone with both can sign as you. Then add the secrets (next section) and remove
the certificate from your own store if you do not sign locally:
`Remove-Item Cert:\CurrentUser\My\$($cert.Thumbprint)`.

To make a machine trust the signature, see "Trusting the certificate" above. A new
certificate has new thumbprints: say so in the next release's notes, since users compare
against the old ones.

### A certificate file (PFX)

Add under Settings, Secrets and variables, Actions:

| Name | Kind | Value |
| --- | --- | --- |
| `WINDOWS_CERTIFICATE_PFX_BASE64` | secret | The `.pfx` file (certificate and private key), base64 |
| `WINDOWS_CERTIFICATE_PASSWORD` | secret | The `.pfx` password |
| `SIGNING_TIMESTAMP_URL` | variable, optional | RFC 3161 timestamp server; default `http://timestamp.digicert.com` |

```
[Convert]::ToBase64String([IO.File]::ReadAllBytes("codesign.pfx")) | gh secret set WINDOWS_CERTIFICATE_PFX_BASE64 --repo wex/local-mcp
gh secret set WINDOWS_CERTIFICATE_PASSWORD --repo wex/local-mcp   # prompts for the value
```

`gh secret set` reads the value from standard input or prompts for it, so neither value
lands in the shell history. Check with `gh secret list --repo wex/local-mcp`; the next tag
signs the release, and the workflow log shows the certificate's subject, expiry date and
thumbprints.

The workflow imports the PFX into the runner's user certificate store and passes
`/sha1 <thumbprint> /s My /fd sha256 /tr <timestamp> /td sha256` to `vpk pack --signParams`,
so the password never appears on a command line. `vpk` signs every unsigned binary in the
app, `Update.exe` and `Setup.exe` with `signtool.exe`.

Locally: `./build/pack.ps1 -Version 1.2.3 -SignParams '/f C:\certs\codesign.pfx /p <password> /fd sha256 /tr http://timestamp.digicert.com /td sha256'`
(use paths without spaces; Windows PowerShell 5.1 passes embedded quotes badly).

Certificates whose key lives on a hardware token (the norm for OV and EV certificates
issued since 2023) cannot be exported to a PFX; use a cloud signing service instead.

### Azure Trusted Signing (Artifact Signing)

`pack.ps1 -AzureTrustedSignFile <metadata.json>` passes the file to
`vpk pack --azureTrustedSignFile`. To use it in the workflow:

1. Create the signing account and certificate profile in Azure, and an app registration
   (or a federated identity for GitHub OIDC) with the "Trusted Signing Certificate Profile
   Signer" role on the profile.
2. Add secrets `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET` (read by
   `DefaultAzureCredential` from the environment).
3. Replace the "Signing certificate" step with one that writes `metadata.json`:

   ```json
   {
     "Endpoint": "https://<region>.codesigning.azure.net",
     "CodeSigningAccountName": "<account>",
     "CertificateProfileName": "<profile>"
   }
   ```

   and pass `-AzureTrustedSignFile <path>` to `pack.ps1`, with the three `AZURE_*` secrets in
   the Pack step's `env`.

Try it with a tag on a fork first: this path has not been run yet.
