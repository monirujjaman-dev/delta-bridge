# DeltaBridge

A fast, lightweight SQL Server compare and sync tool for Windows. It compares schemas (tables, columns, keys, indexes, views, procedures, functions and triggers), writes sync scripts, compares and syncs table rows, and copies data between databases.

> **Status:** early MVP. Schema compare, sync scripts, data compare and sync, and data transfer work in the desktop app and the command line. The app keeps saved connections, projects and settings, and ships as an MSI (see [Roadmap](#roadmap)).

## Why it is fast

- **One round trip per database.** The whole schema is read with set-based queries against the `sys.*` catalog views, sent as one batch. Tools built on SMO make a request per object.
- **Both databases are read in parallel**, then compared in memory.
- **Cosmetic differences are ignored by design.** Definitions are tokenized with Microsoft's T-SQL parser (ScriptDom), so whitespace, comments, keyword case, `[brackets]` and `CREATE OR ALTER` never show up as changes. Text inside string literals is compared exactly.
- **Data compare sends hashes, not rows.** Each server hashes its own rows (SHA-256 of a canonical text form), grouped into chunks by key. Only chunks whose checksums differ are read row by row, so identical tables cost one aggregate query per side.
- **Data moves with streamed `SqlBulkCopy`**, several tables at once, biggest first, rows read in clustered-key order. Large tables load with their nonclustered indexes disabled and rebuilt afterwards. About 170,000 rows/s on a laptop against SQL Server in Docker.
- **No heavy dependencies.** No DacFx, no SMO, no Electron. The UI uses WPF's built-in Fluent theme.

## Safety

- Source is the desired state; target is what would change. Nothing is selected for sync by default.
- Every change carries a risk level: `None`, `Rebuild`, `MayFail` (for example NULL → NOT NULL) or `DataLoss` (dropped column, narrowed type, dropped table).
- Connections are tagged DEV, TEST or PROD. Production is marked in red everywhere.
- Sync scripts run in one transaction and roll back at the first error. Before deploying, pre-flight checks count the rows each risky change affects, every data-loss change must be acknowledged, and a PROD target needs its database name typed out (Settings › Safety can ask for it on TEST targets too, or on every target).
- Data transfer loads each table in its own transaction: a table that fails is rolled back and the others carry on. Foreign keys and checks are switched off for the load and switched back on `WITH CHECK`, so SQL Server trusts them again; one that the loaded rows break is switched on without the check and reported.
- Data sync changes the target in one transaction: deletes (off by default), updates and inserts, parent tables first. The differences can also be saved as a script of plain statements to review first.
- Saved passwords are encrypted with Windows DPAPI for the current user. "Remember password" off keeps a password only until the app closes.

## Connections and projects

- **Connection manager.** Click the source or target card on Home to open it. Saved connections are listed on the left with their environment tag and the result of their last test (green: connected, red: failed, grey: not tested). Authentication can be Windows, a SQL Server login or Microsoft Entra (interactive, with MFA). *Test connection* shows the server version, compatibility level and round-trip time, and fills the database list. *Save & use* saves the connection and puts it on the card.
- **Projects.** With *Save as project* ticked, a run is kept with its source, target and mode (schema compare, data compare or data transfer). Home lists the five most recent with their last result; *History* lists them all. *Open* loads a project and runs it again.
- **Settings.** The Settings page holds the starting values for each page: which object types a schema compare reads and what counts as a difference, the data compare mode, chunk size, ignored columns and sync actions, the transfer options, and how a new connection starts out (encryption, certificate trust, remember password, timeout). It also lists the keyboard shortcuts, opens the data folder, and can forget every remembered password or clear the project history. Changes are saved as they are made.
- **Where things are kept.** `%LOCALAPPDATA%\DeltaBridge`: `connections.json`, `projects.json` and `settings.json` (no passwords in any of them) and `credentials\` (DPAPI-encrypted passwords, one file per connection). Uninstalling leaves this folder alone.

## Install

Download `DeltaBridge-<version>-x64.msi` from the [releases](https://github.com/monirujjaman-dev/delta-bridge/releases) and run it. It installs for all users under `C:\Program Files\DeltaBridge`, adds DeltaBridge to the Start menu and puts the `deltabridge` command-line tool on the system `PATH`. Both are self-contained: no .NET runtime is needed. Installing a newer version replaces the old one. For an unattended install:

```bash
msiexec /i DeltaBridge-0.1.0-x64.msi /qn
```

To build the installer yourself (Windows, .NET 10 SDK):

```bash
pwsh ./installer/build.ps1 -Version 0.1.0
```

It publishes the app and the CLI for `win-x64` and packages them with [WiX](https://wixtoolset.org) 5 into `artifacts/installer`. CI builds the MSI on every push; pushing a tag such as `v0.2.0` publishes a GitHub release with it.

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

```bash
deltabridge transfer -s "Server=prod02;Database=SalesDB;Integrated Security=true" -t "Server=dev01;Database=SalesDB;Integrated Security=true" --confirm-database SalesDB --tables dbo.Customer,dbo.Orders
```

`transfer` copies rows into tables that already exist in the target (create them with `script --apply` first). Tables and columns are matched by name; computed and `rowversion` columns are skipped, identity values are kept.

| Option | Meaning |
|---|---|
| `--confirm-database` | Required: the target database's name, typed out |
| `--tables` | Tables to copy, comma-separated (`dbo.Orders` or `Orders`). Default: all. |
| `--append` | Keep existing target rows. Default: replace them (truncate first). |
| `--parallel` | Tables copied at the same time (default 4) |
| `--batch-size` | Rows per round trip (default 50000) |

Exit codes: `0` every table copied, `2` error or a failed table (that table was rolled back).

```bash
deltabridge data -s "Server=prod02;Database=SalesDB;Integrated Security=true" -t "Server=test01;Database=SalesDB_QA;Integrated Security=true" --ignore-columns ModifiedAt
```

`data` compares the rows of every table in both databases, matched by the target's primary key (or a unique index), and prints counts per table with example keys. Text compares exactly: `a` and `A` differ. Equal values still match when the column types differ, for example `DECIMAL(5,2)` 1.50 and `DECIMAL(9,4)` 1.5000.

| Option | Meaning |
|---|---|
| `--tables` | Tables to compare, comma-separated. Default: all. |
| `--exact` | Hash and compare every row. Default: chunk checksums first, then only differing chunks row by row. |
| `--chunk-size` | Rows per chunk in fast mode (default 10000) |
| `--ignore-columns` | Columns to leave out in every table, e.g. `ModifiedAt,RowVer` |
| `-o`, `--output` | Write a sync script of INSERT, UPDATE and DELETE statements |
| `--apply` | Sync the target now, in one transaction. Needs `--confirm-database`. |
| `--delete` | Also delete rows that are only in the target (off by default) |
| `--no-insert`, `--no-update` | Leave those differences alone |

Exit codes: `0` identical (or script written, or sync applied), `1` differences found, `2` error.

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
| `src/DeltaBridge.Core` | Engine: catalog reader, schema model, comparer, T-SQL normalizer, object scripter, sync script generator and deployer, data compare and sync, data transfer, connections and saved projects. No UI code. |
| `src/DeltaBridge.App` | WPF desktop app (MVVM with CommunityToolkit.Mvvm). |
| `src/DeltaBridge.Cli` | `deltabridge` command-line tool for scripts and CI. |
| `installer` | WiX MSI package and `build.ps1`. |
| `tests/DeltaBridge.Core.Tests` | Fast unit tests against in-memory models. |
| `tests/DeltaBridge.IntegrationTests` | End-to-end tests against a real SQL Server. |

More detail: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Roadmap

1. ✅ Project setup, catalog reader, schema model
2. ✅ Schema compare: tables, columns, keys, indexes, checks, views, procedures, functions, triggers (app and CLI)
3. ✅ Sync script generator: dependency ordering, table rebuilds, pre-flight checks, deploy with typed confirmation for PROD
4. ✅ Data transfer: streaming `SqlBulkCopy`, parallel tables, live progress (app and CLI)
5. ✅ Data compare and sync: chunk checksums by key, row diffs, bulk sync through a staging table, sync scripts (app and CLI)
6. ✅ Saved projects, connection manager, installer (MSI)
7. ✅ Settings: defaults for each page, typed confirmation scope, data and privacy
