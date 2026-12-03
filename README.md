# DeltaBridge

A fast, lightweight SQL Server compare and sync tool for Windows. It compares schemas (tables, columns, keys, indexes, views, procedures, functions and triggers), and will compare and move data between databases.

> **Status:** early MVP. Schema compare and sync scripts work in the desktop app and the command line. Data transfer and data compare are next (see [Roadmap](#roadmap)).

## Why it is fast

- **One round trip per database.** The whole schema is read with set-based queries against the `sys.*` catalog views, sent as one batch. Tools built on SMO make a request per object.
- **Both databases are read in parallel**, then compared in memory.
- **Cosmetic differences are ignored by design.** Definitions are tokenized with Microsoft's T-SQL parser (ScriptDom), so whitespace, comments, keyword case, `[brackets]` and `CREATE OR ALTER` never show up as changes. Text inside string literals is compared exactly.
- **No heavy dependencies.** No DacFx, no SMO, no Electron. The UI uses WPF's built-in Fluent theme.

## Safety

- Source is the desired state; target is what would change. Nothing is selected for sync by default.
- Every change carries a risk level: `None`, `Rebuild`, `MayFail` (for example NULL → NOT NULL) or `DataLoss` (dropped column, narrowed type, dropped table).
- Connections are tagged DEV, TEST or PROD. Production is marked in red everywhere.
- Sync scripts run in one transaction and roll back at the first error. Before deploying, pre-flight checks count the rows each risky change affects, every data-loss change must be acknowledged, and a PROD target needs its database name typed out.
- Saved passwords are encrypted with Windows DPAPI for the current user.

## Requirements

- Windows 10 or 11 to run the desktop app.
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build.
- SQL Server 2016 or later, Azure SQL Database or Azure SQL Managed Instance.

## Build and run

```bash
dotnet build DeltaBridge.slnx
```

```bash
dotnet run --project src/DeltaBridge.App
```

The core library, CLI and tests also build on Linux and macOS. The WPF app compiles there but runs only on Windows.

## Command line

```bash
deltabridge compare --source "Server=dev01;Database=SalesDB;Integrated Security=true" --target "Server=prod02;Database=SalesDB;Integrated Security=true"
```

| Option | Meaning |
|---|---|
| `-s`, `--source` | Connection string of the desired state |
| `-t`, `--target` | Connection string of the database that would change |
| `--types` | `tables`, `views`, `procedures`, `functions`, `triggers` or `all` (default). Comma-separated. |
| `--json` | Machine-readable output |
| `--show-equal` | Also list identical objects |

Exit codes: `0` identical, `1` differences found, `2` could not compare. Use exit code 1 to fail a pipeline on schema drift.

```bash
deltabridge script -s "Server=dev01;Database=SalesDB;Integrated Security=true" -t "Server=prod02;Database=SalesDB;Integrated Security=true" --preflight -o SalesDB_sync.sql
```

`script` writes a sync script for every difference (to standard output without `-o`) and lists pre-flight warnings on standard error.

| Option | Meaning |
|---|---|
| `-o`, `--output` | Write the script to a file |
| `--no-drops` | Leave objects that exist only in the target alone |
| `--preflight` | Count the rows each risky change affects (read-only) |
| `--apply` | Run the script against the target in one transaction |
| `--confirm-database` | Required with `--apply`: the target database's name, typed out |

Exit codes: `0` script written (or deployed), `2` error, blockers in the script, or a failed deploy (rolled back).

## Tests

```bash
dotnet test --project tests/DeltaBridge.Core.Tests
```

Integration tests start SQL Server 2022 in Docker (Testcontainers). Without Docker they are skipped; set `DELTABRIDGE_REQUIRE_DOCKER=1` to make that a failure, as CI does.

```bash
dotnet test --project tests/DeltaBridge.IntegrationTests
```

## Project layout

| Project | Purpose |
|---|---|
| `src/DeltaBridge.Core` | Engine: catalog reader, schema model, comparer, T-SQL normalizer, object scripter, sync script generator and deployer, connections. No UI code. |
| `src/DeltaBridge.App` | WPF desktop app (MVVM with CommunityToolkit.Mvvm). |
| `src/DeltaBridge.Cli` | `deltabridge` command-line tool for scripts and CI. |
| `tests/DeltaBridge.Core.Tests` | Fast unit tests against in-memory models. |
| `tests/DeltaBridge.IntegrationTests` | End-to-end tests against a real SQL Server. |

More detail: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Roadmap

1. ✅ Project setup, catalog reader, schema model
2. ✅ Schema compare: tables, columns, keys, indexes, checks, views, procedures, functions, triggers (app and CLI)
3. ✅ Sync script generator: dependency ordering, table rebuilds, pre-flight checks, deploy with typed confirmation for PROD
4. Data transfer: streaming `SqlBulkCopy`, parallel tables, live progress
5. Data compare and sync: chunked checksums by primary key, `MERGE` from staging tables
6. Saved projects, connection manager, installer
