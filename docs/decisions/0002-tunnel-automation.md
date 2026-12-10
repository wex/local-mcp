# 0002 Tunnel automation: a fixed public URL without CLI commands

Status: **accepted** 2026-12-10 (decisions 1 and 2 of section 5: ngrok first, Cloudflare
named tunnel second, Dev Tunnels stays manual; the app may run a tunnel agent the user
installed, never bundling one). Decision 3, asking Microsoft, is open. This changes
decision 0001 §4.2, under which the app "ships and runs no tunnel". Built in Wave 6 (PLAN
section 7d, WP 6A).

All sources were read 2026-12-10; the page's own date is in brackets where it shows one.

## 1. Context

Since v0.3.0 cloud clients reach the remote listener (`127.0.0.1:47822/mcp`) through a
tunnel the user runs by hand (decision 0001 §4.2). The user wants the app to set up a
tunnel with a **fixed** HTTPS URL by itself. A fixed URL matters: it is the OAuth
`issuer` and `resource`, and the Host the remote listener accepts, so a changing URL
breaks every connected client.

## 2. Findings

| | Dev Tunnels | ngrok | Cloudflare named tunnel | Tailscale Funnel |
| --- | --- | --- | --- | --- |
| Fixed URL | Yes (`<id>-<port>.<region>.devtunnels.ms`; deleted after 30 days unhosted) | Yes: one free assigned dev domain (`*.ngrok-free.app`); chosen names on paid plans | Yes, on the user's own Cloudflare domain | Yes (`machine.tailnet.ts.net`) |
| Sign-in an app can drive | CLI: browser or device code (`devtunnel user login`), expires every few days. .NET SDK (MIT, `Microsoft.DevTunnels.Connections` 1.3.85 [2026-12-02]) can host in-process, but sign-in for third-party apps is undocumented (issues #557, #709) | Authtoken pasted from the dashboard; no OAuth or device flow | API token pasted (Tunnel Edit + DNS Edit), then a run token; Cloudflare OAuth for third-party apps exists [2026-06-03] but tunnel scopes are unconfirmed | Tailscale's own client and login |
| Licence / terms | **EULA (public preview) allows use only with Visual Studio-family products to develop and test**, and forbids combining it with apps for others; Microsoft declined to widen it (#489, 2024-11) | Agent may be redistributed only where you hold the account; the user installs it (winget `Ngrok.Ngrok`) [ToS 2026-03-02] | cloudflared is Apache-2.0; may be downloaded by the app | Personal plan non-commercial |
| Browser interstitial | First HTML GET (skippable header) | HTML GETs on free plans (skippable header) | None | None |
| Limits | 5 GB/month, 1500 req/min/port; a 60 s timeout reported (#694) | Free: about 1 GB and 20k requests a month, 5 min idle; pricing page now says "$5 one-time credit" (conflict) | 125 s proxy read timeout | Unpublished |
| Host reaching the app | Rewritten to `localhost` | Public host | Public host or configured | Public host |

Also checked: Anthropic MCP tunnels (Enterprise, Linux containers) and OpenAI Secure MCP
Tunnel (ChatGPT only) do not fit a single Windows desktop user; zrok, Pinggy, localtonet
and bore are weaker (interstitials, short-lived free URLs, paid subdomains, no HTTPS).

## 3. Options

1. **ngrok, driven as a child process** (user installs the agent; the app runs it).
2. **Cloudflare named tunnel** for users with a domain on Cloudflare (the app creates the
   tunnel and DNS record through the API and runs cloudflared).
3. **Dev Tunnels automated** (CLI or SDK): technically the best fit and free, but not
   allowed by the current EULA for this use.
4. Keep the manual route only (today).

## 4. Recommendation

- **ngrok first, Cloudflare second, Dev Tunnels stays manual** until Microsoft allows
  use outside the Visual Studio family (ask on dev-tunnels issue #709). Since Wave 8
  (2026-12-10) Dev Tunnels is not shown in the app at all until this is settled; a user
  can still run it by hand. If it does,
  Dev Tunnels through its CLI becomes the first choice (real browser sign-in, free).
- **The app runs, but does not ship, the tunnel agent.** ngrok: the user installs it
  (an "Install with winget" button that runs a visible command only on the user's click).
  cloudflared: the app may download it from GitHub releases. Before every start the app
  checks the binary's Authenticode signature and signer.
- **Secrets:** the ngrok authtoken or Cloudflare run token is stored with DPAPI like
  profile passwords and passed to the child process only as an environment variable
  (`NGROK_AUTHTOKEN`, `TUNNEL_TOKEN`), never on the command line or in a config file. The
  app writes its own agent config with the local inspector and agent API off (they
  capture `Authorization` headers on an unauthenticated local port).
- **Lifecycle:** the tunnel runs only while the app runs and remote access is on, in a
  Job Object that kills it with the app; it is stopped by the kill switch; no service,
  no logon task. The public URL it reports becomes the remote listener's public URL. If
  it ever differs from the stored one, the app warns and does not switch silently.
- **Status** on the Clients page and in the tray: not installed, not signed in,
  starting, online (URL, since when, last remote request, reachability), error (bad
  token, quota, URL in use), stopped.
- The remote listener's protections (0001 §4.3) stay mandatory: a fixed URL is found by
  scanners.

## 5. Decisions for the user

1. ngrok as the first automated provider, Cloudflare (own domain) second, Dev Tunnels
   manual until Microsoft clarifies its licence.
2. The app may run a tunnel agent the user installed (ending 0001 §4.2's "runs no
   tunnel"), still never bundling one.
3. Whether to ask Microsoft on dev-tunnels #709 (the user posts; the app's name and use
   would be public).

## 6. Unknowns to test hands-on

- ngrok: the real free quota; the interstitial on the OAuth authorize page; long
  responses against the 5 minute idle timeout; whether ChatGPT and Claude.ai accept
  `ngrok-free.app` URLs.
- Cloudflare: OAuth scopes for tunnels and DNS; whether releases publish SHA256 hashes.
- All: whether cloud clients reach each tunnel domain; Authenticode signer names to pin.

## Sources

- Dev Tunnels EULA (public preview), https://aka.ms/devtunnels/tos [PDF 2024-09-27]
- microsoft/dev-tunnels, https://github.com/microsoft/dev-tunnels, issues #489, #557, #686, #694, #709 [2024-10 to 2026-11-29]
- NuGet Microsoft.DevTunnels.Connections and .Management 1.3.85 [2026-12-02]
- Dev Tunnels CLI reference, https://learn.microsoft.com/en-us/azure/developer/dev-tunnels/cli-commands [2026-11-26]; limits, https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/azure-subscription-service-limits#dev-tunnels-limits [2026-09-29]
- Aspire Dev Tunnels integration, https://aspire.dev/integrations/devtools/dev-tunnels/
- ngrok agent SDKs https://ngrok.com/docs/agent-sdks/, free plan limits https://ngrok.com/docs/pricing-limits/free-plan-limits, pricing https://ngrok.com/pricing, terms https://ngrok.com/tos [2026-03-02], agent API https://ngrok.com/docs/agent/api
- Cloudflare Tunnel https://developers.cloudflare.com/tunnel/get-started/ [2026-12-03], OAuth https://developers.cloudflare.com/fundamentals/oauth/ [2026-08-14], public OAuth clients changelog [2026-06-03], cloudflared releases https://github.com/cloudflare/cloudflared/releases [2026.12.0]
- Tailscale Funnel https://tailscale.com/kb/1223/funnel
- winget manifests https://github.com/microsoft/winget-pkgs (Microsoft.devtunnel, Ngrok.Ngrok, Cloudflare.cloudflared)
- Anthropic MCP tunnels https://claude.com/docs/connectors/mcp-tunnels/overview
