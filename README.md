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
