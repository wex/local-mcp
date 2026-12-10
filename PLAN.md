# local-mcp implementation plan

This plan turns [SPEC.md](SPEC.md) into work packages that several agents can
build at the same time. Section numbers such as "SPEC 7.2" refer to that file.

Status: all waves done and merged to main. Releases are unsigned until a certificate
is added; the "later" items of SPEC 12 are not planned yet.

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
- **Open for later:** a failed script loses its `console.log` output (needs a
  contract change so the error can carry it); workspace settings have no page in
  the app yet.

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
