# 0001 Cloud clients: reaching the local MCP server from ChatGPT and Microsoft 365 Copilot

Status: **proposed** (spike for work package 4B, 2026-12-10). Nothing in this record is built.
The user approves or changes it before any remote access is written.

Every claim about a third-party product carries a source tag such as [S3]. The tags are
listed at the end with the URL, the date the page was read (all 2026-12-10) and the page's
own date where it shows one. "Unconfirmed" means no primary source said so.

## 1. Context

local-mcp gives agents guarded SQL access to the user's databases, a DuckDB workspace,
shared folders and sandboxed JavaScript (SPEC 1, 5). Local clients use the stdio bridge
over a per-user named pipe. Since 4A there is also Streamable HTTP. It is off by default,
listens on `127.0.0.1`/`[::1]:47821/mcp`, uses a static bearer token per client, refuses a
non-loopback peer, `Host` or `Origin`, and maps one MCP HTTP session to one app session in
`Stateful` mode (SPEC 4.1; `src/LocalMcp.Server/Transport/Http/`).

Cloud clients run in the vendor's cloud, not on the user's machine. To reach the app they
need a public HTTPS URL, which in practice means a tunnel. PLAN 7b sets three conditions:
the app never listens on a public interface, it ships no tunnel, and a remote client gets a
stricter policy.

What exists today and matters here:

- **Client identity.** `IClientTokenStore` holds per-client tokens (label, last use, revoke).
  An HTTP session is bound to its token id and carries an authenticated label
  (`ClientSession.IsAuthenticated`).
- **Writes.** `WriteGate` applies the profile's write mode (`never`/`ask`/`allow`).
  `IApprovalService` shows the desktop prompt, and an unanswered prompt is denied after
  2 minutes. A saved script can carry a pre-approval.
- **Global switches.** `Profile.EnabledForAgents` and the global pause (`IPauseState`).
- **Activity log.** `ActivityEntry` records the client label and session for each call. It
  has no remote marker.
- **No per-client policy.** Every authenticated client sees every enabled profile, every
  tool and every shared folder.

## 2. Findings

### 2.1 Clients

| | ChatGPT | Copilot Studio | M365 Copilot declarative agent | Claude.ai (for comparison) |
| --- | --- | --- | --- | --- |
| User-supplied MCP URL | Yes, on Business and Enterprise/Edu, web only. Admins and owners create and publish; on Enterprise, RBAC can let members create [S1]. Plus and Pro are unclear: the pricing page lists "Developer mode (beta)" for them [S2], the help article names only Business, Enterprise and Edu [S1] | Yes: an MCP onboarding wizard on the agent's Tools page [S9] | Yes, as a `RemoteMCPServer` plugin in the manifest (Agents Toolkit / WIQD). Sideloading needs custom app upload enabled [S15] | Yes, on every plan including Free (one connector). On Team and Enterprise, an Owner adds it [S21] |
| Transport | Streamable HTTP and SSE [S4] | Streamable HTTP only. SSE has not been supported since August 2025 [S9] | Streamable HTTP. Cowork plugins need TLS 1.2+ and tool calls under 30 s [S18] | Streamable HTTP. SSE is being deprecated [S21] |
| Static API key / header | **No**: it "cannot present custom API keys" [S3] | **Yes**: an API key in a header (any name) or a query parameter, supplied by the agent's user [S9] | **No**: API keys are "Not supported" for MCP plugins [S13] | **Yes**: `authorization`, `x-api-key` and `x-auth-token` work; other names need Anthropic's approval [S22] |
| OAuth | OAuth 2.1 + PKCE S256: CIMD (preferred), DCR, or a predefined client. Sends `resource` on both requests. No `client_credentials` [S3] | DCR with discovery, DCR with manual endpoints, or manual client id/secret. CIMD is not mentioned [S9] | DCR (the AS must issue a client secret; RFC 9728 and RFC 8414 required), auth code, or Entra SSO [S13][S14] | CIMD (only if the AS lists `none` among token auth methods), DCR, or an own client. Callback `https://claude.ai/api/mcp/auth_callback` [S22] |
| No auth | Yes, also per tool (`noauth`) [S3] | Yes [S9] | Yes [S13] | Yes [S22] |
| Calls from | OpenAI egress ranges, which change; refresh them automatically [S8]. OpenAI also presents a client certificate (SAN `mtls.prod.connectors.openai.com`) [S3] | Power Platform connector infrastructure, so DLP policies apply [S9]. The egress IP list is unconfirmed for MCP | Documented egress IPs, which can change with 7 days' notice [S59] | `160.79.104.0/21` [S22]; [S24] also lists `153.61.208.0/20` |
| Public HTTPS | Required. For a developer machine, OpenAI recommends its own **Secure MCP Tunnel** [S1][S6] | Required in practice; the on-premises gateway is not documented for MCP [S58, community] | "Must reach the ... server over the internet". Microsoft's local-debug guidance is Dev Tunnels with `--allow-anonymous` [S16] | Port 443 only [S21]. Recommends Cloudflare Tunnel or ngrok, with auth kept on [S23] |
| Admin gating | Workspace admin [S1] | Environment, DLP and licence (Copilot Credits; free for M365 Copilot-licensed internal use) [S9][S12] | Tenant settings for custom app upload and Copilot access [S15] | Owner on Team and Enterprise [S21] |

Other routes:

- **Microsoft 365 Copilot chat.** There is no documented way for a user to add an arbitrary
  MCP URL. Federated connectors need a Global or AI Administrator [S17].
- **Windows On-device Agent Registry.** Still prerelease. Its named consumers are Windows
  Settings, GitHub Copilot in VS/VS Code and Agent Framework, not Microsoft 365 Copilot.
  A packaged server needs MSIX identity and a Trusted Root certificate [S19][S20].
  It is not a route for this package.

### 2.2 MCP authorization (current revision 2026-07-28 [S26])

The **MCP server** (resource server) must:

- serve RFC 9728 Protected Resource Metadata with `authorization_servers`;
- point to it from a `401` with `WWW-Authenticate: Bearer resource_metadata=...`, from the
  well-known path, or both (both is safest);
- validate each token's audience (RFC 8707) and refuse every other token;
- never pass a client's token on to another service.

It SHOULD send `scope` in the challenge and `403 insufficient_scope` for missing scope [S27].

The **authorization server** must:

- implement OAuth 2.1;
- publish RFC 8414 metadata (or OIDC Discovery);
- support PKCE S256 and advertise it;
- use HTTPS endpoints, match redirect URIs exactly, and rotate public clients' refresh
  tokens [S27].

It SHOULD return the RFC 9207 `iss` parameter. ChatGPT uses its stable redirect URI only
when it does [S3].

Client registration [S28]:

- **CIMD** is SHOULD.
- **DCR** is MAY and *deprecated* in 2026-07-28, but kept for at least 12 months.
- Clients try a pre-registered client first, then CIMD, then DCR.
- An AS that supports CIMD must check the fetched `client_id` and `redirect_uris`, and
  should guard against SSRF.

**C# SDK 2.4.1** [S32]:

- `AddMcp()` registers `McpAuthenticationHandler`. It serves the PRM document and adds the
  `resource_metadata` challenge, but authenticates nothing itself; it forwards to another
  scheme.
- If `Resource` is not set explicitly, the handler builds it from the request's
  scheme and host. Behind a tunnel, that gives the wrong value.
- There is no authorization server in the SDK. `tests/ModelContextProtocol.TestOAuthServer`
  is a test fixture only.

**.NET authorization-server libraries:**

- **OpenIddict** (Apache-2.0) handles `resource`, but CIMD (#2552) and DCR (#2404) are still
  open issues [S33].
- **Duende** is commercial. Whether its community licence allows redistribution in a desktop
  app is unconfirmed [S34].

**What is minimal for a single-user desktop app:**

- the PRM document;
- AS metadata (`issuer`, endpoints, `code_challenge_methods_supported: ["S256"]`,
  `client_id_metadata_document_supported`, `token_endpoint_auth_methods_supported`
  including `none` and `client_secret_post`);
- `/authorize` with consent;
- `/token` with refresh rotation;
- a CIMD fetcher;
- `/register` (DCR), because Copilot Studio and M365 support only DCR among the dynamic
  options.

Everything sits on the public tunnel origin, because both the user's browser and the
vendor's cloud must reach it. There is one user and only a handful of clients, so
access tokens can be opaque random values stored as hashes, exactly like today's client
tokens. No JWT or signing key is needed. A small built-in AS is realistic: about five
endpoints and one consent dialog. Its risk is security review, not size.

**Leaning on an external IdP instead:**

- Entra ID cannot be used with DCR for M365 plugins [S14].
- Cloudflare Access managed OAuth can act as an MCP-compatible AS in front of the tunnel
  [S46], but it needs a domain on Cloudflare and ties the feature to one tunnel vendor.
- Neither removes the need for a stricter policy in the app.

### 2.3 Tunnels

| | Microsoft Dev Tunnels | Cloudflare Tunnel | ngrok | Tailscale Funnel |
| --- | --- | --- | --- | --- |
| Install | `winget install Microsoft.devtunnel` or a single exe. Hosting needs a Microsoft, Entra or GitHub login [S35] | `winget` or MSI. Can run as a Windows service [S42] | `winget`/zip, single exe. Free account and authtoken; can run as a service [S54] | The Tailscale client (service) and a tailnet [S55] |
| Persistent URL | Yes, with `devtunnel create`. Deleted after 30 days unused (configurable). No custom domain [S37] | Named tunnel: yes, but needs **a domain on Cloudflare** [S43]. Quick tunnel: no account, but a new URL on every run, no SSE, testing only [S44] | One free static dev domain [S49] | Yes, `machine.tailnet.ts.net` on ports 443, 8443 and 10000 [S55] |
| Auth in front | Private (browser login), Entra/GitHub, or anonymous. Connect tokens (`X-Tunnel-Authorization`) expire after 24 h [S36][S38] | Access: service tokens use two headers, or one JSON value in `Authorization` [S45]; managed OAuth [S46] | Traffic policy: JWT validation and header expressions [S51]. The OAuth action is a browser flow | None [S57] |
| Fits a cloud MCP caller? | Anonymous only (tokens expire daily) | Service tokens: no (ChatGPT sends no headers; Copilot sends one header that the app needs). Managed OAuth: yes | Header/JWT checks would need the app's own tokens; in practice anonymous | Anonymous only |
| Host reaching the app | Rewritten to `localhost` (Origin too) by default [S40, SDK source]. Whether the port is kept is unconfirmed | Set with `originRequest.httpHostHeader` [S47] | Public host. Rewrite with `add-headers` [S52]; `X-Forwarded-*` added [S53] | Public `ts.net` host, no rewrite option documented (unconfirmed) |
| Interstitial | Only browser GETs that accept HTML; MCP POSTs are not affected [S36] | None | Browser GETs on the free plan only [S49] | None |
| Cost / limits | Free: 5 GB/month, 1500 requests/min/port, 16 MB body. CLI in public preview, no SLA [S39][S38] | Tunnel free; Zero Trust free up to 50 users (unconfirmed on the pricing page) | Free: 1 GB out and 20k requests/month. Paid from $10/month [S49][S50] | Personal plan free but "only suitable for non-commercial use" [S56] |
| Long responses | A 60 s HTTP timeout reported by one user (unconfirmed) [S41] | 125 s proxy read timeout, adjustable only on Enterprise [S48] | 5 min idle timeout [S53] | Not documented |

OpenAI's **Secure MCP Tunnel** is a fifth option, for ChatGPT only:

- An outbound-polling `tunnel-client` forwards to a local HTTP or stdio MCP server, with no
  public URL [S6].
- Defaults: 120 s request deadline, 600 requests/min, 10 MiB per message.
- It needs Platform-organization roles and a link to the ChatGPT workspace [S6].
- Release archives include Windows builds, but Windows support is not stated. Whether it
  can add headers to forwarded requests is not documented [S7].

**Consequence for the app's Host and Origin checks.** Every tunnel agent connects from
loopback, so the peer check says nothing about where a request really came from. Dev
Tunnels even rewrites `Host` and `Origin` to localhost, so a tunnel pointed at today's
loopback port (47821) would make remote requests look local. The app must therefore tell
remote traffic apart by **where it arrives**, not by what the headers claim (section 3.2).

### 2.4 Sessions

The 2026-07-28 revision is final [S26]. It removes `initialize` and `Mcp-Session-Id`
(SEP-2567, SEP-2575), so every request carries its version and capabilities in `_meta`
[S29][S30]. A "dual-era" server may serve both kinds of client on one endpoint [S31].
For per-client state, SEP-2567 recommends explicit handles checked against the auth
context, and keying per-user state on the token subject [S30].

SDK 2.4.1 offers `SessionMode` = `Stateless` (default), `Stateful` (refuses 2026-07-28
requests with -32022 so the client downgrades), or `StatefulForInitializeClients`
(sessions for legacy clients, stateless for new ones) [S32].

Which revision each client speaks:

- **ChatGPT:** no vendor statement. Its changelog still describes instructions "returned
  during initialization" [S5].
- **Copilot / Cowork:** no vendor statement. Cowork sends `clientInfo` "only on the
  initialize handshake" [S18], which suggests legacy sessions.
- **Copilot Studio through an on-premises gateway:** one community report says
  `Mcp-Session-Id` was lost in transit [S58].
- **Claude:** "rolling out" 2026-07-28 [S25].

Treat all of them as unknown and support both eras.

## 3. Options and trade-offs

| Option | For | Against |
| --- | --- | --- |
| **A. Anonymous tunnel, app enforces auth** (separate remote listener, remote static tokens, later a built-in OAuth AS) | Works with every client and every tunnel; one security model in one place; no tunnel lock-in | The app's endpoint is on the internet; OAuth AS to build and review |
| B. Tunnel provider's access control only (CF Access service tokens, ngrok JWT, Dev Tunnels tokens) | Nothing to build in the app | ChatGPT and M365 send no custom headers; Copilot Studio sends one, which the app needs itself; Dev Tunnels tokens expire daily |
| C. Cloudflare Access managed OAuth as the AS | Mature OAuth; DCR and discovery handled | Requires a Cloudflare domain; app must validate `Cf-Access-Jwt-Assertion`; CIMD for ChatGPT unconfirmed; Microsoft DCR needs a client secret (unconfirmed with CF) |
| D. External IdP (Entra, Auth0...) | No AS code | Entra rules out DCR [S14]; Auth0-type IdPs mean another account and setup per user; still needs audience checks and policy |
| E. OpenAI Secure MCP Tunnel for ChatGPT | No public URL, OpenAI-only reachability | ChatGPT-only; Platform org and workspace admin setup; Windows and header behaviour unconfirmed |
| F. Static bearer through the public URL (today's tokens) | Already built | Same token class as local clients; fails for ChatGPT and M365; long-lived secret in vendor storage |

## 4. Recommendation

### 4.1 Clients and order

1. **Phase 1, static remote tokens:** Copilot Studio (API-key header) and Claude.ai
   (`authorization` header). Claude.ai is not in the plan's scope. It is listed because it
   is the cheapest end-to-end test on any plan, and it gives the user remote access from
   claude.ai web and mobile.
2. **Phase 2, built-in OAuth:** ChatGPT (Business/Enterprise; CIMD, with DCR as fallback),
   then Microsoft 365 Copilot declarative agents (DCR with a client secret) for a user whose
   tenant allows custom app upload.
3. **Not planned:** Microsoft 365 Copilot chat without an admin (no route), the Windows
   On-device Agent Registry (prerelease, and M365 Copilot is not a consumer), and Secure MCP
   Tunnel. That last one is kept as an alternative to test if the built-in AS is delayed.

### 4.2 Tunnel

- **Documented first:** Microsoft Dev Tunnels (`devtunnel create --allow-anonymous`, then
  `devtunnel port create -p 47822`, then `devtunnel host`). It is free, needs no domain,
  gives a persistent URL, and is the route Microsoft documents for M365 Copilot local work
  [S16].
- **Documented second:** ngrok (free static domain; rewrite `Host` with `add-headers`).
- **For users with their own domain:** Cloudflare Tunnel. Set `httpHostHeader`; mind the
  125 s timeout.
- **Not recommended:** Tailscale Funnel (non-commercial on free) and quick tunnels
  (`trycloudflare`, which has no SSE and a changing URL).
- **What the app does:** shows the commands and checks reachability. It ships and runs no
  tunnel, which keeps the PLAN 7b rule.

### 4.3 A separate remote listener

- **Second loopback listener.** Remote access gets its own loopback port (default 47822),
  off by default, with its own switch. The tunnel points there, never at 47821. The listener
  is still bound only to `127.0.0.1`/`[::1]`.
- **Credentials do not cross.** Only *remote* credentials are accepted on 47822, and remote
  credentials are refused on 47821. A local token leaked through a vendor is useless, and a
  tunnel pointed at the wrong port does not work.
- **Host and Origin on the remote port.** `Host` must be the configured public hostname or
  a configured rewrite (`localhost[:port]`). `Origin` must be absent or the public origin.
  The authorize page is the one exception (section 4.4).
- **Local port refuses tunnel traffic.** As defence in depth, the local port refuses any
  request that carries tunnel or forwarding headers (`X-Forwarded-*`, `Forwarded`,
  `CF-Connecting-IP`, `X-Tunnel-*`, `Tailscale-Funnel-Request`, `ngrok-*`).
- **Public URL for metadata.** The app stores the public base URL, and uses it for `resource`
  and `issuer` instead of `Request.Host` (the SDK pitfall in 2.2).
- **Failed attempts.** Count failed authentications per minute and lock the remote listener
  for a while after a burst. Log every refusal.

### 4.4 Authentication

**Phase 1: remote static tokens.**

- They are created on the Clients page as kind "remote", have 256 bits of entropy, are
  stored as hashes like today's tokens, and are shown once.
- Accepted as `Authorization: Bearer <t>` or `X-Api-Key: <t>`, because which header
  Copilot Studio can actually use is an open test (section 5).
- Never accepted in a query string, even though Copilot Studio offers that [S9][S22].
- Each token has an optional expiry. The page shows when it was last used.

**Phase 2: built-in OAuth 2.1 authorization server** on the remote listener:

- **Endpoints:** PRM and AS metadata, `/authorize`, `/token` (authorization code + PKCE S256,
  refresh with rotation), a CIMD fetch, and DCR (public clients, plus confidential clients
  for Microsoft).
- **Tokens:** `iss` in authorization responses. Opaque access tokens valid for 1 hour, bound
  to `resource`. Refresh tokens valid for 30 days, revocable per grant.
- **Consent happens on the desktop, not in the browser.** `/authorize` works only during a
  **pairing window** that the user opens on the Clients page ("Connect ChatGPT...",
  10 minutes). The browser page shows a short code and "approve in local-mcp". The WPF dialog
  shows the client name, the redirect host and the same code, and asks for the policy to
  apply. Outside a pairing window, `/authorize` refuses.
- **Allowed redirect hosts:** CIMD and DCR registrations are accepted only for redirect hosts
  on a list that ships with the app (`chatgpt.com`, `claude.ai`, plus Microsoft's callback
  hosts once the tests in section 5 have recorded them). The user can add more.
- **Build it in-house, not on OpenIddict.** It is about five endpoints, with no CIMD gap to
  work around and no new dependency. It needs a security review before release (user
  decision, section 6).

**Not used:**

- mTLS or OpenAI's client certificate: every tunnel terminates TLS, so the app never sees it.
- Vendor IP allowlists: through a tunnel, the address comes from a forwarding header the app
  cannot verify. These could become an optional extra check per tunnel later.

### 4.5 Sessions

- **Accept both eras.** The remote listener uses `SessionMode.StatefulForInitializeClients`.
  The local listener stays as it is until the 2026-07-28 change is made there too.
- **One app session per remote grant.** For remote clients, the app session belongs to the
  **credential**, not to the MCP session. That means one `ClientSession` per remote token,
  or per OAuth grant (refresh-token family). It is created on the first request and kept for
  the idle timeout (default 30 minutes).
- **What attaches to it.** Legacy MCP sessions and sessionless requests from that credential
  all attach to the same app session. Its workspace therefore survives the new MCP sessions
  that cloud clients open per conversation (the observed pattern in [S58]; unconfirmed per
  client).
- **When it ends.** Revoking the credential, the kill switch or turning remote access off
  ends the app session at once.
- **Trade-off:** two parallel conversations from the same client share one workspace. The
  setup page says so. This follows SEP-2567's advice to key state on the token subject.

### 4.6 Policy for remote clients

Remote clients get the PLAN 7b minimum, made concrete:

| Rule | Exists today | To build |
| --- | --- | --- |
| Profile allowlist per client (default: none) | `EnabledForAgents` only | Per-client allowlist. A session-scoped view of `IProfileStore` filters `list_profiles` and refuses other profiles with `UNKNOWN_PROFILE`, so a profile's existence is not revealed |
| Read-only by default | Write mode per profile | Per-client "writes" (default off). When off, `db_exec`, `run_saved_script` with writes and writes from `run_js` are hidden from `tools/list` and refused. When on, `allow` is treated as `ask` for remote clients. Remote writes are not offered in v1 (see the timeouts below) |
| No shared-folder writes | Shared folders are per user | Remote clients get no `workspace_export`, `workspace_save` to a folder, or `workspace_import` by default. Reading a folder is a per-client opt-in, because a file sent to a cloud agent leaves the machine |
| Approvals on the desktop | `IApprovalService`, 2 min | The prompt says "remote client". A remote write is never pre-approved by a saved script |
| Lower caps | Limits per profile | Per-client caps on rows, bytes and time, defaulting below the local ones (e.g. 25 s, to stay under the vendor and tunnel timeouts) |
| Marked in the activity log | Client label | `ActivityEntry` gets an origin field (`pipe`/`http`/`remote`); the Activity page shows and filters it |
| Kill switch | Global pause; token revoke | A "Remote access" switch on the Clients page and in the tray stops the remote listener and ends remote sessions. Revoke per client |
| Data leaves the machine | — | A notice on each remote client's setup, and confirmation on first enable |
| Tool list per principal | One list | `tools/list` filtered by the client's policy (allowed per principal [S30]) |

**Timeouts that affect remote calls:**

| Limit | Value |
| --- | --- |
| Approval prompt (app) | 2 min |
| Cloudflare proxy read timeout | 125 s [S48] |
| OpenAI Secure MCP Tunnel deadline | 120 s [S6] |
| Cowork tool call | under 30 s [S18] |
| Dev Tunnels (reported, unconfirmed) | 60 s [S41] |

An approval that waits for a user who is away cannot finish inside these limits. Version 1
therefore offers remote clients **no writes at all**, which is the safe default anyway. A
later package can add remote writes with a short approval window and a desktop toast.

**Risks specific to cloud clients:**

- **Prompt injection reaches a more capable agent.**
  - Data read from a database lands in a cloud agent that may also browse the web, send
    mail or use other connectors.
  - The app cannot see or stop what happens after a result leaves it.
  - Mitigations: the allowlist, read-only, lower caps, no file export, the notice, and the
    activity log for review.
- **Approvals while the user is away.** Handled by the no-writes default and the time limits
  in the table above. A remote approval never defaults to allow.
- **Token leakage through vendor storage and logs.**
  - The vendor stores static tokens and OAuth refresh tokens.
  - On Claude Team and Enterprise, every member shares one static token [S22].
  - Mitigations: separate remote token class, optional expiry, 1-hour access tokens,
    refresh rotation, last-used time, revoke, and the kill switch.
  - Secrets must never appear in URLs; the app refuses query-string tokens.
- **Public URL discovery.**
  - Tunnel hostnames can be found through scanning, and through certificate-transparency
    logs for custom domains.
  - Mitigations: every unauthenticated request gets a bare `401` or `403`, failed attempts
    are counted and locked out, the authorize page answers only inside a pairing window,
    and the listener is off when not in use.
- **The user's machine is the server.** Remote access works only while the PC is on and the
  app and tunnel are running. That is a reliability limit, not a security one.

## 5. Unknowns and how to test them (with real accounts, by the user)

| Unknown | Test |
| --- | --- |
| ChatGPT Plus/Pro can add a custom MCP URL [S1] vs [S2] | Plus account: Settings > Plugins/Apps > add a URL to a test endpoint |
| Protocol era each client speaks | The remote listener logs `MCP-Protocol-Version` and whether `initialize` arrives (no bodies); connect each client once |
| Whether clients open a new MCP session per conversation or per call | Same log: count sessions per conversation |
| Copilot Studio API key: can the header be `Authorization` with a `Bearer ` value? | Try `Authorization` first, then `X-Api-Key` |
| Copilot Studio and M365 DCR callback hosts and client-secret expectations | Run DCR against a test AS (the SDK's TestOAuthServer behind a tunnel) and record the requests |
| ChatGPT CIMD document and redirect with RFC 9207 `iss` | Same test AS with `client_id_metadata_document_supported` |
| Dev Tunnels: `Host` with or without port; `X-Forwarded-*`; 60 s timeout | `devtunnel host` in front of a local echo server; a request that waits 70 s and 130 s |
| Long tool calls through each tunnel with SSE responses | Same echo server streaming keep-alive events every 15 s |
| Secure MCP Tunnel on Windows; can it reach a server that needs a bearer | Run `tunnel-client` from the Windows archive against the test endpoint (needs a Business workspace) |
| Copilot Studio cost per MCP call (agent action = 5 credits?) [S12] | Check the tenant's capacity report after a test session |

All of these can run against a throwaway test server and need no remote access in the app.
The first package can include a tiny diagnostic mode that only logs headers, if the user
prefers that to a separate test server.

## 6. Decisions for the user

1. Approve the order: Copilot Studio and Claude.ai with static remote tokens first, ChatGPT
   and M365 declarative agents with OAuth second. Or drop phase 2 for now.
2. Build the OAuth server in-house (recommended), or use OpenIddict, or use Cloudflare Access
   managed OAuth and require a Cloudflare domain.
3. No remote writes in v1 (recommended). If writes are wanted later, which approval window.
4. Whether remote clients may read shared folders at all (recommended: per-client opt-in).
5. Accept one shared workspace per remote credential (section 4.5).
6. Which accounts are available for the tests in section 5 (ChatGPT plan, Copilot Studio
   environment, M365 tenant with custom app upload).

## 7. Proposed work packages (Wave 5)

**Step 5-0: contracts (serial, coordinator, on `main`).** In
`src/LocalMcp.Core/Contracts/Clients.cs`:

- `ClientKind` (`Local`, `Remote`) on `ClientToken`;
- `RemoteAccessOptions` (enabled, port 47822, public base URL, allowed hosts, idle timeout)
  and `IRemoteAccessSettings`;
- `ClientPolicy` (allowed profiles, allow writes, shared folder read/write, caps) and
  `IClientPolicyStore`;
- `IOAuthGrantStore`;
- `IRemoteEndpointExtension`, so the AS can map routes on the remote listener without
  owning it.

Elsewhere:

- `ActivityEntry.Origin`;
- `ErrorCode.NotAllowedForClient`;
- `IConsentService` (desktop consent, shaped like `IApprovalService`);
- fakes in `tests/LocalMcp.Testing/`.

Then four packages in parallel:

| WP | Name | Owned paths | Done when |
| --- | --- | --- | --- |
| 5A | Remote listener and sessions | `Server/Transport/Remote/`, `Server/Transport/Http/` (refusal of forwarding headers), `Core/Clients/` (remote token kind, settings store) | Second loopback listener on its own switch; Host allowlist from the public URL and rewrites; only remote credentials (Bearer or `X-Api-Key`, never query); local port refuses remote tokens and forwarding headers; `StatefulForInitializeClients`; one app session per credential across MCP sessions and sessionless requests, ended by idle timeout, revoke and switch; failed-auth lockout; PRM/401 challenge when an AS extension is registered. End-to-end tests for both eras, with Host values of each tunnel kind |
| 5B | Client policy | `Server/Policy/` (new), `Server/Approval/` | Session-scoped profile and shared-folder views; tool-list filter and call filter; writes refused or hidden unless allowed; `allow` becomes `ask` for remote; caps applied; remote never pre-approved; activity origin recorded. Tests per rule for a local and a remote session |
| 5C | OAuth authorization server | `Server/Transport/Remote/OAuth/`, `Core/Clients/OAuth/` (grant store) | Metadata, authorize (pairing window, code, `IConsentService`), token (PKCE S256, `resource` audience, `iss`, refresh rotation), CIMD fetch (HTTPS only, size and time caps, no private addresses, allowed redirect hosts), DCR (public and confidential), revoke per grant; DPAPI storage. Tests against the SDK's OAuth client and recorded ChatGPT/Claude/Copilot request shapes; a written security review checklist |
| 5D | Clients page and activity UI | `App/Features/Clients/` (remote section, policy editor, consent dialog), `App/Features/Activity/` (origin column), `App/Shell/Tray/` (remote switch) | Remote access switch and kill switch (tray too); public URL entry with a reachability check through the tunnel; per-tunnel instructions (Dev Tunnels, ngrok, Cloudflare); per-client policy editor with the data-leaves notice; pairing window and consent dialog; activity origin filter. View-model tests and screenshots for the user |

After that:

- **Integration 5 (serial):** merge, docs (SPEC 4.1, 7, 10, 12, 13; client setup notes),
  and a release.
- **5E, real-account verification (the user with an agent):** the test matrix in section 5
  against the integrated build, Copilot Studio and Claude.ai first, then ChatGPT and M365.
  Findings go back into this record.

If phase 2 is postponed, 5C and the consent part of 5D drop out. 5A, 5B and the rest of 5D
are enough for Copilot Studio and Claude.ai.

## Sources

All pages read 2026-12-10. The page's own date is shown where it has one.

- [S1] OpenAI Help, Connecting custom MCP servers in ChatGPT: https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt (relative "updated" only)
- [S2] ChatGPT pricing: https://chatgpt.com/pricing (no date)
- [S3] OpenAI, Plugin authentication: https://developers.openai.com/plugins/build/auth (no date)
- [S4] OpenAI, Developer mode: https://developers.openai.com/api/docs/guides/developer-mode (no date)
- [S5] OpenAI, Plugins changelog: https://developers.openai.com/plugins/changelog (latest entry 2026-11-30)
- [S6] OpenAI, Secure MCP Tunnels: https://developers.openai.com/api/docs/guides/secure-mcp-tunnels (no date)
- [S7] openai/tunnel-client README: https://github.com/openai/tunnel-client
- [S8] OpenAI, IP addresses: https://developers.openai.com/api/docs/guides/ip-addresses (no date)
- [S9] Copilot Studio, Connect to an existing MCP server: https://learn.microsoft.com/en-us/microsoft-copilot-studio/mcp-add-existing-server-to-agent (2026-11-20)
- [S12] Copilot Studio, Billing and message management: https://learn.microsoft.com/en-us/microsoft-copilot-studio/requirements-messages-management (2026-12-04)
- [S13] M365, Plugin authentication: https://learn.microsoft.com/en-us/plugins/plugin-authentication (2026-11-16)
- [S14] M365, Dynamic client registration: https://learn.microsoft.com/en-us/plugins/plugin-authentication-dynamic-client-registration (2026-11-16)
- [S15] M365, Build MCP plugins: https://learn.microsoft.com/en-us/plugins/build-mcp-plugins (2026-11-16)
- [S16] M365, Debug plugins locally: https://learn.microsoft.com/en-us/plugins/plugin-debug-local (2026-11-16)
- [S17] M365, Custom federated connectors: https://learn.microsoft.com/en-us/microsoft-365/copilot/connectors/set-up-custom-federated-connectors (2026-10-28)
- [S18] Cowork plugin development: https://learn.microsoft.com/en-us/copilot/cowork/cowork-plugin-development (2026-11-17)
- [S19] Windows, MCP on Windows overview: https://learn.microsoft.com/en-us/windows/ai/mcp/overview (2026-06-04, prerelease)
- [S20] Windows, MCP server identity: https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-windows-identity (2025-12-16)
- [S21] Claude Help, Custom connectors using remote MCP: https://support.claude.com/en/articles/11175166-get-started-with-custom-connectors-using-remote-mcp ("updated this week")
- [S22] Claude, Authentication for connectors: https://claude.com/docs/connectors/building/authentication (no date)
- [S23] Claude, Testing connectors: https://claude.com/docs/connectors/building/testing (no date)
- [S24] Anthropic IP addresses: https://platform.claude.com/docs/en/api/ip-addresses (no date)
- [S25] Claude blog, MCP 2026-07-28: https://claude.com/blog/bringing-mcp-2026-07-28-to-claude (2026-07-28)
- [S26] MCP versioning: https://modelcontextprotocol.io/specification/versioning
- [S27] MCP 2026-07-28 Authorization: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization
- [S28] MCP 2026-07-28 Client registration: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/client-registration
- [S29] MCP 2026-07-28 Streamable HTTP: https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http
- [S30] SEP-2567 Sessionless MCP: https://modelcontextprotocol.io/seps/2567-sessionless-mcp
- [S31] MCP 2026-07-28 Versioning (dual-era servers): https://modelcontextprotocol.io/specification/2026-07-28/basic/versioning
- [S32] MCP C# SDK, tag v2.4.1 (2026-12-04), `src/ModelContextProtocol.AspNetCore/Authentication/`, `HttpServerTransportOptions`: https://github.com/modelcontextprotocol/csharp-sdk
- [S33] OpenIddict (issues #2552 CIMD, #2404 DCR): https://github.com/openiddict/openiddict-core
- [S34] Duende Community Edition (terms unconfirmed): https://duendesoftware.com/products/communityedition
- [S35] Dev Tunnels, Get started: https://learn.microsoft.com/en-us/azure/developer/dev-tunnels/get-started
- [S36] Dev Tunnels, Security: https://learn.microsoft.com/en-us/azure/developer/dev-tunnels/security
- [S37] Dev Tunnels, FAQ: https://learn.microsoft.com/en-us/azure/developer/dev-tunnels/faq
- [S38] Dev Tunnels, CLI commands: https://learn.microsoft.com/en-us/azure/developer/dev-tunnels/cli-commands
- [S39] Dev Tunnels limits: https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/azure-subscription-service-limits#dev-tunnels-limits
- [S40] Dev Tunnels SDK source, host header option: https://sources.debian.org/src/golang-github-microsoft-dev-tunnels/0.0.25-2/go/tunnels/tunnel_options.go
- [S41] Microsoft Q&A, Dev Tunnels HTTP timeout (user report, Jan 2025): https://learn.microsoft.com/en-us/answers/questions/2148622/do-dev-tunnels-have-an-http-timeout-issue
- [S42] cloudflared downloads: https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/downloads/
- [S43] Cloudflare Tunnel, Get started: https://developers.cloudflare.com/tunnel/get-started/
- [S44] Cloudflare Quick Tunnels: https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/do-more-with-tunnels/trycloudflare/
- [S45] Cloudflare Access service tokens: https://developers.cloudflare.com/cloudflare-one/identity/service-tokens/
- [S46] Cloudflare Access managed OAuth: https://developers.cloudflare.com/cloudflare-one/access-controls/applications/http-apps/managed-oauth/
- [S47] cloudflared origin configuration: https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/configure-tunnels/origin-configuration/
- [S48] Cloudflare connection limits: https://developers.cloudflare.com/fundamentals/reference/connection-limits/
- [S49] ngrok free plan limits: https://ngrok.com/docs/pricing-limits/free-plan-limits
- [S50] ngrok pricing: https://ngrok.com/pricing
- [S51] ngrok jwt-validation: https://ngrok.com/docs/traffic-policy/actions/jwt-validation
- [S52] ngrok add-headers: https://ngrok.com/docs/traffic-policy/actions/add-headers
- [S53] ngrok HTTP endpoints: https://ngrok.com/docs/gateway/endpoints/http
- [S54] ngrok agent CLI: https://ngrok.com/docs/agent/cli
- [S55] Tailscale Funnel: https://tailscale.com/kb/1223/funnel
- [S56] Tailscale pricing: https://tailscale.com/pricing
- [S57] Tailscale serve: https://tailscale.com/kb/1312/serve
- [S58] NetApp ontap-mcp issue 119 (community report, Apr-Jul 2026): https://github.com/NetApp/ontap-mcp/issues/119
- [S59] M365 Copilot federated connectors network requirements: https://learn.microsoft.com/en-us/microsoft-365/copilot/connectors/federated-connectors-network-requirements (2026-10-28)
