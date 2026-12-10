# local-mcp

local-mcp is a Windows desktop application that hosts a local MCP server. It gives AI
agents (Claude Code, Claude Desktop and others) guarded access to SQL databases, a
local analysis workspace for large data, and sandboxed JavaScript.

The user manages data sources, credentials and permissions in the desktop app and
sees what agents do. Agents see only MCP tools.

The full design is in [SPEC.md](SPEC.md). Status: draft, nothing is implemented yet.

## Overview

- **Databases:** PostgreSQL, MySQL/MariaDB and SQLite. Read-only by default,
  enforced by the database. Writes need a profile setting and, by default, the
  user's approval in the app.
- **Workspace:** an embedded DuckDB database. Large results are loaded there
  instead of into the model's context and analysed with SQL.
- **Scripting:** sandboxed JavaScript (Jint) for reshaping small results.
- **Technology:** C#, .NET 10, WPF. Windows only.

## Install

Download `LocalMcp-win-Setup.exe` from the latest
[GitHub release](https://github.com/wex/local-mcp/releases/latest) and run it. It installs
for the current user (no administrator rights, no .NET install needed) into
`%LocalAppData%\LocalMcp` (the app's own data stays in `%LocalAppData%\local-mcp`, which
uninstalling does not remove) and adds Start menu and desktop shortcuts. Releases are signed
with a self-signed certificate, which Windows does not trust by default, so SmartScreen
may warn: choose "More info", then "Run anyway". How to check the signature or trust the
certificate: [docs/release.md](docs/release.md#trusting-the-certificate).

The app checks for updates at start-up and once a day and downloads them in the
background; it installs one only when you click "Restart to update" on the About page.
Uninstall from Windows Settings, Apps. How releases are made: [docs/release.md](docs/release.md).
