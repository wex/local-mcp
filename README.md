# local-mcp

local-mcp is a Windows desktop app that runs a local [MCP](https://modelcontextprotocol.io)
server. Through it, AI agents (Claude Code, Claude Desktop, GitHub Copilot, and cloud
clients such as Claude.ai and ChatGPT) get guarded access to your databases, HTTP and
GraphQL APIs, files and local scripts.

You do all the setup in the app: data sources, passwords, limits and permissions. You
also see everything agents do there and approve their writes. An agent sees only MCP
tools: it cannot add a data source, read a secret or raise a limit.

The UI is in English and Finnish. The full design is in [SPEC.md](SPEC.md).

## What it does

- **Databases:** PostgreSQL, MySQL/MariaDB and SQLite. Reads are read-only, and the
  database itself enforces that; local-mcp does not rely on parsing the SQL. Each
  profile has a write mode: never (the default), ask (you approve each statement) or
  allow. Values are always bound as parameters, and each call runs one statement.
- **APIs:** REST and GraphQL sources, with API key, bearer, Basic or OAuth 2 client
  credentials authentication. Agents pass paths relative to the base URL you set,
  never full URLs, and the app adds the credentials. Writes (POST, PUT, PATCH,
  DELETE, GraphQL mutations) follow a write mode, like a database profile. Agents can
  read the API's OpenAPI document (JSON or YAML) or GraphQL schema before calling it.
- **Workspace:** each session has its own embedded DuckDB database. Large query results
  and paged API reads are loaded into it, not into the model's context, and analysed
  there with SQL. Workspaces can be saved and opened again in a later session.
- **Files:** only folders you share, each read-only or read-write. Agents import CSV,
  Parquet, Excel (`.xlsx`), JSON and NDJSON into the workspace and export results in
  the same formats.
- **JavaScript:** `run_js` runs a sandboxed script (Jint) in its own worker process, with
  no file, network or process access. It reaches databases, APIs and the workspace only
  through the app, under the same rules as the tools.
- **Python (optional, off by default):** for what the sandbox cannot do, such as serial
  ports, USB, Bluetooth, Modbus, MQTT, Windows APIs or Python libraries. Python runs
  without a sandbox, as you, so you see every new script in full and approve it before
  it runs. Only local clients can run Python. The app downloads and verifies uv and a
  pinned CPython itself; you do not install anything.
- **Saved scripts:** save scripts you have reviewed under a name, and agents run them
  with arguments.
- **Project packages:** a `.lmcp` file can carry saved workspaces, scripts, database
  profiles and API templates to another computer. It never contains secrets.
  Everything it brings in arrives disabled for agents until you review it.
- **Activity log:** every tool call is listed with its SQL, script or request, the
  client, the duration and the outcome. Result data is not stored.
- **Pause:** a switch in the tray and the main window stops all agent access at once.

## How it works

```
MCP client ──stdio──> local-mcp-bridge.exe ──named pipe──> local-mcp (desktop app)
MCP client ──HTTP (127.0.0.1, token)──────────────────────>  ├─ MCP server and tools
Cloud client ──tunnel (ngrok / Cloudflare), OAuth──────────>  ├─ profiles, secrets, guardrails
                                                             ├─ DuckDB workspaces
                                                             ├─ script workers (JS, Python)
                                                             └─ UI: approvals, activity log
```

- **Local clients** start `local-mcp-bridge.exe`. The bridge only connects stdio to a
  named pipe that only your Windows account can open. If the app is not running, the
  bridge starts it in the tray.
- **Local HTTP** is for clients that cannot start a process. It is off by default and
  listens on loopback only. Each client gets its own token.
- **Cloud clients** reach the app through a tunnel (ngrok or a Cloudflare named tunnel)
  that the app can run for you. They sign in with OAuth or a remote token. Remote access
  is off by default. Each cloud client sees only the profiles, APIs and folders its
  policy allows, and the default is none. Cloud clients can never run Python.

## Install

Download `LocalMcp-win-Setup.exe` from the
[latest release](https://github.com/wex/local-mcp/releases/latest) and run it. To run
it without installing, see [Portable copy](#portable-copy).

- It installs for the current user, into `%LocalAppData%\LocalMcp`. It needs no
  administrator rights and no .NET install.
- It needs Windows 10 or 11, x64.
- Releases are signed with a self-signed certificate, so SmartScreen may warn: choose
  "More info", then "Run anyway". To check the signature or trust the certificate, see
  [docs/release.md](docs/release.md#trusting-the-certificate).
- The app checks for updates at start-up and once a day, and downloads them in the
  background. It installs an update only when you click "Restart to update" on the
  About page.
- Closing the window exits the app. Minimizing it sends it to the tray.

## Portable copy

`LocalMcp-win-Portable.zip` runs without an installer. Unpack the whole zip into a
folder of your own and start `local-mcp.exe` there. The folder then holds the program
and one project: its profiles, APIs, scripts, saved workspaces, activity log and files.
You can move the folder, keep it on a USB drive or zip it for someone else.

- Passwords and keys never travel. They stay with the Windows account and computer where
  you typed them, so on another computer you type them again.
- The first time a project is opened on a computer, the app shows what it contains and
  what in it acts without asking, before anything can connect. You choose "Use as is" or
  "Review first".
- Files in `project\files` travel with the project. Shared folders and SQLite databases
  there are stored with paths relative to the project.
- "Create a portable copy" on the Sharing page makes a zip with the program and the
  parts of your setup that you tick, for someone who has no local-mcp.
- A portable copy does not update itself. Unpack a newer zip and move the `project`
  folder into it.
- A received copy contains the sender's program. Open one only from someone you trust.

Details: [docs/portable.md](docs/portable.md).

## Getting started

1. **Add a data source.** Add a database on the Profiles page, or an API on the APIs
   page. Give it a description: agents read it to find out what the source contains.
   Test the connection. Use a read-only database account or API key where you can: the
   account's own rights are the real limit on what an agent can do.
2. **Connect a client** on the Clients page. For Claude Desktop and GitHub Copilot the
   app writes the configuration when you click. It merges the new entry into the file
   and keeps a backup. For Claude Code it shows a command to copy, like this:

   ```powershell
   claude mcp add --transport stdio --scope user local-mcp -- "$env:LOCALAPPDATA\LocalMcp\current\local-mcp-bridge.exe" --client claude-code
   ```

3. **Optional steps:**
   - Share folders on the Folders page.
   - Turn on Python on the Scripts page.
   - Set up cloud clients in the remote section of the Clients page.
4. **Ask your agent.** It starts with `list_profiles` or `list_apis` and works from
   there. Writes wait for your answer in an approval dialog. The Activity page shows
   every call.

## MCP tools

| Area | Tools |
| --- | --- |
| Databases | `list_profiles`, `db_query`, `db_exec`, `db_tables`, `db_describe`, `db_schema` |
| APIs | `list_apis`, `api_describe`, `api_get`, `api_request`, `graphql` |
| Workspace | `workspace_load`, `workspace_query`, `workspace_tables`, `workspace_import`, `workspace_export`, `workspace_save`, `workspace_open`, `list_saved_workspaces` |
| Files | `list_shared_folders`, `list_shared_files` |
| Scripts | `run_js`, `run_python`, `list_saved_scripts`, `run_saved_script` |

A session sees only the tools it may use. For example, `run_python` appears only when
Python is on and the client is local. Every tool and its limits are described in
[SPEC.md, section 5](SPEC.md#5-mcp-tools).

## Your data

- Settings, profiles and secrets are in `%AppData%\local-mcp`. Secrets are encrypted
  with Windows DPAPI for your account. They never appear in tool results, error
  messages or the activity log.
- The activity log, workspaces and the Python runtime are in `%LocalAppData%\local-mcp`.
  Each session's workspace is deleted when the session ends; saved workspaces stay.
- Uninstall from Windows Settings, Apps. The data folders are left in place.
- A portable copy keeps all of this in its own `project` folder instead.
- What an agent reads goes to the model's provider. For cloud clients, the app says
  so before you turn remote access on.

## Building from source

You need the .NET 10 SDK (see `global.json`) on Windows.

```powershell
dotnet build LocalMcp.slnx
```

```powershell
dotnet test --solution LocalMcp.slnx
```

The database integration tests use Testcontainers, so they need Docker; without it,
those tests are skipped. Warnings are errors, analysers included. CI runs on Windows
and Linux (`.github/workflows/ci.yml`). A `v*.*.*` tag builds, signs and publishes a
release; see [docs/release.md](docs/release.md).

## Documentation

- [SPEC.md](SPEC.md): the design. Covers tools, guardrails, the threat model,
  transports, the workspace, scripting and packages.
- [PLAN.md](PLAN.md): the work plan and the rules for parallel work packages.
- [docs/release.md](docs/release.md): releases, signing and updates.
- [docs/portable.md](docs/portable.md): portable copies.
- [docs/python-runtime.md](docs/python-runtime.md): the Python runtime and moving
  its pins.
- [docs/read-only-postgresql.md](docs/read-only-postgresql.md) and
  [docs/read-only-mysql.md](docs/read-only-mysql.md): what read-only mode blocks
  and what it does not.
- [docs/decisions/](docs/decisions/): decision records (cloud clients, tunnels).
- [docs/glossary-fi.md](docs/glossary-fi.md): Finnish UI terms.

## Status and known limits

- Windows x64 only. ARM64 builds, more databases (SQL Server, Oracle, ClickHouse) and
  per-client permissions for local clients are planned
  ([SPEC.md, section 12](SPEC.md#12-later)).
- Cloud clients (Claude.ai, ChatGPT) are built and tested against the protocol, but have
  not yet been checked end to end with real accounts. Microsoft 365 Copilot and Copilot
  Studio are untested.
- Microsoft Dev Tunnels is hidden in the UI while its licence question is open.
- Python packages come from PyPI only.
- Portable copies have been tested on one computer. Moving one between two computers,
  a network share, FAT32 or exFAT drives and computers where installing is not allowed
  have not been checked by hand yet.
