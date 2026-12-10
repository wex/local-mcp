# local-mcp

Windows desktop app (C#, .NET 10, WPF) hosting a local MCP server. Design: `SPEC.md`.
Work plan, work packages and the rules for parallel agents: `PLAN.md`.

## If you are working on a work package

Read `PLAN.md` section 2 first and follow it. In short:

- Work on branch `wp/<id>-<short-name>` in your own worktree.
- Edit only your package's owned paths (PLAN.md tables). The shared files listed in
  PLAN.md section 2 are off limits: if a contract in `src/LocalMcp.Core/Contracts/` is
  wrong or a package is missing, stop and report it instead of working around it.
- Do not merge your own branch.

## Conventions

- Register services with an `IServiceModule` class in your owned folder (use `TryAdd`).
- MCP tools are `[McpServerToolType]` classes in `src/LocalMcp.Server/Tools/`.
- App pages are `IFeatureModule` classes in `src/LocalMcp.App/Features/<Feature>/`.
- Use `TimeProvider` for time and `AppPaths` for file locations; never hard-code
  `%AppData%` paths.
- Throw `LocalMcpException` with an `ErrorCode` across component boundaries. Its
  message reaches the agent and the activity log: never put a password or a full
  connection string in it.
- Shared test fakes live in `tests/LocalMcp.Testing/`.
- Warnings are errors, including the .NET analysers.
- Commit messages, tag annotations and release notes are in English (older history is
  in Finnish; do not rewrite it).

## Commands

```
dotnet build LocalMcp.slnx
dotnet test --solution LocalMcp.slnx
dotnet test --project tests/LocalMcp.Core.Tests
```

`dotnet test` runs on Microsoft.Testing.Platform (set in `global.json`), so use
`--project` / `--solution` rather than a bare path.
