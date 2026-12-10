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
3. Restores, builds and runs every test in Release, like CI.
4. Downloads the previous release's full package (`vpk download github`), so `vpk pack`
   can build a delta package. On the first release there is none; that is only a warning.
5. If the signing secrets exist, imports the certificate (see "Signing").
6. Runs `build/pack.ps1 -Version <version>` (next section).
7. Uploads the release with `vpk upload github --publish` to a GitHub release named
   `local-mcp <version>` on the tag, with the workflow's `GITHUB_TOKEN`
   (`permissions: contents: write`). No other secret is needed.

The release assets:

| File | Purpose |
| --- | --- |
| `LocalMcp-win-Setup.exe` | The installer users download |
| `LocalMcp-win-Portable.zip` | The app in a folder, for people who do not want to install |
| `local-mcp-<version>-full.nupkg` | Full update package |
| `local-mcp-<version>-delta.nupkg` | Delta from the previous release (not on the first release) |
| `releases.win.json`, `RELEASES`, `assets.win.json` | The feed the updater reads |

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
4. Runs `vpk pack` (pack id `local-mcp`, main exe `LocalMcp.exe`) into
   `<OutputDir>\releases`, and checks that a `Setup.exe` came out. `--icon
   assets/local-mcp.ico` gives `Setup.exe` and `Update.exe` the app icon.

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

- **Install.** `Setup.exe` installs for the current user into `%LocalAppData%\local-mcp`
  (the app itself in `current\`), adds Start menu and desktop shortcuts and starts the app.
  No administrator rights and no .NET install are needed.
- **Checking.** When the app runs from an installation, it checks the GitHub releases of
  `wex/local-mcp` 30 seconds after start-up and then every 24 hours, anonymously (the
  releases are public). A development build (run from `bin\` or a copied folder) never
  checks; the About page says so.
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
- **Uninstall** (Windows Settings, Apps) removes `%LocalAppData%\local-mcp`, the shortcuts
  and, if it points at this installation, the "Start with Windows" entry. Settings,
  profiles and secrets in `%AppData%\local-mcp` stay. Client configurations that point at
  the bridge are left as they are.

> **Data folder.** The app keeps its machine-local data (activity log, workspaces) in
> `%LocalAppData%\local-mcp` too (`AppPaths.DataDirectory`), which is Velopack's install
> folder for the pack id `local-mcp`. Velopack deletes that whole folder on uninstall, and
> `Setup.exe` run over an existing non-empty folder offers "overwrite/repair" and then
> replaces the folder. Until the data moves elsewhere (see the release work package's
> report), the activity log is lost on uninstall or reinstall.

## Signing

Releases are not signed yet, so SmartScreen warns on `Setup.exe`. The workflow signs as soon
as a certificate is in the repository secrets; nothing else has to change.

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

To make a machine trust the signature, import `codesign.cer` into its "Trusted Publishers"
and "Trusted Root Certification Authorities" stores (for many machines, with Group Policy
or Intune). Only do this on machines you manage: a trusted root can vouch for anything
signed with that key.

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
signs the release, and the workflow log shows the certificate's subject and expiry date.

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
