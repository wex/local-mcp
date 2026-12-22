# local-mcp implementation plan

This plan turns [SPEC.md](SPEC.md) into work packages that several agents can
build at the same time. Section numbers such as "SPEC 7.2" refer to that file.

Status: Waves 0-11 done; v0.9.0 released (signed with a self-signed certificate). Wave 10 (Python, section 7h) is in v0.8.0, Wave 11 (section 7i) in v0.9.0. Wave 12 (portable projects, section 7j) is built on the branch `wave-12-portable` and waits for review and its hand checks; it is not released. Wave 7
(section 7e): remote clients can write with a short approval window and an identical
retry, OAuth lockout and redirect hosts are settings, imported scripts need review, and
Core's user-facing text is in Finnish. Open hand checks: 5E (real Claude.ai and ChatGPT
accounts, now including a remote write and its retry), real ngrok and Cloudflare
accounts, a package shared with a second user. Planned: Wave 8 (window and tray, About
page, signing checks, Dev Tunnels hidden, file formats; section 7f) and Wave 9 (HTTP and
GraphQL APIs as data sources; section 7g). Both done; Wave 9 not released yet.

## 1. How the work is organised

The work is split into **waves**. Inside a wave, every work package (WP) can run in
its own agent at the same time. Between waves there is a short serial step done by
one agent.

```
Wave 0  Foundation ............ 1 agent, serial
Wave 1  Core and DB tools ..... up to 8 agents in parallel
        Integration 1 ......... 1 agent, serial
Wave 2  Workspace + JavaScript  up to 6 agents in parallel
        Integration 2 ......... 1 agent, serial
Wave 3  Script library, release up to 3 agents in parallel
```

Three things make the parallel waves safe:

1. **Contracts first.** Wave 0 defines every interface and data type that two
   packages share. Packages code against the contracts and test with fakes, so no
   package waits for another one's implementation.
2. **Owned paths.** Each package owns a set of folders and edits nothing else. No
   two packages in a wave own the same file.
3. **No shared registration files.** MCP tools are classes marked
   `[McpServerToolType]` and found by attribute scanning; services are registered by
   an `IServiceModule` class in each owned folder; app pages are `IFeatureModule`
   classes under `App/Features/<Feature>/`. All three are discovered by reflection, so
   adding a tool, service or page never means editing a file another agent is editing.

## 2. Rules for every agent

- Work in your own git worktree on a branch named `wp/<id>-<short-name>`, for
  example `wp/1b-query-pipeline`.
- Read the SPEC sections listed for your package before writing code.
- Edit only your owned paths. Tests go in the matching folder of the test project.
- **Shared files** are off limits inside a wave: the solution file, every `.csproj`,
  `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.github/`,
  everything under `src/LocalMcp.Core/Contracts/`, `src/LocalMcp.Core/Runtime/`,
  `src/LocalMcp.App/Composition/` and `tests/LocalMcp.Testing/`, `SPEC.md` and this
  file. Every project already references every package the SPEC names.
- If a contract is wrong or missing, stop and report it. A contract change is its
  own small commit on `main`, made by the coordinating agent, after which the
  affected packages rebase. Do not work around a contract locally.
- If you need a NuGet package that is not pinned in `Directory.Packages.props`,
  report it the same way.
- A package is done when its "Done when" list holds, `dotnet build` has no warnings
  and `dotnet test` passes for the whole solution on your branch.
- Do not merge your own branch. Report what was built, what was not, and anything
  in the SPEC that turned out to be wrong.

## 3. Repository layout

```
src/
  LocalMcp.Core/         Contracts/ Runtime/ Sql/ Data/ Profiles/ Activity/ Workspace/ Files/
  LocalMcp.Server/       Transport/ Sessions/ Tools/ Approval/
  LocalMcp.Scripting/    Engine/ Worker/ Ipc/
  LocalMcp.ScriptWorker/ entry point of the script worker process (logic in Scripting/Worker)
  LocalMcp.App/          Composition/ Shell/ Features/<feature>/
  LocalMcp.Bridge/
tests/
  LocalMcp.Testing/      shared fakes of the Core contracts
  LocalMcp.Core.Tests/   same folders as Core
  LocalMcp.Server.Tests/
  LocalMcp.Scripting.Tests/
  LocalMcp.App.Tests/    view-model tests (Windows only)
  LocalMcp.E2E.Tests/    bridge -> pipe -> tool, against SQLite
```

A package's tests go in the test project's folder that matches its owned path, for
example 1A writes `tests/LocalMcp.Core.Tests/Sql/`.

Commands (`dotnet test` uses Microsoft.Testing.Platform, set in `global.json`):

```
dotnet build LocalMcp.slnx
dotnet test --solution LocalMcp.slnx
dotnet test --project tests/LocalMcp.Core.Tests
```

## 4. Wave 0: Foundation (serial, one agent)

Everything later depends on this, so it is done by one agent and reviewed by the
user before Wave 1 starts.

**WP 0: Foundation**

- Solution, the five projects and four test projects, `Directory.Build.props`
  (.NET 10, nullable, warnings as errors), central package versions with every
  package the SPEC names pinned.
- `Core/Contracts/`: profile and limit models, result model (SPEC 6), error codes
  and the exception type that carries them, and the interfaces `IProfileStore`,
  `ISecretStore`, `IDatabaseDriver`, `IQueryRunner`, `ISqlPreparer`, `IActivityLog`,
  `IApprovalService`, `IPauseState`, `IClock`.
- Conventions that remove shared files: tool discovery by attribute, one
  `AddXxx` extension per project, `IFeatureModule` for app views with a sample
  feature.
- App skeleton: WPF host with dependency injection and an empty main window that
  lists discovered features.
- Spike, kept as a test: the MCP C# SDK serving one dummy tool over a named pipe
  stream, called by a test client. This settles the "to verify" on transport in
  SPEC 3 and 4.1. If the SDK cannot do this, stop and report before anything else.
- GitHub Actions workflow: build and test on Windows; Core tests also on Linux.

Done when: the solution builds, the spike test passes, and each later package can
be started from its "Owned paths" without creating a project or a contract.

**Outcome (done).** What Wave 0 settled, and where it differs from the list above:

- **Transport works.** The spike (`tests/LocalMcp.Server.Tests/Spike/`) serves a tool
  over a named pipe with SDK 2.4.1: one `McpServer` per pipe connection via
  `McpServer.Create` and `StreamServerTransport`, tools found by attribute, and a
  per-connection object (client label, session id) injected into tool methods from
  the connection's service provider. 1G builds on this pattern.
- **Bridge handshake.** Before MCP traffic the bridge sends one line,
  `LOCALMCP/1 client=<label>`, and the app answers `OK` or `ERR <CODE> <message>`
  (`Core/Contracts/BridgeHandshake.cs`, linked into the bridge).
- **`TimeProvider` instead of `IClock`.** The built-in abstraction; tests use
  `FakeTimeProvider`.
- **`IServiceModule` per owned folder instead of `AddXxx` per project**, because
  several packages share one project. Modules register defaults with `TryAdd`.
- **Extra projects:** `LocalMcp.ScriptWorker` (2F's process entry point),
  `LocalMcp.App.Tests` and `LocalMcp.Testing` (shared fakes), so no package has to
  add a project.
- **`Core/Runtime/`** holds `ServiceModules`, `PauseState` and `AppPaths` (where
  settings and data live; tests use `AppPaths.ForTemp()`).
- **Bridge AOT.** The bridge builds with AOT analysers on; `PublishAot` is set only
  when publishing (1H, 3C). With the installed SDK 10.0.202 the implicit ILCompiler
  package is flagged as vulnerable, which fails the build. A newer .NET 10 SDK fixes
  that.
- **Docker is not installed on this machine**, so 1C and 1D integration tests run only
  in CI (the Linux job).

## 5. Wave 1: Core and database tools (parallel)

SPEC phase 1. All packages depend only on WP 0.

| WP | Name | Owned paths | SPEC |
| --- | --- | --- | --- |
| 1A | SQL lexer | `Core/Sql/` | 5 |
| 1B | Query pipeline and SQLite | `Core/Data/` (except the two folders below) | 5, 6, 7.2 |
| 1C | PostgreSQL driver | `Core/Data/Postgres/` | 5, 6, 7.2 |
| 1D | MySQL/MariaDB driver | `Core/Data/MySql/` | 5, 6, 7.2 |
| 1E | Profiles and secrets | `Core/Profiles/` | 8.1, 8.2 |
| 1F | Activity log | `Core/Activity/` | 7.3 |
| 1G | MCP server and tools | `Server/` | 4.1, 5, 6, 7.2 |
| 1H | Bridge | `Bridge/` | 4.1 |
| 1I | App shell | `App/Shell/`, `App/App.xaml(.cs)` | 4.2 |
| 1J | Profiles UI | `App/Features/Profiles/` | 8.1, 8.2 |
| 1K | Activity, approval and client setup UI | `App/Features/Activity/`, `Approval/`, `Clients/` | 7.2, 7.3, 10 |

Eleven packages; 1H is small and can share an agent with 1G, and 1J and 1K can
share one, which gives eight agents.

**1A SQL lexer.** Tokenises string literals, quoted identifiers, comments and
PostgreSQL dollar quoting. Rejects multi-statement input, rewrites `?` to the
driver's placeholder form, turns `??` into a literal `?`.
Done when: table-driven tests cover each quoting form for all three dialects, and
the tricky cases (`?` and `;` inside literals, comments and dollar quotes).

**1B Query pipeline and SQLite.** `IQueryRunner`: opens a connection through a
driver, applies read-only mode, timeout and cancellation, reads rows with the row
and byte limits, maps types (SPEC 6), always rolls back in read-only mode. Also the
SQLite driver, and introspection (`tables`, `describe`, `schema` with truncation by
whole tables).
Done when: tests against SQLite cover every row of the type mapping, both limits,
timeout, cancellation and a write attempt through the read-only path.

**1C PostgreSQL driver** and **1D MySQL/MariaDB driver.** Connection building from
a profile and secret, the read-only mechanism, placeholder style, introspection
queries, driver-specific type hooks. Integration tests use Testcontainers and are
skipped when Docker is not available.
Done when: integration tests pass against a container, including the SPEC 7.2
study of which side effects read-only mode blocks; findings go in
`docs/read-only-<database>.md`.

**1E Profiles and secrets.** `IProfileStore` persisted under `%AppData%`,
`ISecretStore` on DPAPI behind an interface, splitting a password out of a pasted
URL or connection string, validation.
Done when: round-trip tests pass, and a test shows no secret reaches the settings
file, `ToString()` output or an exception message.

**1F Activity log.** `IActivityLog` on a local SQLite file: append, query by time
and filter, retention clean-up.
Done when: tests cover concurrent appends and retention.

**1G MCP server and tools.** Named pipe listener with a current-user ACL, one MCP
session per connection, the six database tools and `list_profiles` (one class
per tool), server instructions, tool annotations, mapping of errors to SPEC 6
codes, approval flow with the two-minute timeout, pause, an activity entry per
call. Built against fakes of every Core interface.
Done when: tests drive each tool through an in-memory MCP client and cover every
error code a database tool can return, approval allow, deny and timeout, and pause.

**1H Bridge.** Copies stdin to the pipe and the pipe to stdout, starts the app if
the pipe is missing, passes the client label. Native AOT.
Done when: a test runs the bridge as a process against a fake pipe server; cold
start is measured and reported.

**1I App shell.** Single instance, tray icon and menu, close-to-tray, start with
Windows, pause switch, navigation between features.
Done when: view-model tests pass and the manual check list in the report is done.

**1J Profiles UI.** List, add, edit, remove, secret entry, "Test connection",
write mode, limits, the "enabled for agents" switch.

**1K Activity, approval and client setup UI.** Activity list with filters; the
approval dialog showing client, profile, statement and parameters; the "Connect a
client" view that shows and, on click, writes configuration for Claude Code and
Claude Desktop.

For 1J and 1K, done when: view-model tests pass against fake stores, and the
report includes screenshots, because layout cannot be verified by tests.

### Integration 1 (serial, one agent)

- Merge the Wave 1 branches, wire the real implementations in
  `App/Composition/`.
- End-to-end tests in `LocalMcp.E2E.Tests`: bridge process to pipe to `db_query`
  on a SQLite file, plus a write with approval.
- Manual check with Claude Code and Claude Desktop on this machine, and from WSL
  through interop (SPEC 4.1).
- Fix what the merge turns up, update SPEC where reality differed.

Done when: an agent in Claude Code lists profiles and queries a database through
the installed app. This is the first usable version.

**Outcome.** Wave 1 ran as nine parallel agents (1G+1H and 1J+1K shared one each).
All nine branches merged without conflicts. Integration 1 then:

- **Contracts:** documented the behaviour the packages settled (BindParameters is
  called for every statement, no SequentialAccess readers, MySQL session read-only,
  store and activity-log errors, filter matching); `Profile.ToString()` no longer
  shows the connection string; `SqlDialects.ForKind`,
  `WellKnownNames.BridgeExecutable` and `StartMinimizedArgument` added.
- **Security findings from 1D:** `START TRANSACTION READ ONLY` alone let DDL through
  on MySQL/MariaDB, and `/*! */` comments were thought to let one call run several
  statements (the first CI run with real servers showed they do not; the server runs
  the comment's content but a `;` inside it is a syntax error). The driver sets the
  session read-only and rejects such statements as a precaution; the lexer now
  rejects executable comments too, and the write gate validates SQL before asking the
  user.
- **Wiring:** the bridge starts the app minimized, activity-log retention runs at
  start-up and daily, the profiles page splits passwords out of pasted URLs.
- **End-to-end tests** live in `tests/LocalMcp.App.Tests/Integration/` rather than
  `LocalMcp.E2E.Tests`, because they compose the real app (a WPF project). They run
  an MCP client against the composed app over the pipe and through the bridge
  process: tools and their argument schemas, list_profiles, queries, an approved and
  a denied write, read-only and single-statement enforcement.
- **Not yet verified:** the PostgreSQL and MySQL/MariaDB integration tests (no Docker
  on the development machine; they run in the Linux CI job once the repository is on
  GitHub), and the manual check with Claude Code and Claude Desktop.

## 6. Wave 2: Workspace and JavaScript (parallel)

SPEC phases 2 and 3. Starts after Integration 1 with a short serial step that adds
the Wave 2 contracts (`IWorkspace`, `ISharedFolders`, `IScriptHost`,
`IScriptRunner`). Packages 2A and 2E use nothing from Wave 1 beyond the contracts
and can be started early if agents are free.

| WP | Name | Owned paths | Depends on | SPEC |
| --- | --- | --- | --- | --- |
| 2A | Workspace engine | `Core/Workspace/` (except `Loading/`) | contracts | 9.2 |
| 2B | Shared folders | `Core/Files/`, `App/Features/Folders/` | contracts | 8.3 |
| 2C | Workspace loader | `Core/Workspace/Loading/` | contracts, 1B | 9.2 |
| 2D | Workspace tools | `Server/Tools/Workspace/` | contracts | 5, 9.2 |
| 2E | JavaScript engine | `Scripting/Engine/` | contracts | 9.1 |
| 2F | Script worker | `Scripting/Worker/`, `Scripting/Ipc/`, `ScriptWorker/Program.cs` | contracts | 9.1 |
| 2G | `run_js` tool and host | `Server/Tools/Scripting/` | contracts | 5, 9.1 |

Five agents: **2A+2C** (the loader's tests need the real DuckDB engine), **2B**,
**2D**, **2E**, **2F+2G**.

**Serial step (done).** Contracts in `Core/Contracts/Workspace.cs`, `Files.cs` and
`Scripting.cs`; `ISessionObserver`, which the server now calls when a session ends
(the workspace manager registers as one to delete the session's workspace);
`IQueryRunner.StreamAsync`, which hands the loader an open read-only reader;
`LoadLimits.LowerTo`; fakes for all of it in `tests/LocalMcp.Testing/Wave2Fakes.cs`;
the app and the Scripting tests now get `LocalMcp.ScriptWorker.exe` (and the app
`local-mcp-bridge.exe`) copied next to them. Agents refer to files as
`<shared folder name>/<relative path>`, and 2D adds a `list_shared_folders` tool so
they can find the names.

**2A Workspace engine.** One DuckDB file per session, deletion at session end,
clean-up of files left by a crash, size cap, query with the `db_query` limits,
import and export of CSV and Parquet given an already validated path. Starts by
settling the "to verify" in SPEC 9.2 on `allowed_directories`.
Done when: tests show agent SQL cannot read or write a file, install an extension
or change the locked settings.

**2B Shared folders.** Settings, path resolution and checks after following links,
overwrite rule, and the settings view.
Done when: tests cover traversal, links, junctions and UNC paths.

**2C Workspace loader.** Streams a `DbDataReader` into a DuckDB table with the
type mapping of SPEC 9.2 and the load limits.
Done when: tests show DECIMAL and timestamp values survive unchanged, and a load
larger than memory completes.

**2D Workspace tools.** `workspace_load`, `workspace_query`, `workspace_import`,
`workspace_export`, `workspace_tables` and `list_shared_folders` against fakes.

**2E JavaScript engine.** Jint with the timeout, memory, recursion and statement
limits, the host API of SPEC 9.1 implemented over `IScriptHost`, console capture.
Done when: tests show each limit stops a hostile script and nothing outside the
host API is reachable.

**2F Script worker.** Worker process entry point, job object with a hard memory
cap, the IPC that carries host API calls to the app, process tree kill on timeout.
Done when: tests kill a runaway worker and show the app survives.

**2G `run_js` tool and host.** The tool, and the app-side `IScriptHost` that
applies guardrails, approval and the activity log to calls coming from a worker.

### Integration 2 (serial, one agent)

Merge, wire up, end-to-end tests for load, query, export and a script that uses
both a profile and the workspace. Manual check with Claude Code.

**Outcome.** Wave 2 ran as five parallel agents; all five branches merged without
conflicts. Integration 2 then:

- **Plugged the Jint engine into the worker** and gave the engine a clock that counts
  script time only: the engine had counted time spent waiting in host calls, so a
  script waiting for an approval prompt would have timed out.
- **Split the script memory limit:** Jint's constraint counts every byte allocated,
  garbage included (a `[1,2,3].map` loop used 64 MiB in 0.3 s), so it became
  `MaxAllocatedBytes` (4 GiB, total work) next to `MaxMemoryBytes` (256 MiB live,
  enforced by the worker's heap limit and job object).
- **Workspace:** a DuckDB `memory_limit` and thread count per workspace
  (`WorkspaceOptions`), orphan clean-up at start-up, and `ResolvedPath.Overwrite` so
  an export never replaces a file that appeared after the path was checked.
- **Smaller fixes:** the tool catalog test, `run_js` in the server instructions, the
  script kept in the activity log when argument binding fails, contract docs (shared
  folder names, `ExportResult.Path`, `ISharedFolders`).
- **End-to-end tests** (`tests/LocalMcp.App.Tests/Integration/ComposedWorkspaceTests.cs`)
  against the composed app with the real DuckDB workspace, shared folders, worker
  process and Jint: every tool's argument schema; load, query (DECIMAL exact),
  export to and import from a shared folder; workspace SQL unable to read files; a
  script using a profile and the workspace in the worker; a script write denied at
  the approval prompt; the workspace deleted when the session ends.
- **Not yet verified:** the manual check with Claude Code; the Linux CI run (shared
  folder parsing, workspace tests on Linux); PostgreSQL and MySQL sources into the
  workspace (needs Docker).
- **Open for later (both done since):** a failed script lost its `console.log` output
  (now carried by `LocalMcpException.Details`); workspace settings had no page in the
  app (now on the Workspace page).

## 7. Wave 3: Script library and release (parallel)

| WP | Name | Owned paths | Needs from the user |
| --- | --- | --- | --- |
| 3A | Script library | `Core/Scripts/`, `Server/Tools/Library/`, `App/Features/Scripts/` | Nothing |
| 3B | Installer and updates | `build/installer/` | Product name |
| 3C | Signing and release workflow | `.github/workflows/release.yml` | Certificate |

3B and 3C wait on the open questions in SPEC 13. 3A does not.

**3A, as run.** A serial step added the contract (`Core/Contracts/ScriptLibrary.cs`:
`SavedScript`, `ScriptParameter`, `IScriptLibrary`), `InMemoryScriptLibrary` in the
test fakes and its registration on the test server, and SPEC 9.5. Then two agents:

- **3A-1 store and tools:** `Core/Scripts/` (JSON store), `Server/Tools/Library/`
  (`list_saved_scripts`, `run_saved_script`), and the change in
  `Server/Tools/Scripting/` and `Server/Approval/` that lets a saved script skip the
  approval prompt.
- **3A-2 app:** `App/Features/Scripts/` (the Scripts page) and "Save as script" in
  `App/Features/Activity/`.

**3A outcome (done).** Both branches merged without conflicts. Pre-approval exists only
as a `WritePreApproval` built from a saved script the library returned, so `run_js` and
agent arguments cannot reach it. Integration added the server-instructions line, the
script's name in the approval prompt (`run_saved_script: <name>`), and composed-app
tests: a saved script listed and run with args in the worker, a marked script writing
without a prompt while an unmarked one and the same source through `run_js` both ask.

### Wave 3, second part: release and open items (parallel)

Decisions: the product keeps the name local-mcp; releases are unsigned for now, with a
signing step that runs once a certificate is added to the repository secrets; the
"later" items of SPEC 12 stay out.

A serial step added the shared contract changes: `LocalMcpException.Details`
(structured context for the agent, e.g. a failed script's console),
`ActivityEntry.ArgumentsJson`, `SecretKind` on `ISecretStore` and `ProfileSecrets`
with default-implemented overloads on `IDatabaseDriver.OpenAsync` and
`IQueryRunner.TestConnectionAsync` (existing code keeps compiling), and
`IWorkspaceSettings`; fakes for them.

| Agent | Work | Owned paths |
| --- | --- | --- |
| R | 3B installer and updates (Velopack), 3C release workflow, Actions versions | `build/`, `.github/`, `src/LocalMcp.App/LocalMcp.App.csproj`, `Directory.Packages.props`, `src/LocalMcp.App/Program.cs`, `src/LocalMcp.App/App.xaml(.cs)`, `src/LocalMcp.App/Features/About/` |
| S | A failed script keeps its console; activity log arguments | `src/LocalMcp.Scripting/`, `src/LocalMcp.Server/Tools/` (and their tests), `src/LocalMcp.Core/Activity/`, `src/LocalMcp.App/Features/Activity/` |
| L | Statements with bodies (triggers, procedures) | `src/LocalMcp.Core/Sql/`, the MySQL statement scanner in `src/LocalMcp.Core/Data/MySql/` |
| P | A second secret per profile (client certificate key password) | `src/LocalMcp.Core/Profiles/`, `src/LocalMcp.Core/Data/QueryRunner.cs`, the Postgres and MySQL drivers' open code, `src/LocalMcp.App/Features/Profiles/` |
| W | Workspace settings page; one instance per user across Windows sessions | `src/LocalMcp.Core/Workspace/` (settings and manager), `src/LocalMcp.App/Features/Workspace/`, `src/LocalMcp.App/Shell/` |

**Outcome (done).** All five branches merged without conflicts. Integration then:
moved the installer's package id to `LocalMcp` (Velopack installs into
`%LocalAppData%\<pack id>` and deletes it on uninstall, which with `local-mcp` would
have deleted the activity log and workspaces); un-ignored `build/` and ignored
`/artifacts/` instead; showed the other-session message at start-up; turned Npgsql's
client-side SQL rewriting off for every executable (the driver uses only `$1..$n`;
without it PostgreSQL `BEGIN ATOMIC` bodies were split) and seeded the Postgres test
server as a batch; removed `ANSI_QUOTES` from the MySQL session (L found that it would
let a quoted `;` reach the server as a second statement); and fixed the Clients page,
which could have written a new private Claude Desktop config over the one the
packaged app reads. WSL was checked by hand: a bridge started in WSL starts the app
and serves all tools.

Still only verifiable by hand or by a real release: installing, updating and
uninstalling with Setup.exe; "Start with Windows" against the real registry; two
Windows sessions of one user; a client certificate key against a TLS server.

## 7b. Wave 4: remote clients, saved workspaces and hardening

Done (4B became Wave 5, section 7c). Scope decided with the user: HTTP transport and more clients (VS Code
Copilot, ChatGPT, Microsoft 365 Copilot), persistent named workspaces, the pipe name and
elevation issue, the installer icon, and workspace_load's limit arguments in the activity
log. Per-client permissions (SPEC 12) come in only as far as remote clients need them.

### What the research showed (December 2026)

- **VS Code / GitHub Copilot** launches stdio servers itself, so the existing bridge is
  enough; only client setup is missing. The configuration format is moving: VS Code's
  own `servers` format (`.vscode/mcp.json`, user `mcp.json`) and a newer portable
  `mcpServers` format (`~/.copilot/mcp-config.json`) that Copilot CLI reads. Check both
  against the VS Code MCP configuration reference when implementing.
- **ChatGPT** reaches MCP servers only from OpenAI's cloud, over HTTPS (Developer Mode,
  custom connector with an auth method). A local server needs a public HTTPS endpoint,
  in practice a tunnel. Plan and menu details differ between sources; verify with
  OpenAI's documentation at the spike.
- **Microsoft 365 Copilot** uses remote MCP servers too (Copilot Studio tools, declarative
  agents, admin-deployed connectors): the same public endpoint question, plus a tenant
  admin. Windows' On-device Agent Registry for local MCP servers exists as prerelease
  documentation; it is a possible local route for Copilot on Windows, to be checked in
  the spike, not planned on.
- **MCP over HTTP in C#:** `ModelContextProtocol.AspNetCore` 2.4.1 (same release line as
  the SDK we use) provides the Streamable HTTP transport.

### Work packages

| WP | Name | Owned paths | Depends on |
| --- | --- | --- | --- |
| 4D | Pipe name by SID, elevation | `Contracts/WellKnownNames.cs`, `Server/Transport/` (pipe), `Bridge/`, `App/Shell/` (elevation notice) | — (serial, first) |
| 4A | HTTP transport, client tokens, VS Code setup | `Server/Transport/Http/`, `Core/Clients/` (tokens), `App/Features/Clients/` | 4D |
| 4C | Saved workspaces (+4F) | `Core/Workspace/` (saved store), `Server/Tools/Workspace/`, `App/Features/Workspace/` | — |
| 4E | Installer and app icon | `assets/`, `build/`, `App/LocalMcp.App.csproj`, `App/Shell/Tray/AppIcon.cs` | — |
| 4B | Cloud clients: spike, then remote access | decided after the spike | 4A |

4D runs first because it changes the pipe both 4A and the bridge build on. Then 4A, 4C
and 4E run in parallel; 4B starts with a spike once 4A is merged.

**4D Pipe name by SID, and elevation (done).** As planned: SID in the pipe name, an explicit
owner and DACL (`Server/Transport/PipeAccess.cs`), the client check by identification-level
impersonation, the bridge's owner check (`Core/Contracts/BridgePipe.cs`, linked into the
bridge and used by the tests' clients), a notice in the window when elevated, and script
workers started with a normal-user Medium-integrity token when the app is elevated. Tests
that need an elevated process run on GitHub's Windows runners.

**4D, as planned:**
- Pipe name `local-mcp.<user SID>.v1` instead of the user name (two accounts with the same
  name no longer collide). Bridge and app ship in one folder and update together, so no
  compatibility period is needed; `LOCALMCP_PIPE` stays for tests.
- `PipeOptions.CurrentUserOnly` compares the pipe owner with the token's owner, which is
  the Administrators group for an elevated token, so an elevated app and a normal bridge
  (or the reverse) never match. Replace it with explicit security: the server creates the
  pipe with `NamedPipeServerStreamAcl` granting only the user SID (the same SID whether
  elevated or not), owner set to that SID, and a deny entry for the NETWORK logon SID so
  the pipe cannot be used over SMB; the server checks each client's user SID
  (`GetNamedPipeClientProcessId` and the process token, or the impersonation token) and
  the bridge checks the server's user SID the same way before sending anything.
- Running the app elevated is not needed and widens what a script worker inherits: the app
  shows a notice when elevated, and the worker is started with a medium-integrity token
  (or the app refuses to start workers while elevated - decide in the package).
- Done when: tests for the name, the ACL (owner, user allow, network deny), and the
  peer checks, including an elevated server with a non-elevated client (GitHub's Windows
  runners run elevated; start the non-elevated side with a restricted token).

**4A, 4C, 4E and 4F (done).** Ran as three parallel agents; merged without conflicts.
HTTP on loopback with per-client tokens and the VS Code / Copilot setup (4A), saved
workspaces with the 4F limit arguments (4C), and the icon (4E) are in SPEC 4.1, 5, 7.3,
9.2 and 10. Findings: the 2026-07-28 MCP revision removed HTTP sessions (SEP-2567), so
clients fall back to `initialize` today and a sessionless mapping (one app session per
token, kept by the idle timeout) is open for 4B; agent macros could shadow DuckDB
built-ins in the file-mode instance (fixed: app SQL calls `system.main.<name>`); generated
columns in opened files are refused; the release now carries the ASP.NET Core shared
framework. Still to check by hand: VS Code / Copilot with the written configuration, the
installer and shortcut icons.

**4A, as planned:**
- Streamable HTTP with `ModelContextProtocol.AspNetCore` on Kestrel inside the existing
  host, bound to `127.0.0.1` and `[::1]` only, on a port set in the app; off by default.
  One MCP HTTP session = one `ClientSession` (session observers, workspaces and the
  activity log work unchanged); idle sessions end after a timeout.
- Every request needs `Authorization: Bearer <token>`. Tokens are per client, created and
  revoked on the Clients page, stored with DPAPI, shown once. A token carries the client's
  label, so the activity log shows an authenticated client name (a first step towards
  per-client permissions). Requests with a non-loopback `Host`, or an `Origin` that is not
  absent or loopback, are refused (DNS rebinding).
- Clients page: VS Code / Copilot (bridge over stdio, written to the user configuration in
  the format the current VS Code reads; show the portable format too), and a generic "HTTP
  client" entry (URL plus token) for clients that cannot start a process.
- Done when: end-to-end tests over HTTP (initialize, tools, a query, an approval) with a
  token; refused without or with a wrong token, wrong Host, foreign Origin; the bridge path
  unchanged.

**4B Cloud clients (ChatGPT, Microsoft 365 Copilot): spike first.** The open question
(SPEC 13) is not technical reachability alone but what is safe:
- *Reachability:* the app never listens on a public interface. The user runs a tunnel
  that forwards a public HTTPS URL to the loopback HTTP endpoint; the candidates are
  Microsoft Dev Tunnels (`devtunnel`), Cloudflare Tunnel and ngrok. The app can show the
  command and check that the tunnel reaches it, but does not ship a tunnel.
- *Authentication:* static bearer tokens over a public URL are weak. The MCP authorization
  spec uses OAuth 2.1; check which auth each client supports (ChatGPT custom connectors,
  Copilot Studio) and whether a small built-in authorization server, or the tunnel
  provider's access control, is the right answer.
- *Policy:* a remote client gets its own policy, stricter than local clients: an explicit
  profile allowlist, read-only by default (no `db_exec`, no writes from scripts unless the
  user allows it for that client), no shared-folder writes, approvals still on the user's
  desktop, its sessions marked in the activity log, and a kill switch on the Clients page.
  This is the minimum of SPEC 12's per-client permissions.
- *Data leaving the machine:* results go to the vendor's cloud; the setup page says so,
  per client.
- Spike output: a short decision record (which clients, which tunnel, which auth, which
  policy) for the user to approve, then a work package. Do not build remote access before
  that decision.

**4C Saved workspaces (+4F).**
- Named workspaces stored under the data directory (`workspaces-saved\<name>.duckdb`),
  separate from session workspaces, never removed by the orphan clean-up, with their own
  total size cap (setting on the Workspace page).
- Tools: `workspace_save(name, overwrite)` writes the session's tables to a named workspace
  (checkpoint, then copy, or `EXPORT DATABASE`-style copy table by table; decide by
  measuring); `workspace_open(name, replace)` copies a named workspace's tables into the
  session workspace; `list_saved_workspaces` lists names, sizes and dates. Agents cannot
  delete or rename saved workspaces; the user does that on the Workspace page.
- From and to files: `workspace_save` and `workspace_open` also accept
  `<shared folder>/<file>.duckdb`, through `ISharedFolders` like import and export. A
  DuckDB file from a shared folder is untrusted: it is only ever attached read-only in file
  mode (never in agent mode), its tables are copied in, and the size cap applies. Check
  DuckDB's storage-version compatibility and refuse files from newer DuckDB versions with
  a clear message.
- 4F in the same package: `workspace_load` records `max_rows`, `max_bytes` and
  `timeout_seconds` in `ArgumentsJson`; so do the other tools with limit arguments
  (`db_query`, `db_exec`, `db_schema`, `workspace_query`, `run_js`, `run_saved_script`).
- Done when: save/open round trips (names and shared-folder files), size caps, refusal of
  bad names and of files outside shared folders, a crafted DuckDB file that tries to reach
  files or load extensions does nothing, saved workspaces survive restarts and clean-up.

**4E Installer and app icon.** Generate `assets/local-mcp.ico` (16-256 px) from the same
drawing as the tray icon (`AppIcon`) with a small script, check the file in, set
`<ApplicationIcon>` for `LocalMcp.exe` (and the bridge), and pass `--icon` to `vpk pack`
so Setup.exe and the shortcuts use it. Done when: the published exe, Setup.exe and the
Start menu shortcut show the icon (check the published files; the installer itself is
checked by hand).

### 4B outcome

Spike done: docs/decisions/0001-cloud-clients.md, accepted with the user's decisions on
2026-12-10. Built as Wave 5 (section 7c).

### Signing (not a work package)

Code-signing keys for publicly trusted certificates must live in hardware since June 2023,
so a CA does not hand out a PFX any more. The PFX path in the release workflow therefore
only fits a self-signed or internal-CA certificate (it signs, but SmartScreen still warns
for everyone who does not trust that certificate). Public trust needs a cloud signing
service: Azure Artifact Signing (organisations in the EU qualify; individual developers
only in the USA and Canada), or a CA's cloud HSM (for example DigiCert KeyLocker,
SSL.com eSigner). See docs/release.md, "Signing".

## 7c. Wave 5: cloud clients (decision 0001)

Remote access for cloud clients through a tunnel the user runs, to a second loopback
listener, with remote static tokens (phase 1) and a built-in OAuth 2.1 authorization server
(phase 2), and a per-client policy. First-class clients: Claude.ai and ChatGPT (the user's
test accounts); Copilot Studio and Microsoft 365 Copilot follow the same standards but are
unverified. Read the decision record before starting a package.

**Step 5-0 (done, coordinator).** Contracts: `ClientOrigin`, `ClientTokenKind` (on
`ClientToken`; `IClientTokenStore.CreateAsync(label, kind)`), `RemoteAccessOptions` and
`IRemoteAccessSettings`, `ClientPolicy` and `IClientPolicyStore`, `OAuthClient` and
`IOAuthClientStore`, `IPairingWindow` (implemented: `Core/Clients/PairingWindow.cs`),
`ConsentRequest`/`ConsentDecision`/`IConsentService` in `Core/Contracts/Clients.cs`;
`ActivityEntry.Origin` and `ActivityFilter.Origin`; `ErrorCode.NotAllowedForClient`;
`ApprovalRequest.Origin`. In the server: `SessionIdentity`, `ClientSession.Origin` and
`PrincipalId`, `McpSessionRunner.OpenSession(identity)` and
`ConfigureServerOptions(options, identity)` filtered by every registered `IToolVisibility`,
`IRemoteAuthExtension` and `RemotePrincipal` (`Server/Transport/Remote/IRemoteAuthExtension.cs`).
Fakes in `tests/LocalMcp.Testing/Wave5Fakes.cs`. These files are shared: report a needed
change instead of making it.

| WP | Name | Owned paths |
| --- | --- | --- |
| 5A | Remote listener and sessions | `Server/Transport/Remote/` (not `OAuth/`, not `IRemoteAuthExtension.cs`), `Server/Transport/Http/`, `Server/Sessions/` (not `SessionIdentity.cs`, `IToolVisibility.cs`), `Core/Clients/` (not `OAuth/`, not `PairingWindow.cs`), tests under `Server.Tests/Transport/`, `Server.Tests/Sessions/`, `Core.Tests/Clients/` |
| 5B | Client policy | `Server/Policy/` (new), `Server/Approval/`, `Server/Tools/`, `Core/Policy/` (new: the policy store), `Core/Activity/` (origin column and filter), tests under `Server.Tests/Policy/`, `Server.Tests/Tools/`, `Server.Tests/Approval/`, `Core.Tests/Policy/`, `Core.Tests/Activity/` |
| 5C | OAuth authorization server | `Server/Transport/Remote/OAuth/`, `Core/Clients/OAuth/`, tests under `Server.Tests/Transport/Remote/OAuth/`, `Core.Tests/Clients/OAuth/` |
| 5D | Clients, activity and consent UI | `App/Features/Clients/`, `App/Features/Activity/`, `App/Features/Approval/`, `App/Shell/Tray/`, `App/Shell/TrayMenuViewModel.cs`, tests under `App.Tests/Features/`, `App.Tests/Shell/` |

**Outcome (integration 5).** All four packages merged without conflicts. Integration:
saved-workspace tools are not offered to remote clients (5B found that a saved
workspace does not record its source profiles); `IClientPolicyStore.Problem` shown on
the Clients page; the page shows the listener's own status; the server instructions
mention `db_exec` only when the session has it; an end-to-end test runs the SDK's OAuth
client through the real remote listener with a tunnel-style public host (dynamic
registration, PKCE, desktop consent, the consented policy, the activity label, revoke).
Left open then and done since: saved workspaces with source profiles (Wave 6); remote
writes, Microsoft and user-added redirect hosts, a refresh-rotation grace period and
lockout thresholds as settings (Wave 7).

Done when, per package: the "Done when" column of decision 0001 section 7. After them:
integration 5 (merge, SPEC 4.1, 7, 10, 12, 13, client setup notes, release), then 5E: the
user with an agent verifies Claude.ai and ChatGPT against the integrated build (decision
0001 section 5), and findings go back into the record.

## 7d. Wave 6: tunnel automation, Finnish UI, project packages

Three features the user asked for on 2026-12-10. The user has decided: sharing is a
**package file**; the UI language follows **Windows' display language with a setting to
change it**, and text agents see (tool descriptions, errors, server instructions) stays
in English. Tunnel automation waits for the decisions in decision 0002 section 5.

### Tunnel automation (decision 0002)

Research: docs/decisions/0002-tunnel-automation.md. Dev Tunnels would fit best, but its
licence allows use only with Visual Studio-family products for development and testing,
so the app cannot automate it unless Microsoft says otherwise. Recommended: **ngrok**
first (fixed free dev domain; the user installs the agent, pastes an authtoken), and
**Cloudflare named tunnel** for users with their own domain on Cloudflare (the app
creates the tunnel and DNS record through the API and runs cloudflared). The app runs
the agent as a child process (Job Object, only while remote access is on), never
bundles it, checks its Authenticode signature before every start, keeps the token with
DPAPI and passes it only in the environment, turns the agent's local inspector off,
takes the public URL from the agent and warns if it ever changes.

### Finnish UI

About 550 UI strings: 273 in 12 XAML files and about 280 in view models; the Clients
page alone has over a third. Design:

- Resources per feature folder (`Features/<X>/Strings.resx` and `Strings.fi.resx`, with
  generated accessors), so parallel packages never edit the same resource file. XAML
  uses `{x:Static}`; changing the language takes effect at the next start.
- `ShellSettings.Language`: `null` (follow Windows), `en` or `fi`; applied at start-up to
  the UI culture before any window is created; dates and numbers follow it.
- What the agent sees stays English. Messages from Core that the UI shows (for example
  validation of a profile) are English today and shared with agents. v1: the UI
  translates the ones it shows by their error code and context where it builds them
  itself; the rest stay English and are listed as a follow-up.
- `docs/glossary-fi.md`: one Finnish term per concept (profiili, työtila, jaettu kansio,
  hyväksyntä, etäyhteys, tunneli, asiakas, tallennettu skripti), written in 6-0 so every
  package uses the same words. The user reviews it.
- A test that fails on literal text in XAML (`Text="..."` and the like) and on a key
  missing from the Finnish resources, so new UI cannot regress.

### Project packages

A `.lmcp` file (zip) the user exports from the app and the recipient imports:

- **Contents, chosen per item on export:** a saved workspace's tables (the DuckDB file,
  through the existing untrusted-file path on import); saved scripts (their pre-approvals
  never travel: imported scripts need the recipient's review); profile templates (kind,
  host, port, database, options; never passwords or key passwords; usernames optional);
  a manifest (format version, app version, created at, created by label, the profiles
  each table came from, a note).
- **Export** from the Workspace page (saved workspaces) and the Scripts and Profiles
  pages; the dialog says plainly that the data inside leaves the machine with the file.
- **Import** shows a preview (tables with row counts, scripts, profile templates,
  conflicts) and imports only what the user ticks: tables become a saved workspace;
  scripts arrive unreviewed and disabled for agents; profiles arrive disabled for agents
  with write mode `Never` until the user enters credentials and sets them up.
- **Untrusted input:** size caps, entry count caps, no path traversal or links, ZIP64
  and compression-ratio limits, manifest schema checked, the DuckDB file handled exactly
  like a shared-folder `.duckdb` (decision for 4C), scripts never run on import.
- **Saved workspaces record their source profiles** (sidecar metadata, kept on save and
  in packages). That also closes Wave 5's open item: remote clients may then open a
  saved workspace whose source profiles are all on their allowlist.
- No agent tool in v1: sharing is the user's act.

### Work packages

**Step 6-0 (done, coordinator).** The user accepted decision 0002 (ngrok first,
Cloudflare second, Dev Tunnels manual; the app may run an agent the user installed).
Localization infrastructure in `src/LocalMcp.App/Localization/`: `T.Get("Area.Name")`,
`T.Format(...)` and `{l:T Area.Name}` in XAML (`xmlns:l="clr-namespace:LocalMcp.App.Localization"`);
the area names the resource file (`Features/<Area>/Strings.resx` + `Strings.fi.resx`,
`Shell`, `Tray` for `Shell/Tray/`, `Common` for shared words); never a `Strings.cs` next
to a `Strings.resx`. `ShellSettings.Language` (null follows Windows) is applied in
`Program.Main` before any window; WPF formats with the regional culture. Tests in
`tests/LocalMcp.App.Tests/Localization/`: every used key in English and Finnish, same
placeholders, and no literal XAML text outside `NotYetTranslated.txt` (each package
removes its files). Glossary: `docs/glossary-fi.md`. No other contracts were needed:
each package owns its own (6A tunnels end to end, 6B the package format and
`Contracts/Workspace.cs`).

Phase 1, in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 6A | Tunnel automation (ngrok, Cloudflare) | `Core/Tunnels/` (new), `Core/Contracts/Tunnels.cs` (new), `Server/Transport/Remote/`, `App/Features/Tunnel/` (new feature area with its own strings; shown inside the Clients page through one host control 6E places) |
| 6B | Project packages + saved-workspace source profiles | `Core/Packages/` (new), `Core/Contracts/Packages.cs` (new), `Core/Contracts/Workspace.cs`, `Core/Workspace/`, `Server/Policy/`, `Server/Tools/Workspace/`, `App/Features/Sharing/` (new page) |
| 6C | Finnish UI: Profiles, Folders, Scripts | those feature folders |
| 6D | Finnish UI: Activity, Approval, About, Shell, Tray; the language selector | those folders, `Shell/` |

**Phase 1 outcome.** All four merged without conflicts. 6A: ngrok and Cloudflare
providers (signer pinned to "ngrok, Inc." and "Cloudflare, Inc.", to confirm on real
binaries; the Cloudflare API token is never stored; the token needs Zone Read too); its
panel is a standalone page until 6E places it. 6B: the Sharing page (not the Workspace,
Scripts and Profiles pages), source profiles in `<name>.sources.json`, remote clients get
saved workspaces back by source profile. 6C and 6D: 258 strings; the language selector
is on the About page (no "restart now": the only restart path is the update's); the shell
remembers the last page by type. Open: a "needs review" state for imported scripts (the
library has none, so they arrive disabled); Core messages shown in the UI stay English.

**Phase 2 outcome.** 6E translated Clients (211 keys) and Workspace (68), placed the
tunnel panel in the Clients page's remote section (the standalone page is gone), refills
the public URL when the tunnel stores one, can start the tunnel when remote access is
turned on without a URL, sends `ngrok-skip-browser-warning` in the reachability probe,
and shows the tunnel in the tray menu. `NotYetTranslated.txt` is empty. Core and server
messages the UI shows as they are (store errors, token label rules, settings file
problems, the tunnel's detail line) stay English.

Phase 2, after phase 1 is merged: **6E** Finnish UI for Clients and Workspace (the pages
6A and 6B add to), and the final sweep (the XAML literal test with an empty allow-list).
New UI in 6A and 6B is written with resources and Finnish from the start.

Done when: 6A, ngrok and Cloudflare paths from "Sign in" to a reachable fixed URL with
a fake agent process in tests, signature and token handling tested, the real agents
checked by hand; 6B, export/preview/import round trip, every untrusted-input refusal,
nothing secret in a package, remote saved-workspace access by source profile; 6C-6E,
every page in Finnish under `fi-FI` and English under `en-US`, screenshots of both, the
literal test green with no exceptions.

## 7e. Wave 7: remote writes, OAuth settings, script review, Core messages in Finnish (done)

Open technical items from Waves 5 and 6, chosen by the user on 2026-12-10. Wave 2's two
"open for later" items are already done (a failed script's `console` reaches the agent
through `LocalMcpException.Details`, and workspace settings have a page), so they are
not in this wave. The user has decided:

- **Remote writes** are offered, per client, with **wait, then retry** for `db_exec`: the
  call waits about 20 s for the user; if the user has not answered, the prompt stays
  open for 10 minutes and the agent is told to call again with the same statement.
  The approval then lets that one identical call run once.
- **Scripts of remote clients may write** (`run_js`, saved scripts), each write asked
  with the **short window only**: unanswered, it is denied and the script fails. A
  script cannot be resumed, so there is no retry.
- **Microsoft redirect hosts** come as ready-made choices that are **off by default**,
  next to a list of the user's own hosts.

### Remote writes (SPEC 7.4)

The policy already has `AllowWrites`, `db_exec` is hidden and refused without it, and
for remote clients `allow` becomes `ask` and saved-script pre-approvals do not apply.
What is missing:

- **The switch.** The client policy editor gets "Allow writes (each one asks)"; turning
  it on shows that the user must be at the desktop to approve and that approved changes
  are made by an agent in the vendor's cloud.
- **Wait, then retry (`db_exec`).** A pending-approval registry in the server, keyed by
  the client's principal (not the MCP session, which cloud clients change), the
  profile's id, the statement and the parameters. The first call opens the prompt and
  waits `min(20 s, the call's time cap - 5 s)`; an answer inside that time is used at
  once. Otherwise the call fails with the new `APPROVAL_PENDING` and a message that tells
  the agent to ask the user and call again with exactly the same profile, `sql` and
  `params`. The prompt stays open for 10 minutes. An identical retry waits for the answer
  the same way (or uses one already given); "allow" lets one identical call run once,
  "deny" makes the next retry fail with `APPROVAL_DENIED`, and expiry with
  `APPROVAL_TIMEOUT`. Each retry still goes through every check (profile enabled, write
  mode, policy, validation), so a change in the app between the calls wins. Pending
  approvals of a client end when its grant or token is revoked, its policy loses
  writes, or remote access is turned off.
- **Short window (scripts).** A write from a remote client's script asks with the same
  wait (20 s, within the cap) and is denied when unanswered (`APPROVAL_TIMEOUT`, with a
  message saying the user was not at the desktop); the prompt closes.
- **Desktop notification.** A remote approval also shows a Windows notification from
  the tray icon (it reaches the user when the window is hidden) and flashes the prompt
  on the taskbar. The prompt shows the client, "remote", the time left, and for a
  retry-style prompt that approving lets the agent's next identical call run.
- **Activity log.** `APPROVAL_PENDING` is logged like any other refused call; the
  approved retry is logged as approved by the user.
- Local clients (pipe, local HTTP) keep today's 2-minute prompt unchanged.

### OAuth and listener settings

- **Refresh-rotation grace period.** Today a client that retries a refresh after a
  network drop presents the token it just rotated and revokes its own grant. New: the
  immediately previous refresh token is accepted once within 2 minutes of its rotation,
  only while the newer one has not been used; it issues a new pair and kills the unused
  one. Any other reuse still revokes the family. Fixed values, not settings.
- **Lockout thresholds as settings.** `RemoteAccessOptions` gets the failure count
  (default 10), window (1 min) and lock duration (5 min), with ranges in `Check()`; the
  listener applies a change without a restart. Shown in an "Advanced" part of the
  Clients page's remote section.
- **Redirect hosts.** Built in stay `chatgpt.com`, `claude.ai` and `claude.com`.
  Microsoft's documented hosts (to be confirmed from Microsoft's documentation in 7B:
  Copilot Studio custom connectors `global.consent.azure-apim.net`, Microsoft 365
  Copilot / Teams `teams.microsoft.com`) are listed as choices, off by default, and the
  user can add exact hosts (HTTPS only, no IP addresses, `localhost` or wildcards).
  Registration (CIMD and DCR) and `/authorize` both check the current list, so turning a
  host off stops its clients at their next authorization; the consent dialog shows when
  a client's host is not a built-in one.

### Review of imported scripts

Scripts from a project package arrive disabled and without pre-approval. New:
`SavedScript.NeedsReview`. Import sets it; the Scripts page shows "Needs review" and a
review view (the source, the profiles it opens, whether it writes) with "Approve and
enable". A script that needs review cannot be enabled for agents any other way; saving
it from the editor counts as review. The Sharing page's import summary says how many
scripts wait for review. Agents never see a script that needs review.

### Core messages in Finnish

The UI shows some text built in Core as it is, in English: settings-file and store
problems (`Problem`), validation sentences (`Check()`), the tunnel's detail line and
signature problems, saved-workspace problems, and project package refusals. Design:

- Core gets resources (`Core/Localization/`, `Strings.resx` + `Strings.fi.resx`, with a
  small accessor like the App's `T`), and the Finnish satellite of Core ships with the
  app.
- **Only text that the user reads moves to resources.** A message that reaches an agent
  (every `LocalMcpException` a tool returns, server instructions, tool descriptions)
  stays English, whatever the UI language: the server runs in the same process, under
  the same UI culture. Where one message goes both ways, the agent's copy is looked up
  with the invariant culture.
- A test runs tool calls under `fi-FI` and fails on any non-English agent message; the
  key and placeholder tests are extended to Core's resources.
- The glossary is extended with the new terms.

### Work packages

**Step 7-0 (done, coordinator).** Contracts and shared files:
`ErrorCode.ApprovalPending` ("APPROVAL_PENDING"); `ApprovalRequest.Deadline` (when an
unanswered prompt closes, for the prompt to show) and `ApprovalRequest.RunsOnRetry`;
`RemoteAccessOptions.MaxFailedAuth`, `FailedAuthWindow`, `LockDuration` and
`ExtraRedirectHosts`, with ranges and `IsRedirectHostName` in `Check()`;
`SavedScript.NeedsReview`; `Core/Localization/CoreText` (`Get`, `Format`, `InCulture`,
`Invariant`; `Strings.resx` + `Strings.fi.resx`, one sample key) and `NeutralLanguage` /
`SatelliteResourceLanguages` in the Core csproj; `ManualApprovalService` in
`tests/LocalMcp.Testing/Wave7Fakes.cs` (prompts the test answers later). These files are
shared: report a needed change instead of making it.

Phase 1, in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 7A | Remote writes | `Server/Approval/`, `Server/Policy/`, `Server/Tools/DbExecTool.cs`, `Server/Tools/Scripting/`, `App/Features/Approval/`, `App/Shell/Tray/`, in `App/Features/Clients/` only `ClientPolicyEditor*`, tests under `Server.Tests/Approval/`, `Server.Tests/Policy/`, `Server.Tests/Tools/`, `App.Tests/Features/Approval/` |
| 7B | OAuth and listener settings | `Core/Clients/` (remote access settings), `Core/Clients/OAuth/`, `Server/Transport/Remote/` (with `OAuth/`), in `App/Features/Clients/` everything except `ClientPolicyEditor*`, tests under `Core.Tests/Clients/`, `Server.Tests/Transport/Remote/`, `App.Tests/Features/Clients/` |
| 7C | Review of imported scripts | `Core/Scripts/`, `Core/Packages/` (import), `Server/Tools/Library/`, `App/Features/Scripts/`, `App/Features/Sharing/`, tests under `Core.Tests/Scripts/`, `Core.Tests/Packages/`, `App.Tests/Features/Scripts/`, `App.Tests/Features/Sharing/` |

7A and 7B both add keys to `App/Features/Clients/Strings*.resx`; the integration merges
them. Phase 2, after phase 1 is merged, because it touches messages across Core:

| WP | Name | Owned paths |
| --- | --- | --- |
| 7D | Core messages in Finnish | `Core/Localization/`, message text in `Core/` and `Server/` (no behaviour changes), the App pages that show those messages, `docs/glossary-fi.md`, `tests/LocalMcp.App.Tests/Localization/`, the new culture test |

Done when: 7A, every path of the pending registry with a fake clock (answer inside the
wait, pending then allow, deny, expiry, different parameters or client, one run per
approval, revoke and switch-off clearing it), script writes denied when unanswered, local
prompts unchanged; 7B, the grace period (one retry accepted, a second reuse revokes, an
old token revokes), lockout values applied live, redirect hosts checked at registration
and authorization; 7C, import sets the flag, enabling needs review, agents never see an
unreviewed script; 7D, the culture test green, every page's Core text in Finnish under
`fi-FI`. Integration 7: merge, SPEC 7.2, 7.4, 9.4, 9.6, 10 and 12, release. Then by hand:
a remote write from Claude.ai and ChatGPT, to see whether each agent retries after
`APPROVAL_PENDING` as told (part of 5E).

### Outcome

All four packages were merged; SPEC 4.1, 4.2, 6, 7.2, 7.3, 7.4, 9.5, 9.6 and 12 describe
the result.

- **7A** as designed: a pending-approval registry keyed by client, profile id, statement
  and canonical JSON parameters; the tray notification, taskbar flash and time left on the
  prompt; script writes with the short window only. An unused Allow lapses at the
  10-minute deadline; a Deny or expiry is remembered 10 more minutes so the retry can be
  told. Outside its paths: `ToolCall.Note` (an approved remote write is noted in the
  activity log) and a lock in the App tests' STA helper, which fixed WPF tests that
  deadlocked intermittently when run in parallel.
- **7B** as designed. Turning a redirect host off stops new authorizations only; grants
  already given keep refreshing until the user revokes them. A grace retry from another
  client or for another resource revokes the family; old access tokens without a recorded
  refresh hash survive a grace retry until they expire.
- **7C** as designed; the review view's list of profiles a script names is best-effort.
- **7D**: Core strings stay English; `CoreText.Message` attaches the UI-language copy to
  the string object and the App shows it with `CoreText.ForUser`, so a message that can
  reach both an agent and the UI needs no special handling. Database and driver errors,
  agent-only paths and the activity log stay English. A culture test runs tool calls under
  fi-FI and fails on Finnish agent text.
- Integration: the remote client's policy summary now says whether it may write; the
  native memory cap test allows 2 MiB of extra peak charge (a CI runner went 1 MiB over).

## 7f. Wave 8: window and tray, About page, signing, Dev Tunnels hidden, file formats (done)

Asked by the user on 2026-12-10, with these decisions: closing the window exits the app,
minimizing sends it to the tray; the About page shows the contributors, fetched when a
release is built, and a link to the repository (public since 2026-12-10); Dev Tunnels is
hidden from the UI for now; the self-signed certificate already in the repository
secrets is enough to start with; Excel, JSON and NDJSON files join CSV and Parquet. The
larger part of "other data sources", HTTP and GraphQL APIs, is Wave 9 (section 7g).

### Window and tray (SPEC 4.2)

- Closing the main window (the X, Alt+F4) exits the app at once, like the tray's "Exit":
  every session ends, an open approval prompt counts as Deny, and a running query or
  script is cancelled. No confirmation. The "still running in the tray" notice and its
  `TrayHintShown` setting go away (the setting is ignored when read).
- Minimizing hides the window and its taskbar button; the tray icon brings it back
  (double-click or "Show"). The tray icon is always there while the app runs.
- Started by the bridge (`--minimized`), the app still starts in the tray.
- Windows ending the session, "Restart to update" and the single-instance hand-off keep
  working as they do.
- A bridge whose app was closed stops with its "app not running" message; the client
  starts a new bridge, which starts the app again (SPEC 4.1, unchanged).

### About page

- A link to the repository, `https://github.com/wex/local-mcp`, and to its releases
  (release notes). Links open in the default browser; only these `https` URLs, built in.
- **Contributors**, read from a file embedded in the app: login, link to the GitHub
  profile, number of contributions; no e-mail addresses and no avatars, so the page makes
  no network call. The release workflow writes the file from the GitHub API
  (`repos/{repo}/contributors`, users only, bots left out) before the build, with its
  `GITHUB_TOKEN`; a failed fetch fails the release. Local and CI builds use the file
  checked into the repository, which the workflow does not commit back; it is refreshed by
  hand now and then.

### Signing

Already in place: the repository secrets have held a self-signed certificate
(`CN=local-mcp`, valid until 2029-12-10) since 2026-12-10, and the release workflow
signed v0.4.0 and v0.5.0 with it. It is enough to start with: every release is signed by
the same key, so a user can check that two releases come from the same place, and
machines that trust the certificate (imported into Trusted People / Trusted Publishers,
or deployed by Group Policy) see a known publisher. It does not stop SmartScreen's warning
for anyone else; that needs a publicly trusted certificate through a cloud signing service
(docs/release.md), and the workflow needs no change for it beyond its signing step.

- The workflow exports the certificate's public part and attaches it to the release as
  `local-mcp-codesign.cer`, and prints its SHA-256 thumbprint in the release notes.
- After packing it checks that `LocalMcp.exe`, `local-mcp-bridge.exe`,
  `LocalMcp.ScriptWorker.exe` and `Setup.exe` carry a signature by that certificate (the
  chain is untrusted on the runner, so it compares the signer's thumbprint), and fails if
  not.
- docs/release.md gets "Trusting the certificate" (how to check the thumbprint and import
  the `.cer`), and stops saying releases are unsigned; so do SPEC 10, the PLAN status and
  the v0.4.0 and v0.5.0 release notes.

### Dev Tunnels hidden

- The Clients page's setup texts drop the Dev Tunnels card; ngrok and Cloudflare remain,
  run from the app, with "your own tunnel" as the manual route. Hints that use a
  `devtunnels.ms` address as their example use a neutral one.
- The `HostRewrites` setting stays (any tunnel that rewrites `Host` needs it) under the
  remote access section's advanced settings, with a neutral example.
- Nothing is removed from Core: a user who runs Dev Tunnels by hand still can. SPEC 4.1
  and 10 and decision 0002 say Dev Tunnels is hidden until its licence question is
  settled (decision 0002, item 3).

### File formats (SPEC 9.2)

- `workspace_import` reads Excel (`.xlsx`, one sheet: the first, or `sheet` by name), JSON
  (an array of objects, or one object) and NDJSON from shared folders, next to CSV and
  Parquet. The format comes from the file extension or the `format` argument.
- `workspace_export` writes JSON (an array of row objects) and NDJSON; Excel export is
  later.
- Files are untrusted, like project packages: an `.xlsx` is a zip, so it gets the same
  entry-count, size and compression-ratio caps; formulas are read as their cached values
  and never evaluated; external links, macros (`.xlsm` is refused) and embedded objects
  are ignored. JSON depth and size have caps; nested objects and arrays become DuckDB
  `STRUCT`/`LIST` or JSON columns as `read_json` infers them.
- How: JSON and NDJSON through DuckDB's built-in `read_json` under the existing lockdown
  (no extension is installed or loaded). Excel through a .NET reader in the app (Open XML
  SDK, MIT) that streams rows into the workspace with the appender, because DuckDB's
  `excel` extension would have to be downloaded, which the lockdown forbids. The step 8-0
  spike confirms both: `read_json` works with `enable_external_access = false` and
  `allowed_directories`, and the reader handles a large sheet within the memory budget.
- Saved-workspace sources: an import stays of unknown origin (SPEC 9.2).

### Work packages

**Step 8-0 (done, coordinator).** Spike: `system.main.read_json` reads a JSON array, a
single object and NDJSON (`format='newline_delimited'`) under the full lockdown with the
file in `allowed_paths`, infers `STRUCT` and `LIST` columns, and other files stay refused;
Open XML SDK 3.5.1 streams a 200,000-row sheet (600,000 cells) in 1.3 s with about 30 MiB
of managed memory and reads formulas' cached values. Contracts: `FileFormat.Xlsx`,
`Json`, `Ndjson`; `ImportOptions` (`Sheet`) and an `IWorkspace.ImportAsync` overload
taking it (a default that refuses a sheet, which the workspace overrides);
`DocumentFormat.OpenXml` in central package management and the Core project; the
contributors file `App/Features/About/contributors.json` (`schemaVersion`, `repository`,
`contributors`: `login`, `url`, `contributions`), which 8B embeds and the release
workflow overwrites.

Phase 1, in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 8A | Window and tray | `App/Shell/` (not `Shell/Tray/` beyond what closing needs), tests under `App.Tests/Shell/` |
| 8B | About page and release | `App/Features/About/`, `.github/workflows/release.yml`, `build/`, `docs/release.md`, tests under `App.Tests/Features/About/` |
| 8C | Dev Tunnels hidden | `App/Features/Clients/RemoteSetupTexts.cs` and the Dev Tunnels keys and hint texts in `App/Features/Clients/` and `App/Features/Tunnel/` resources, tests under `App.Tests/Features/Clients/` |
| 8D | File formats | `Core/Workspace/` (import and export), `Server/Tools/Workspace/` (arguments and descriptions), tests under `Core.Tests/Workspace/`, `Server.Tests/Tools/` |

Done when: 8A, closing exits (sessions end, a prompt is denied), minimizing hides to the
tray and the tray brings the window back, `--minimized` unchanged; 8B, the page shows the
links and the embedded contributors, a release run attaches the `.cer` and fails on an
unsigned exe; 8C, no Dev Tunnels text left on the pages; 8D, each new format imports
(and JSON/NDJSON export) through the real tools, every untrusted-file refusal is tested,
and the lockdown still blocks other file access. Integration 8: merge, SPEC 4.1, 4.2, 9.2
and 10, decision 0002, release notes corrections, release v0.6.0.

### Outcome

All four packages were merged; SPEC 4.1, 4.2, 9.2 and 10, README and decision 0002
describe the result.

- **8A** as designed, with a `MainWindowPresenter` for the window glue; it reacts to
  `Closed` rather than `Closing`, so the exit never closes a window twice. A single click
  on the tray icon (or "Open local-mcp") brings the window back, as before.
- **8B**: the signature check runs on what users install (`Setup.exe` and the
  executables inside the full package and the portable zip), because `vpk pack` signs
  copies and leaves the publish folder unsigned. The `.cer` is attached after the release
  is public, so a failure there leaves a release without it. Windows trusts the
  self-signed signature only with the certificate in Trusted Root (Trusted People or
  Trusted Publishers alone are not enough); docs/release.md says so, with a warning.
  "Contributors" is "Osallistujat".
- **8C**: the host rewrites moved under Advanced with their own Save; the main Save
  keeps the stored value.
- **8D**: the Excel reader uses a forward-only `XmlReader` over each part instead of
  `OpenXmlReader`, so one crafted cell cannot load gigabytes before a cap applies; two
  passes over the sheet (types, then rows). `read_json` has no depth limit and its
  `maximum_object_size` is only a buffer size, so the app checks JSON with a streaming
  reader first. An NDJSON file with a byte order mark is read in `unstructured` mode.
- Integration: a race in the Wave 7 remote retry tests (the call counted as waiting
  just before its prompt opened) fixed in the tests.

## 7g. Wave 9: HTTP and GraphQL APIs as data sources (done)

The rest of SPEC 12's "other data sources". Decisions (2026-12-10): REST APIs and
GraphQL; writes allowed like `db_exec` (write mode `never`, `ask` or `allow`, `never` by
default); authentication by API key, bearer token, basic and OAuth 2 client credentials.
OAuth sign-in to a user's own SaaS account (authorization code) is later.

### Model

An **API source** is its own kind of entry, next to profiles, not a new `DatabaseKind`:
its settings (base URL, authentication, allowed paths) and its tools share nothing with
SQL drivers, and every `db_*` tool would otherwise need a guard. It reuses what profiles
have: a unique name (same rules, one namespace with profiles so an agent never confuses
them), a description agents see, the secret store (keyed by its id), a write mode, limit
ceilings (rows, bytes, time), "enabled for agents", and the remote client policy.

- **REST source:** an `https` base URL (`http` only to a loopback address), optional
  default headers, optional allowed path prefixes (empty means all paths under the base),
  optional OpenAPI document URL, rate limit (requests per minute, default 60), and
  "POST paths that only read" for APIs that search with POST.
- **GraphQL source:** one `https` endpoint; queries read, mutations write, subscriptions
  are refused. The operation type is found by parsing the document (a small parser for
  the executable-definitions grammar); a document with several operations needs
  `operation_name`, and its chosen operation decides.
- **Authentication:** none; API key in a header or query parameter; bearer token; basic;
  OAuth 2 client credentials (token URL on the same or a stated host, client id, secret,
  scope, audience; the token is cached in memory until shortly before it expires and
  never stored). Secrets go to DPAPI like database passwords.
- Store: `api-sources.json` next to `profiles.json`, with the same rules (never
  overwritten when unreadable, problems shown on the page).

### Tools (SPEC 5)

- `list_apis`: name, kind, description, base URL, write mode, limits, allowed paths, and
  whether an API description is available. `list_profiles` says that APIs are listed by
  `list_apis`.
- `api_describe`: the operations and schemas from the source's OpenAPI document (fetched
  through the same guard, cached, size-capped, summarised: paths, methods, parameters,
  short descriptions), or for GraphQL the schema from an introspection query (summarised
  types and fields; `type` argument for one type in full).
- `api_get`: a GET (or a "read" POST) on a path relative to the base, with `query`
  parameters and `headers` from a small allowed set (`Accept`, `Accept-Language`,
  `If-None-Match`, plus names the source allows). Returns `status`, selected response
  headers (`Content-Type`, `Link`, `ETag`, rate-limit headers), and the body: parsed JSON
  as structured content, text truncated at the byte cap, other content types refused with
  their type and size. A non-2xx answer is a result, not an error, so the agent sees the
  API's message.
- `api_request`: POST, PUT, PATCH or DELETE with a JSON (or form) body; a write, gated by
  the write mode and the approval prompt like `db_exec`, which shows the source, method,
  full URL and body. Remote clients follow SPEC 7.4: the short window, then
  `APPROVAL_PENDING` and an identical retry (keyed by client, source id, method, path,
  query and canonical body).
- `graphql`: `query`, `variables`, `operation_name`; a query reads, a mutation is a write
  as above. GraphQL `errors` come back as data next to `data`.
- `workspace_load` gains an API form (`api`, `path` or `query`, `paginate`): it follows
  pages (a `Link: rel="next"` header, a cursor field, or page/offset parameters) up to the
  load ceiling and a page cap, flattens the chosen array (`records` path) into a table,
  and records the API source as the table's origin. The rows never pass through the
  model.
- Scripts: `api.get`, `api.request` and `api.graphql` in the host API, through the same
  checks, approval and activity log (one entry per call).

### Guardrails (SPEC 7)

- **Only the configured place:** the agent gives a path relative to the base, never a URL.
  The app joins and normalises it, refuses `..`, encoded slashes, a different scheme,
  host or port, user info and fragments, and checks the allowed prefixes. Redirects are
  followed only for reads, only to the same origin and under the base path, at most five;
  any other redirect is returned as the result (status and `Location`), not followed.
- **Headers:** the app sets authentication, `Host`, `Cookie` (never), `User-Agent`
  (`local-mcp/<version>`) and `Content-Length`; an agent cannot set or override them.
- **Secrets never leave:** they are not in tool arguments, results, the activity log or
  error messages. A response that contains a secret value (an API echoing its key) has it
  replaced with `[redacted]`, in bodies and headers. `Set-Cookie` and
  `WWW-Authenticate` details are dropped.
- **Limits:** the profile-style ceilings (bytes, time; rows for loads), the per-source
  rate limit (a `429` with `Retry-After` is waited out once within the time cap, then
  returned), a cap on concurrent requests per source, and on pages per load.
- **Read-only is the API's promise, not enforced:** a GET can change state on a badly
  designed API, and a GraphQL query is only by convention free of side effects. As with
  databases (threat model 7.1), the credential's rights are the real boundary: the
  source's page says to use a read-only key where the API offers one.
- **Network:** the user names the host, so private and loopback addresses are allowed
  (internal APIs are a main use); DNS is resolved per request and the connection goes to
  the resolved address; the system proxy and certificate store apply; TLS errors fail
  with `CONNECTION_FAILED`, with no way to ignore them.
- **Data steers agents:** API responses are untrusted data like query results; the
  server instructions' rule covers them.
- **Activity log:** source, method, path and query (secrets redacted), request body,
  status, bytes, duration and outcome; never response bodies.
- **Remote clients (7.4):** a policy gains allowed APIs (none by default), listed and
  refused exactly like profiles (`UNKNOWN_API` reads as a missing one). Saved workspaces
  count API sources as source profiles do. New tools are not offered to remote clients
  until the policy allows an API.
- **Project packages:** API source templates (no secrets, disabled, write mode `never`)
  are later.

### App

- A new **APIs** page (Finnish "Rajapinnat"), like Profiles: list, editor (kind, base URL,
  authentication with its secret, allowed paths, OpenAPI URL, headers, limits, write
  mode, enabled), "Test" (a GET on a path the user gives, or an introspection query,
  showing status and timing, never the secret), problems of the file.
- Approval prompt shows an HTTP write (method, URL, body, pretty-printed JSON).
- Activity page shows API entries and filters by source.
- Clients page's policy editor lists allowed APIs.

### Work packages

**Step 9-0 (done, coordinator).** `Contracts/Apis.cs`: `ApiSource` (with `ApiAuth`,
`ApiLimits`, allowed paths, read POST paths, default and allowed headers, OpenAPI URL,
write mode, ceilings, rate limit), `IApiSourceStore`, `IApiClient` (`Classify`,
`ParseOperation`, `DisplayUrl`, `SendAsync`, `GraphQlAsync`, `DescribeAsync`, with
`ApiRequest`, `ApiBody`, `GraphQlRequest`, `ApiResponse`), `ApiPagination`,
`ApiLoadRequest`/`ApiLoadResult` and `IApiWorkspaceLoader`. The secret of an API source is
stored in `ISecretStore` under its id as `SecretKind.Password` (no new kind).
`ErrorCode.UnknownApi` ("UNKNOWN_API") and `ApiError` ("API_ERROR");
`ClientPolicy.AllowedApis` and `AllowsApi`; `ApprovalRequest.Kind` (`Sql`, `Http`,
`GraphQl`); `SourceProfile.Kind` (`Profile`, `Api`); `ActivityEntry.HttpStatus`, stored
by activity schema version 4 (done here, with its migration test). Fakes in
`tests/LocalMcp.Testing/Wave9Fakes.cs`: `InMemoryApiSourceStore` and a scripted
`FakeApiClient`.

Phase 1, in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 9A | API client | `Core/Apis/` (store, URL guard, authentication and client credentials, redaction, rate limit, pagination, GraphQL operation parser, OpenAPI and introspection summaries), tests under `Core.Tests/Apis/` |
| 9B | APIs page | `App/Features/Apis/` (new page, editor, test button), tests under `App.Tests/Features/Apis/` |

Phase 2, after 9A:

| WP | Name | Owned paths |
| --- | --- | --- |
| 9C | API tools | `Server/Tools/Apis/` (new), `Server/Tools/Workspace/` (the API load), `Server/Approval/` (HTTP writes and remote retry), `Server/Policy/` and `Core/Policy/` (allowed APIs, stored and checked), `Core/Workspace/SavedWorkspaceSources.cs` (the source kind), `Server/Tools/Scripting/` and the worker's host API, tests under `Server.Tests/` and `Core.Tests/` for these |
| 9D | App integration | `App/Features/Approval/` (HTTP prompt), `App/Features/Activity/`, `App/Features/Clients/ClientPolicyEditor*`, tests under the matching `App.Tests/Features/` folders |

Done when: 9A, every guard refusal (path escape, encoded slash, foreign redirect, header
override, oversize, timeout, rate limit), each authentication kind against a test server,
token caching and expiry, redaction of echoed secrets, the GraphQL operation types, each
pagination style; 9B, editing, secrets, test button and file problems; 9C, every tool
through the real server with a local test HTTP server, writes per write mode, the remote
short window and retry, allowed APIs, the load's source record, scripts; 9D, the prompt,
activity entries and the policy list. Integration 9: merge, SPEC 5, 6, 7, 8 (API sources
as their own section), 9.2 and 12, glossary, release. Then by hand: a real public API
(read) and a test API with writes.

### Outcome

All four packages were merged; SPEC 5, 6, 7.2-7.4, 8.4 (new), 9.1, 9.2 and 12 describe the
result.

- **9A**: `Core/Apis/` with one `SocketsHttpHandler` per process (no automatic redirects,
  no cookies, system proxy, two-minute pooled connections), a token bucket per source on
  `TimeProvider`, a client-credentials token cache keyed by a hash of its settings (form
  credentials first, then HTTP Basic on `invalid_client`), a recursive-descent GraphQL
  parser, OpenAPI (JSON only: YAML would need a new dependency) and introspection
  summaries, and the loader's typing. The API store refuses a profile's name; the
  Profiles page refuses an API's name (9D), because the profile store cannot see API
  sources without a DI cycle.
- **9B**: the APIs page tests with the saved secret only; a secret typed but not saved
  asks to save first (the client reads secrets from the store).
- **9C**: `IScriptHost` gained the API calls (a contract addendum with refusing defaults),
  the worker protocol is version 2, and `workspace_load` now requires only `table`.
  `ApiAccess` mirrors the client's header rules so a bad request is refused before the
  prompt; the header-value length and body size are still checked only after approval.
- **9D**: the approval prompt, the Activity page (HTTP column, "Profile or API"), allowed
  APIs in the client policy editor and the summary, and the Profiles page's name check.
  It changed `RemoteAccessViewModel` and the consent service outside its paths, to pass the
  API names to the editor.
- Integration: the prompt shows the agent's own headers and the chosen GraphQL operation
  (both part of the retry key); an API load logs its `api` argument so the Activity page
  recognises it; Core's Finnish texts use the APIs page's terms (todennus, tunnuksen
  osoite, käyttötunnus); the glossary has the API terms.

## 7h. Wave 10: Python scripts with access to the machine (done)

The user asked on 2026-12-11 for a second script language that can reach the operating
system when needed, so that sensors and other devices (serial ports, USB/HID, Bluetooth
LE, Modbus, OPC UA, MQTT) can serve as data sources. Python with uv was chosen over
PowerShell, C# and Node.js for its device libraries and because the user installs
nothing (SPEC 9.3 already sketched it). Decisions (2026-12-11):

- **Local clients only.** Remote (cloud) clients never run Python: the tools are not
  offered to them, whatever their policy says.
- **Approval:** agent-written code asks the user; the user can allow it once or **for the
  session** (the same code, packages and Python version may then run again in that MCP
  session without asking). Saved scripts the user reviewed can be marked to run without
  asking.
- **Packages:** any PyPI package a script declares, shown in the approval prompt; an
  optional allow-list in the settings refuses others.
- **Runtime:** the app downloads a pinned uv release and checks its SHA-256; uv installs a
  pinned, uv-managed CPython. Nothing for the user to install.

### What it is not

Python runs **without a sandbox**, as the Windows user, at Medium integrity: it can read
and write the user's files, use the network and any device the user can. Nothing in the
app can narrow that without also hiding the devices. The guardrails are therefore the
switch that turns it on, the approval of every new piece of code, local clients only,
process limits, and the activity log. SPEC 7.1's threat model gains this: data from a
database or an API may steer an agent into writing harmful code, and the approval
prompt (showing all of it) is what stops it.

### Runtime (SPEC 9.3)

- **Off by default.** A "Python" section (on the Scripts page) turns it on, after a
  warning that says the above in plain words. Turning it off hides the tools at once and
  kills running Python processes.
- **Install:** on first use the app downloads uv for `x86_64-pc-windows-msvc` from the
  pinned GitHub release, checks the SHA-256 built into the app, unpacks it under
  `AppPaths` (an app-owned tools folder), then runs `uv python install <pinned version>`
  with `UV_PYTHON_INSTALL_DIR`, `UV_CACHE_DIR` and `UV_TOOL_DIR` in app-owned folders and
  `UV_NO_CONFIG` set, so no user or system uv configuration applies. The section shows
  the state (not installed, installing, ready, failed with the reason), the versions, the
  cache size, and buttons to install, repair and clear the cache. Updating the pins is a
  code change, like cloudflared's.
- **Network:** uv uses the system certificate store (`UV_NATIVE_TLS`) and the user's
  proxy settings passed as `HTTPS_PROXY`/`HTTP_PROXY` when the system has one, so
  corporate networks work. Packages come from PyPI only (another index is later).
- **Runs:** each run gets a fresh folder under the app's temp folder, deleted afterwards.
  The script is written there as `main.py` with its PEP 723 block; the app runs
  `uv run --no-project --no-config --python <managed> --script main.py` in a job object
  (memory cap, time cap, killed with the app or on pause; child processes allowed, since
  uv starts Python and packages may start helpers), at Medium integrity even when the app
  is elevated (the script worker's launcher), with a minimal environment (no app secrets;
  `PYTHONNOUSERSITE`, `PYTHONSAFEPATH`, `PYTHONUTF8`), stdin closed, and stdout/stderr
  captured as the console with the existing caps.
- **Limits:** time 60 s by default (up to 30 min, settings), memory 1 GiB by default
  (settings), console and result sizes as for `run_js`. Waiting for approval does not
  count. The first run of a new package set also downloads it; that time counts, and the
  result says when packages were installed.

### Host API (`localmcp` module)

A small pure-Python module, shipped in the app and put on the run's path, talks to the
app over a named pipe created for that run (current user only, random name, a per-run
token as the first message, closed when the run ends). On the app side the calls go to the
same `IScriptHost` as `run_js`, so every guardrail applies unchanged: profiles, write
modes and approval, APIs (8.4), the workspace, the activity log (`run_python/query`, ...).

| Name | Purpose |
| --- | --- |
| `localmcp.args` | The call's `args` |
| `localmcp.output(value)` | Sets the result (JSON-serialisable); the last call wins |
| `localmcp.open(profile)` | A connection: `.query(sql, params)`, `.exec(sql, params)`, `.tables()`, `.describe(t)` |
| `localmcp.workspace.query(sql, params)` | Query the session's workspace |
| `localmcp.workspace.import_file(table, name, replace=False)` | Import a CSV, Parquet, JSON, NDJSON or Excel file the script wrote in its run folder into a workspace table (unknown origin), so device data never passes through the model |
| `localmcp.api.get/request/graphql(...)` | API calls, as in `run_js` |

Query results are lists of dicts with `columns` and `truncated` attributes. A failing host
call raises `localmcp.HostError` with `code`. The module works with the standard library
only.

### Tools and the script library

- `run_python` (`source`, `args`, `timeout_seconds`): offered only to local sessions and
  only while Python is on and ready. Before asking, the app parses the PEP 723 block
  (packages, `requires-python`), checks the allow-list, and refuses a malformed block with
  `USAGE`. The prompt (new `ApprovalKind.Python`) shows the whole source, the packages,
  the arguments and the warning, with Allow once, Allow for this session, and Deny.
  "For this session" covers the same source, packages and Python version (a SHA-256 over
  them) until the MCP session ends. Denied: `APPROVAL_DENIED`; unanswered after 2 minutes:
  `APPROVAL_TIMEOUT`. A failed script returns `SCRIPT_ERROR` with the traceback and the
  console in `details`.
- **Saved scripts** gain a language (`JavaScript`, `Python`). `list_saved_scripts`
  shows it; `run_saved_script` runs Python scripts the same way. A saved Python script
  may be marked "run without asking" by the user; editing its source or packages clears
  the mark unless the user confirms again (the rule writes' pre-approval already follows).
  Its writes through `localmcp` still follow write modes and approval, and its own
  "allow writes without asking" works as for JavaScript.
- **Project packages:** Python scripts travel like JavaScript ones: they arrive disabled,
  needing review (Wave 7), never marked to run without asking.
- **Activity log:** `run_python` entries record the source, packages, Python version,
  arguments, exit code, duration, how it was approved (once, for the session, saved
  script) and the outcome; host calls get their own entries.

### App

- Scripts page: a "Python" section (switch with warning, runtime state and buttons,
  limits, package allow-list); a language choice in the script editor; "run without
  asking" for Python scripts; the review view shows the packages.
- Approval prompt: the Python kind (source with line numbers, packages, arguments,
  the warning, the three buttons).
- Activity page: `run_python` entries with packages and exit code.

### Work packages

**Step 10-0 (done, coordinator).** Spike (2026-12-11):
- uv 0.13.14 `uv-x86_64-pc-windows-msvc.zip` (16 MB, SHA-256
  `6590eab7ee7abf178b34ac8213e3b9ecff61c79c04a4f84cc381481cd0269113`); `uv.exe` is
  Authenticode-signed by "OpenAI OpCo, LLC", so the app checks the signer as well as the
  hash. `uv python install 3.14` put CPython 3.14.10 (60 MB) into `UV_PYTHON_INSTALL_DIR`
  in about 1 s. Pin: CPython 3.14 (wheels for device libraries are most complete there).
- `uv run --no-project --no-config --python 3.14 --script main.py` with a PEP 723 block
  (`pyserial`): 0.5 s with the first install, 0.2-0.4 s warm, 0.18 s with `UV_OFFLINE`.
  The file must be UTF-8 **without a BOM**, or uv ignores the block. `UV_NATIVE_TLS` is
  deprecated: use `UV_SYSTEM_CERTS`. Set `UV_PYTHON_DOWNLOADS=never` when running.
- Started suspended in a job object (kill on close, memory cap, active-process limit 16,
  UI restrictions), a run used 4 processes (uv, its launcher, Python) in about 0.2 s;
  terminating the job killed all of them. A Python script reached a named pipe (current
  user only) with a per-run token, length-prefixed JSON both ways, non-ASCII intact; no
  app environment variable leaked into the run.

Contracts: `ScriptLanguage`, `SavedScript.Language` and `RunWithoutAsking`;
`ApprovalKind.Python`, `ApprovalDecision.AllowForSession` and
`ApprovalRequest.OffersSessionApproval`; `IScriptHost.ImportRunFileAsync` (a default that
refuses); `Contracts/Python.cs`: `PythonSettings` (with `Check()` in English and Finnish)
and `IPythonSettings`, `IPythonRuntime` (status, install, repair, clear cache, `Inspect`,
`RunAsync` with an `IScriptHost`), `IPythonHostBridge` and `IPythonHostBridgeFactory`.
Fakes in `tests/LocalMcp.Testing/Wave10Fakes.cs`: `InMemoryPythonSettings`,
`FakePythonRuntime`.

Phase 1, in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 10A | Python runtime | `Core/Python/` (settings store, uv download and hash check, managed Python, run folders, PEP 723 parser, allow-list, process launch in a job object), tests under `Core.Tests/Python/` |
| 10B | Host bridge | the `localmcp` module (embedded resource) and `IPythonHostBridgeFactory`, the per-run pipe server mapping to `IScriptHost` (`Server/Tools/Python/Bridge/`), tests under `Server.Tests/Tools/Python/` |
| 10C | App | Scripts page Python section, language and "run without asking" in the editor and review, the Python approval prompt with "Allow for this session", activity display; tests under the matching `App.Tests` folders |

Phase 2, after phase 1:

| WP | Name | Owned paths |
| --- | --- | --- |
| 10D | Tools and library | `run_python`, `run_saved_script` for Python, `list_saved_scripts` language (`Server/Tools/Python/` outside `Bridge/`, `Server/Tools/Library/`), `ImportRunFileAsync` in `Server/Tools/Scripting/SessionScriptHost`, the session approval cache (`Server/Approval/`), never for remote clients (`Server/Policy/`), server instructions, Python scripts in the library store and packages (`Core/Scripts/`, `Core/Packages/`), tests under these |

Done when: 10A, install from a local test server with a good and a bad hash, settings,
PEP 723 parsing and allow-list, a run's environment, limits and kill on pause (with a
real uv and Python where the machine has network; skipped otherwise); 10B, every host
call from a real Python process through the pipe, the token check, no other process can
connect; 10C, the section, the prompt's three answers, the editor; 10D, `run_python`
through the real server: asks, allow once, allow for the session (same code runs without
asking, changed code asks), deny, timeout, a saved script run without asking, remote
sessions never see the tools, a script reading a simulated device (a loopback TCP Modbus
or serial-over-TCP simulator) into the workspace. Integration 10: merge, SPEC 7.1, 7.2,
7.3, 9.3 (rewritten), 9.5, 9.6 and 12, glossary, release. Then by hand: a real USB serial
or BLE sensor.

### Outcome

All four packages were merged; SPEC 5, 7.1-7.4, 9.3 (rewritten), 9.5, 9.6 and 12 describe
the result.

- **10A**: settings and the PEP 723 parser in `Core/Python/`, the runtime in
  `Scripting/Python/` (the suspended start and job code moved to a shared
  `Worker/SuspendedProcess.cs`; the JS worker keeps its one-process job). The script is
  `main-<id>.py` so uv's per-script environment can be removed after each run; uv is
  installed with `--no-bin --no-registry`. Real runs (opt-in, `LOCALMCP_PYTHON_TESTS=1`):
  install 3-4 s, a first run with a new package 0.33 s, warm 0.16 s.
- **10B**: the `localmcp` package and the per-run pipe. The client's identity is checked
  after its first message, because Python opens the pipe at impersonation level.
- **10C**: the Python section, editor and review, the three-button prompt (Deny is the
  default), a Trojan Source warning for direction and zero-width characters (beyond the
  brief), and the Activity details.
- **10D**: `run_python`, the session approval cache (SHA-256 over source, packages and
  Python version; at most 256 per session), saved Python scripts, the store's schema
  version 2 only when it holds Python, the run-file import. It fixed `WriteGate` and
  `PendingWriteApprovals` treating `AllowForSession` as Deny. End-to-end (opt-in): a
  script reading a simulated Modbus TCP device on loopback into the workspace in 0.93 s.
- Integration: packages with a Python script are written as format version 2 (others
  stay 1); `ScriptTemplate` carries the language for the preview; STA test threads shut
  their dispatcher down in `RunOnSta`.
- Known limits: the time cap counts time spent waiting for approvals inside the script;
  an open session's tool list does not change when Python is turned on or off (it gets
  `USAGE` instead); the spike's `uv python install` without `--no-bin --no-registry` left
  a shim and a registry key on the development machine, removed by hand.

## 7i. Wave 11: gaps from Waves 9-10, YAML OpenAPI, API templates, Excel export (done)

Asked by the user on 2026-12-14: close the gaps left by Waves 9 and 10, and add three
items from SPEC 12. Decisions (2026-12-14):

- **YAML OpenAPI** with YamlDotNet (MIT), with caps on size, depth and aliases.
- **Python's time cap** leaves out only the time spent waiting for the user's approval;
  database, API and workspace calls still count.
- **API templates in project packages** carry the default headers, with a choice in the
  export dialog to leave them out (on by default); secrets never travel.
- **Open sessions' tool lists** follow every change that affects them: Python on or off
  and its runtime state, API sources, and remote clients' policies.

### API sources (SPEC 8.4)

- **Test with a typed secret.** The APIs page's Test uses the secret typed in the editor
  when there is one, without saving it; otherwise the saved one. `ApiCallOptions` gains a
  secret override that only the app sets (tools never do), and the client treats it like
  a stored secret (redaction included).
- **Every check before the prompt.** `IApiClient.Check(source, request)` runs every check
  `SendAsync` would run before sending (method, URL, path rules, headers and their values,
  body size and form) and throws the same `USAGE`. `api_request`, GraphQL mutations and
  scripts' API writes call it before asking the user, so the user is never asked about a
  request the client would refuse.
- **A hint in `db_*` tools.** When a `db_*` tool or `workspace_load`'s database form gets
  the name of an API source the session may see, the `UNKNOWN_PROFILE` message says it
  is an API and names `api_get`/`list_apis`. Names the session may not see get the usual
  message.
- **YAML OpenAPI documents.** `api_describe` reads OpenAPI in YAML as well as JSON (by
  content type, the URL's extension or sniffing). YamlDotNet parses it into the same
  JSON model under caps: the 5 MiB document limit, nesting depth 64, at most 100 aliases
  and 100,000 nodes after aliases are expanded (no "billion laughs"), YAML 1.2 core schema
  (so `yes`/`no`/`on` stay strings), no custom tags. A document over a cap fails with
  `API_ERROR` saying which.

### API templates in project packages (SPEC 9.6)

- Export (Sharing page): API sources can be ticked like scripts and profiles. A template
  holds the name, description, kind, base URL, authentication kind and its non-secret
  fields (header or parameter name, user name or client id, token URL, scope, audience),
  allowed and read POST paths, allowed request headers, OpenAPI URL, limits and rate, and
  the default headers unless "Include default headers" is unticked. Never the secret,
  the write mode or the enabled state.
- Import: templates are untrusted and checked with the API store's rules (`apis.json`,
  caps like the other entries). They arrive **disabled for agents, write mode never,
  without a secret**; the preview shows base URLs and headers, and name conflicts (with
  APIs or profiles) need new names. An app from before Wave 11 ignores `apis.json`
  (unknown entries are ignored), so the format version does not change for it.

### Excel export (SPEC 9.2)

- `workspace_export` writes `.xlsx` (one sheet, `sheet` names it, default `Sheet1`),
  streaming with the Open XML SDK's writer: a bold header row, BIGINT/DOUBLE/DECIMAL as
  numbers (DECIMAL beyond Excel's 15 digits as text, so nothing is rounded), BOOLEAN as
  booleans, DATE/TIMESTAMP as dates with a date format, everything else as text (inline
  strings; nested values as JSON text). Text is never written as a formula, so a value
  starting with `=` stays text. Caps: Excel's 1,048,575 data rows and 16,384 columns
  (over them `LIMIT_EXCEEDED`, nothing written), cells cut at 32,767 characters with a
  note in the result.

### Python (SPEC 9.3)

- **Approval waits do not count.** `IScriptHost` reports the time spent waiting for the
  user (`ApprovalWait`, including a wait in progress); the runtime's time cap is
  wall-clock time minus that. Database, API and workspace calls still count. An absolute
  ceiling (the cap plus 10 minutes) still ends a run that keeps asking.
- **Pins and updates.** When the pinned uv or CPython version differs from what is
  installed, the status says "update needed"; Install (or the first run) installs the new
  pins and removes the old uv and CPython (the package cache stays). `docs/python-runtime.md`
  explains how to move the pins: a script `build/update-uv-pin.ps1` fetches a uv release's
  zip and `.sha256`, checks the hash and the Authenticode signer, and prints the values to
  put in `PythonPins`; then the opt-in real tests (`LOCALMCP_PYTHON_TESTS=1`) and a
  release note.

### Open sessions' tool lists (SPEC 4.1, 5, 7.4)

- Every session's tool collection is recomputed when an input of tool visibility changes:
  Python settings and runtime state, the API source store, the client policy store (and
  remote access settings). The MCP SDK then sends `notifications/tools/list_changed` to
  that session. Removing a tool mid-session never interrupts a call already running.
  The server instructions are sent once, at `initialize`, and do not change; the tool
  descriptions carry what an agent needs.

### Flaky test

- `HttpTransportTests` failed once under parallel load with "connection refused" on a
  loopback port. The likely cause is `HttpTestServer.FreePort()`: it finds a free port,
  closes it, and the server binds it later, so another test can take it in between. The
  package confirms it (a stress loop), then fixes it (bind to port 0 and read the bound
  port, or retry on `AddressInUse`), and checks other tests for the same pattern.

### Work packages

**Step 11-0 (done, coordinator).** `ApiCallOptions.SecretOverride`; `IApiClient.Check`
for REST and GraphQL requests (defaults that accept, which the client overrides);
`IScriptHost.ApprovalWait` (default zero); `ApiTemplate`, `PackageApiPreview`,
`PackageExportRequest.Apis`/`IncludeApiHeaders`, `PackagePreview.Apis`,
`PackageImportRequest.Apis`, `PackageImportResult.Apis` and `ProjectPackageFormat.ApisEntry`
(`apis.json`); `FileFormat.Xlsx` documented for export; `PythonRuntimeState.UpdateNeeded`;
YamlDotNet 18.1.1 in central package management and the Core project; `FakeApiClient.Check`
with `OnCheck` and `Checked`.

All in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 11A | API client | `Core/Apis/` (Check, the secret override, YAML OpenAPI), tests under `Core.Tests/Apis/` |
| 11B | Server | `Server/Tools/Apis/` (Check before the prompt), the `db_*` tools' and `workspace_load`'s hint, `Server/Sessions/` and `Server/Policy/` (tool list changes), `Server/Tools/Scripting/SessionScriptHost` and `Server/Approval/` (measuring approval waits), tests under `Server.Tests/` for these |
| 11C | Python runtime | `Scripting/Python/` (time cap without approval waits, pin changes), `Core/Python/` (pins), `docs/python-runtime.md`, `build/update-uv-pin.ps1`, tests under `Scripting.Tests/Python/`, `Core.Tests/Python/` |
| 11D | Packages and APIs page | `Core/Packages/` (API templates), `App/Features/Sharing/`, `App/Features/Apis/` (Test with a typed secret), tests under the matching folders |
| 11E | Excel export | `Core/Workspace/` (export), `Server/Tools/Workspace/WorkspaceExportTool.cs` and its arguments, tests under `Core.Tests/Workspace/`, `Server.Tests/Tools/Workspace/` |
| 11F | Flaky test | `tests/LocalMcp.Server.Tests/Transport/` and any shared test helper with the same port pattern (report it) |

Done when: 11A, every check `SendAsync` makes is in `Check`, the override is used and
redacted, YAML documents (JSON-equivalent results, every cap, YAML 1.2 scalars);
11B, writes refused before the prompt, the hint only for visible names, an open session
gets `tools/list_changed` and the new list on each change (Python, APIs, policy), approval
waits measured; 11C, a run that waits for an approval longer than its cap finishes, the
absolute ceiling, pin changes detected and installed (with a fake downloader), the script
run once for real; 11D, export with and without headers, import refusals, the Test button
with a typed secret; 11E, types, caps, formula-looking text, a large export streamed;
11F, the cause shown and the fix holding over many runs. Integration 11: merge, SPEC 4.1,
5, 8.4, 9.2, 9.3, 9.6 and 12, glossary, release.

### Outcome

All six packages were merged; SPEC 5, 7.4, 8.4, 9.2, 9.3, 9.6 and 12 describe the result.

- **11A**: `Check` and sending share `PrepareRest`/`PrepareGraphQl`, so they cannot
  drift; a JSON body nested more than 64 levels is now `USAGE` (it was `INTERNAL`). The
  secret override never reads the store and caches no token or description. YAML through
  YamlDotNet's parser events; the 100,000-node cap applies to nodes added by aliases (a
  5 MiB document may legitimately have more of its own), plus a 5 MiB cap on text added
  by aliases; a fuzz test found an `InvalidOperationException` in YamlDotNet, now
  reported as invalid YAML.
- **11B**: SDK 2.4.1 sends `tools/list_changed` when a session's `ToolCollection` changes
  in place; `SessionToolLists` recomputes every open session after a 250 ms debounce.
  Remote sessions get the API tools only when an allowed API exists and is enabled. The
  `workspace_load` hint for API names is now `UNKNOWN_PROFILE` (was `USAGE`).
- **11C**: the time cap re-checks the approval wait; the pins include the full CPython
  version (3.14.10) and the zip size; updates install beside the old version first.
  `build/update-uv-pin.ps1` showed uv 0.13.15 with CPython 3.14.11 as the newest; the
  pins were not moved.
- **11D**: API templates in `apis.json`; import also checks profile names against API
  sources (a Wave 9 gap: a package could create a profile with an API's name).
- **11E**: the Open XML SDK's package classes buffered 177 MB for 200,000 rows, so the
  zip is written with `ZipArchive` and the sheet with `OpenXmlWriter`. The import now
  decodes Excel's `_xHHHH_` escapes so exported text comes back unchanged. The contract
  lacked export options; a step 11-0 addendum added `ExportOptions` and the result fields.
- **11F**: the cause was the free-port race (5 of 180 stress runs failed before, 0 of 480
  after): listeners now retry another port when theirs was taken. The stress runs also
  found a product bug: a client metadata fetch whose TLS connect timed out threw instead of
  reporting a timeout; fixed.
- Integration: the Scripts page and `run_python` handle "update needed"; the Cookie
  header check before the prompt restored; `FakeApiClient` gained the GraphQL check.

## 7j. Wave 12: portable projects (built, not released)

Asked by the user on 2026-12-22: the app must also run without installing, from a folder
that holds the program and its project, and that folder must be shareable as a zip. Today
`LocalMcp-win-Portable.zip` only skips the installer: its data is still in `%AppData%`
and `%LocalAppData%`, and secrets, tokens and paths are tied to one Windows account.

What it is for (all four, the user's answer): handing a ready project to someone else,
the user's own use on several computers, computers where nothing may be installed, and
several separate projects on one computer.

Decisions (2026-12-22):

- **Everything travels except secrets.** Profiles, API sources, scripts, saved
  workspaces, the project's files and the Python runtime are in the folder. Passwords
  and API keys are in the folder too, but protected with DPAPI as now, so they open only
  for the Windows account and computer where they were typed. On another computer the
  app asks for them again. A shared copy never contains them.
- **The sender chooses the starting state** of a shared copy: ready to use, or everything
  waiting for review. The receiver always sees a summary first and may choose review.
- **One copy runs at a time** per Windows user, installed or portable.
- **Clients reach whichever copy is running.** The bridge does not care which folder it
  was started from, so switching projects needs no change in a client's settings.
- **No update check in a portable copy.** It never contacts GitHub; it is updated by hand.
- **A project folder for files.** SQLite databases and files for agents can live inside
  the folder and are named by relative paths, so they survive a move.

### Layout

```
<root>\
  local-mcp.exe           Velopack's stub; starts current\LocalMcp.exe through Update.exe
  Update.exe              Velopack's updater; the stub does not start without it
  .portable               Velopack's marker (empty)
  current\                the program (replace it by hand to update)
  project\                its existence (project.json) turns portable mode on
    project.json          format version, project id, name, the app version that last opened it
    project.lock          held open while the app runs
    settings\             profiles, API sources, scripts, shared folders, workspace and Python settings
    workspaces-saved\     saved workspaces
    workspaces\           session workspaces (temporary, cleaned at start)
    files\                the project's own files
    python\               uv, CPython and uv's cache
    activity.db, logs\    the activity log and the app's own log
    machine\<id>\         bound to one Windows account on one computer
```

- **Portable mode** is on when `..\project\project.json` exists next to the program's
  folder. Nothing else changes for an installed copy: `AppPaths.ForCurrentUser()` and every
  file's place stay as they are, with no migration.
- **`machine\<id>\`** holds everything that must not travel or would not work elsewhere:
  secrets, local HTTP tokens and the HTTP switch and port, remote access settings, tunnel
  settings and secrets, OAuth clients and grants, client policies and lockout settings.
  `<id>` is a hash of the user's SID and the computer's name. On another computer the
  folder is simply not there, so remote access is off and no token works; back on the
  first computer everything is as it was. `AppPaths.MachineDirectory` names it; for an
  installed copy it is the settings folder, as today.
- **The folder must be writable.** A read-only folder, a start from inside a zip (Explorer
  unpacks to a temp folder) or a folder under Program Files gets a clear message and the
  app exits.
- **`project.lock`** is held open for the life of the process and names the computer and
  user. A second computer opening the same folder on a network share is refused with
  that name. (The per-user mutex only covers one computer.)
- **Versions.** `project.json` has a format version; a newer format is refused. A project
  last opened by a newer app version gets a warning before it opens.

### Behaviour in portable mode

- The window title, the tray tooltip and the About page show the project's name (the
  folder's name until the user changes it) and say that the copy is portable.
- A second launch from another copy does not silently bring the first one forward: it
  says which project is running, and from which folder.
- The bridge is unchanged: it connects to the running copy and starts its own copy only
  when none is running. The Clients page notices when a client's configuration points at
  a bridge in another folder, or one that no longer exists, and offers to write it again.
- "Start with Windows" is not offered (the folder may move, and it would leave a registry
  entry behind).
- No update check and no download. `Update.exe` is in the folder, so Velopack would say
  the copy can update: the app turns the check off itself when `project\` exists. The
  About page says so and explains the update by hand: unpack the newer portable zip and
  move `project\` into it.
- The app writes nothing outside its folder, with two exceptions: a client's
  configuration file when the user clicks to write it, and Velopack's own log
  (`%LocalAppData%\velopack\velopack_LocalMcp.log`, a few lines per start through the
  stub). Starting `current\LocalMcp.exe` directly leaves no log. Checked by hand with
  Process Monitor at integration.

### Project files

- `project\files\` can be shared like any folder (read-only or read-write) and is stored
  as a relative path. It is the one exception to "local-mcp's own folders cannot be
  shared"; `project\` itself and its other subfolders stay refused. Path resolution
  (SPEC 8.3) is unchanged and starts from the resolved root.
- A SQLite profile may name a database under `project\files\` by a relative path. Anything
  that leaves `files\` is refused with `USAGE`. Absolute paths work as before, on the
  computer they belong to.

### Python

- uv, CPython and uv's cache are under `project\python\` and work after a move (checked,
  below). uv makes a script's environment under a name that depends on the script's
  path, so a moved folder simply gets new ones; the runtime already removes each
  environment after its run, and clears `cache\environments-v2` when it sees a new root.
- uv leaves a junction `cpython\cpython-3.14-windows-x86_64-none` whose target is the
  absolute path of the patch version's folder. After a move it points nowhere, and tools
  that copy or zip the folder then fail on it. Runs do not use it. The runtime removes it
  after every install and update, in both modes, and the copy export never follows links.
- When the root or the machine id changes, the runtime deletes the cached script
  environments and checks `uv.exe`'s signer again before anything runs (the pinned hash
  is the downloaded zip's, so it cannot be compared with the file in place).

### First use on a computer

When a project has no `machine\<id>\` for this account, the app shows a dialog before any
agent can connect. It cannot tell the user's own folder on a second computer from a
folder someone else sent, so it always asks.

- It shows the project's name, counts (profiles, APIs, JavaScript and Python scripts,
  saved workspaces, shared folders), and in a warning whatever acts without asking: write
  modes set to allow, scripts marked to run or write without asking, and Python being on.
- **Use as is** keeps the project's state. **Review first** does what a `.lmcp` import
  does (SPEC 9.6): profiles and APIs disabled with write mode Never, scripts disabled and
  marked for review, pre-approvals cleared, Python off, saved workspaces of unknown origin.
- Either way: shared folders with absolute paths are removed and listed (a shared folder
  has no off state), SQLite profiles with absolute paths are disabled and listed, and the dialog says how many
  profiles and APIs need their password or key typed again.
- Closing the dialog exits the app; nothing is changed.

### Sharing a copy

The Sharing page gets "Create a portable copy", in an installed copy and in a portable
one. It writes a zip with the program (copied from the running copy's own `current\` and
its stub, so the Authenticode signatures stay valid) and a new `project\`.

- The user ticks what goes in, as in the `.lmcp` export: profiles (user names only if
  ticked), APIs (default headers unless unticked), scripts, saved workspaces, shared
  folders, the Python runtime and, separately, the packages uv has downloaded. The dialog
  shows the size before writing.
- A ticked shared folder is copied to `files\<name>\` and shared under the same name and
  access. A SQLite profile whose database is inside a copied folder gets the relative
  path. Any other shared folder is left out.
- **Starting state:** "Ready to use" writes the project as it is; "Needs review" writes it
  as a `.lmcp` import would leave it.
- Never in a copy: `machine\` (secrets, tokens, grants, tunnel and remote settings,
  policies), the activity log, session workspaces, `project.lock`. A test builds a copy
  from a project with known secrets and searches the zip for them. Links and junctions
  are never followed or written.
- The dialog says that the data leaves the computer with the file, and that the copy
  holds the program itself: someone who does not trust the sender should take local-mcp
  from GitHub and ask for a `.lmcp` package instead. The first-use dialog protects against
  a project's settings, not against a changed program.
- Moving the user's own project to another computer needs none of this: copy or zip the
  whole folder. Its `machine\` folders go along but open only where they were made.

### Release

- `build/pack.ps1` adds `project\project.json` (`{"format":1}`) to `LocalMcp-win-Portable.zip`
  after `vpk pack` (`ZipFile` in update mode), so a copy unpacked from a new zip is
  portable from its first start. The update feed does not name the zip, and
  `build/verify-signatures.ps1` reads its entries by name, so neither changes.
- Portable copies from v0.9.0 and before have no `project\`. They keep their data in
  `%AppData%` and keep updating themselves as before. To move to a portable project, such
  a copy (like an installed one) uses "Create a portable copy"; secrets are typed again.
- `docs/portable.md`: what travels and what does not, updating by hand, sharing, and the
  limits below. README and `docs/release.md` updated.

### Known limits (accepted)

- SmartScreen warns about a downloaded zip's program, as for the installer. A computer
  that blocks unsigned or self-signed programs (AppLocker, WDAC) blocks a portable copy
  too.
- A folder inside OneDrive, Dropbox or another sync tool may be changed by the tool while
  DuckDB has files open. `docs/portable.md` says to pause syncing or keep the folder
  elsewhere.
- A USB stick is slow for session workspaces and uv's cache. On FAT32 and exFAT uv cannot
  hard-link from its cache and copies the files (not tried).
- Velopack's log outside the folder, as described above.
- Two copies cannot run at once for one Windows user.

### Work packages

The user's decision (2026-12-22): the whole wave is one branch, `wave-12-portable`, and
one pull request, with each work package as one commit. Agents still work in their own
worktrees on `wp/12x-...` branches made from the step 12-0 commit; the coordinator puts
each on the wave branch as a single commit (`git merge --squash`).

**Step 12-0 (done, coordinator).** `AppPaths`: `ForPortable(root, machineId)`, `Resolve()`
(portable when `project\project.json` is next to the program's folder), `IsPortable`,
`PortableRoot`, `ProjectDirectory`, `ProjectFilesDirectory`, `ProjectFilePath` and
`MachineDirectory` (the settings folder in an installed copy). `MachineIdentity` (a hash
of the SID and the computer's name). `ProjectPaths` (paths relative to the project folder,
Windows' name rules on every system). `Contracts/Portable.cs`: `PortableLayout`,
`ProjectInfo`, `IProjectStore`, `FirstUseSummary`, `IFirstUse`, `PortableCopyRequest`,
`PortableCopyEstimate`, `PortableCopyResult`, `IPortableCopyExporter`. `ProjectStore`
(`project.json`, completed on first read, unknown properties kept, a newer format refused)
is implemented and registered in `RuntimeModule`, which now resolves `AppPaths` with
`Resolve()`. `App/Composition/IStartupStep`: steps that run before the host starts.
Fakes in `tests/LocalMcp.Testing/Wave12Fakes.cs`.

### Checked before the start (2026-12-22)

On an unsigned test package built with `build/pack.ps1` (vpk 1.2.161) and uv 0.13.14 with
CPython 3.14.10, in a scratch folder:

- **The portable zip** holds `.portable` (empty), `local-mcp.exe` (the stub), `Update.exe`
  and `current\`. The stub runs `Update.exe start`: without `Update.exe` it exits with
  code 1 and starts nothing. `Update.exe` writes its log under `%LocalAppData%\velopack`
  even with `.portable`, and creates nothing else.
- **Adding `project/project.json`** with `ZipFile` in update mode took 0.1 s on the 99 MB
  zip. Every other entry kept its CRC and compressed size, and the zip tests clean.
  `releases.win.json` lists only the `.nupkg`.
- **uv after a move.** A script with `six` and `markupsafe` (a compiled module) ran after
  the folder was renamed (a path with a space), through another drive letter (`subst`),
  and from a zipped and unpacked copy, each time offline with `UV_OFFLINE=1` and
  `UV_PYTHON_DOWNLOADS=never`. Only the junction described under Python broke. uv and
  CPython are about 100 MB on disk and 39 MB zipped.
- **Not tried:** a FAT32 or exFAT stick, another Windows account, a second computer. They
  are in Integration 12's hand checks.

All in parallel:

| WP | Name | Owned paths |
| --- | --- | --- |
| 12A | Start-up and shell | `App/Program.cs` and composition (portable detection, the writable check, `project.lock`, versions), `App/App.xaml.cs` (running the start-up steps), `App/Shell/` (title, tray, the second-launch message, no "Start with Windows"), tests under the matching folders |
| 12B | Machine-bound stores | `Core/Clients/`, `Core/Clients/OAuth/`, `Core/Policy/`, `Core/Tunnels/`, the secret store in `Core/Profiles/`: move to `MachineDirectory`; tests that an installed copy's paths are unchanged and that another machine id sees none of it |
| 12C | Project files | `Core/Files/` (relative shared folder), `Core/Data/Sqlite/` (the path rule), `App/Features/Folders/`, the SQLite part of `App/Features/Profiles/`, tests |
| 12D | Python in a moved folder | `Scripting/Python/`, `Core/Python/`, tests under `Scripting.Tests/Python/` (the real move test opt-in, `LOCALMCP_PYTHON_TESTS=1`) |
| 12E | Portable copy export | `Core/Portable/Export/` (new), `App/Features/Sharing/`, tests |
| 12F | First use | `Core/Portable/FirstUse/` (new), `App/Features/Project/` (new: the dialog), tests |
| 12G | Clients and About pages | `App/Features/Clients/` (bridge path check), `App/Features/About/` (no update check, update by hand), tests |
| 12H | Release and docs | `build/pack.ps1`, `.github/workflows/release.yml`, `docs/portable.md`, `docs/release.md` |

Done when: 12A, the app in a folder with `project\` keeps every file inside it, refuses a
read-only folder and a second computer, and an installed copy behaves exactly as before;
12B, nothing machine-bound is read from or written to another place, with the installed
paths pinned by tests; 12C, the relative folder and SQLite path work after the root moves
and nothing escapes `files\`; 12D, a script with a package runs after a move, without
the network when the cache came along, and no junction is left after an install; 12E, a copy holds what was ticked and none of the
secrets, and unpacks to a copy that starts; 12F, both choices leave the described state
and closing changes nothing; 12G, a portable copy makes no request to GitHub and the
stale bridge path is found; 12H, the released zip starts portable and its signatures
verify. Integration 12: merge, SPEC 4.2, 8.1-8.3, 9.3, 9.6 and 10, README, glossary,
the hand checks (a clean computer without install rights, a move between two computers, a
network share opened twice, Process Monitor), release as v0.10.0.

### Outcome (2026-12-22)

Built on one branch, `wave-12-portable`, as the user asked: step 12-0, one commit per
package (12B, 12H, 12G, 12A, 12F, 12C, 12E, 12D, in the order they finished) and one
integration commit. The build has no warnings and the whole suite passes on Windows.
SPEC 4.4 (new) and 4.2, 8.1-8.3, 9.3, 9.6 and 10, README, `docs/portable.md` and the
glossary are updated.

What changed from the plan above:

- **"Make this copy portable" was dropped** at step 12-0. An installed copy or an old
  portable copy moves to a portable project with "Create a portable copy".
- **A copy in a temporary folder is refused** (Integration 12). The plan said a start
  from inside a zip is caught by the writable check; it is not when an archive program
  unpacks the whole zip to `%TEMP%`, where the folder is writable and is emptied later.
- **The program folder cannot be shared** in a portable copy (Integration 12): 12C found
  that `current\` could be shared read-write, which would let an agent change the program
  the next computer runs.
- **Python without a network** (Integration 12): 12D measured that the app's runs, which
  did not set `UV_OFFLINE`, fail without a network once uv's index pages are over ten
  minutes old, even with every package cached; the check before the start had used
  `UV_OFFLINE=1`. A run now gets `UV_OFFLINE=1` when Windows reports no network at all.
  A network that cannot reach PyPI is not covered (see below).
- **First use removes** shared folders outside `project\files`, since a shared folder has
  no off state; SQLite profiles outside it are disabled for agents.
- **The Profiles page has a file picker** for SQLite in both modes, and a
  project-relative SQLite path behind a link out of `project\files` is refused (12C).
- **A bridge on a network path** is reported as "another copy" without asking whether
  the file exists, so a server that is away cannot hang the Clients page (12G).

Verified by tests: installed paths of every machine-bound store are pinned; another
machine id sees none of them; the lock, the version question and the second-launch
decision; relative folders and SQLite paths after the root moves, and every escape from
`files\`; a copy holds what was ticked and nothing from the machine folder, and its
project is read by the receiving stores and the first-use service
(`PortableRoundTripTests`); both first-use choices; no call to the update client in a
portable copy; the zip step of `pack.ps1` on a real pack run (every other entry
byte-identical). The opt-in real Python test moved an install to a path with a space and
ran a script with a compiled package behind a dead proxy.

Not verified, and open:

- **Tried by hand on one computer (2026-12-22),** with an unsigned pack of the branch
  unpacked into a folder, the windows read through UI Automation: the first start (title
  and header with the project's name, `project.json` completed, `project.lock` held and
  removed at exit, the machine folder, nothing changed in `%AppData%` or
  `%LocalAppData%` apart from Velopack's log); the About, Folders, Sharing and Clients
  pages and the portable copy dialog; "Share the project's files" and an import from it
  through the copy's own bridge; a second launch from another folder (names the running
  project and its folder, writes nothing); a start from a temporary folder (refused,
  writes nothing); a copy of the folder without its machine folder (the first-use
  dialog, closing it changes nothing, "Review first" opens the project, and the relative
  shared folder still works).
- **Still to try by hand:** the Profiles page's SQLite picker, creating a copy through
  the save dialog, a network share opened from two computers, a clean computer without
  install rights, a move between two computers (with Python), another Windows account, a
  FAT32 or exFAT drive, a download through a browser (SmartScreen), and an installed
  copy updated to this version.
- **Python on a network without PyPI access** fails with cached packages once the index
  pages are stale. A probe before the run, or a retry with `UV_OFFLINE`, would cover it;
  a retry must first be sure that the script did not start.
- **The signer check after a move** runs once, synchronously, with Windows' revocation
  check; on a network that drops traffic it may block for some seconds.
- **An elevated and a normal instance** of two copies: the second launch probably gets the
  generic "already running" message instead of the project's name (not tried).
- **Staging space:** an export copies the saved workspaces into a staging folder first,
  so it needs their size free on the data drive.
- **The sender's folder path** is inside an exported Python runtime (`install.json`,
  `.pyc` files, uv's cache). `docs/portable.md` says so.
- No signed pack run and no run in PowerShell 7 were made for the new `pack.ps1` step;
  the release workflow does both.

## 8. Risks that can change the plan

- **MCP SDK over a named pipe.** Checked first, in WP 0. If it does not work, the
  transport design changes before any parallel work starts.
- **DuckDB lockdown.** Checked first in 2A. If external access cannot be limited to
  the shared folders, the app does the file I/O itself and 2A grows.
- **Contracts found wrong mid-wave.** Expected a few times. Handled by the rule in
  section 2; the cost is a rebase.
- **UI quality.** Agents can test view models but not how a window looks. 1I, 1J
  and 1K need the user's eye before Integration 1 is called done.
- **Docker.** 1C and 1D need it for integration tests. Without it on this machine
  those tests run only in CI.

## 9. What the user decides and when

| When | Decision |
| --- | --- |
| Before Wave 0 | Approve this plan and SPEC.md; commit both so worktrees can branch from them |
| After Wave 0 | Review the contracts; they are expensive to change later |
| During Wave 1 | Look at the UI packages' screenshots |
| After Integration 1 | Try the first usable version; confirm Wave 2 scope |
| Before Wave 3 | Product name and code-signing certificate |
