# Architecture

```
┌──────────── DeltaBridge.App (WPF) ────────────┐   ┌── DeltaBridge.Cli ──┐
│ Views ─ ViewModels (CommunityToolkit.Mvvm)    │   │ System.CommandLine  │
└───────────────────────┬───────────────────────┘   └──────────┬──────────┘
                        └───────────────┬──────────────────────┘
                     ┌──────────────────▼──────────────────┐
                     │          DeltaBridge.Core           │
                     │ Catalog  → reads sys.* in one batch │
                     │ Model    → immutable schema records │
                     │ Compare  → SchemaComparer, risks    │
                     │ Scripting→ CREATE / ALTER statements│
                     │ Sync     → script, pre-flight,deploy│
                     │ Transfer → plan, parallel bulk copy │
                     │ DataCompare → row hashes, data sync │
                     │ Connections → profiles, test, store │
                     │ Projects → saved runs, last result  │
                     └──────────────────┬──────────────────┘
                              Microsoft.Data.SqlClient
```

## Reading a schema

`SqlCatalogReader` builds one T-SQL batch from the queries in `CatalogQueries` and reads the result sets in order. Only the object types asked for are queried. Results are stitched into `Table` and `SqlModule` records by `object_id`.

Supported today: tables, columns (types, identity, computed, defaults, collation), primary keys, unique constraints, rowstore indexes (including included columns and filters), foreign keys, check constraints, views, stored procedures, scalar and table-valued functions, and DML triggers.

Not yet read: columnstore, XML and spatial indexes, partitioning, temporal tables, sequences, synonyms, user-defined table types, users, roles and permissions.

## Comparing

`SchemaComparer` is pure and synchronous, so it is easy to test. It matches objects by `schema.name` (case-insensitive unless `CaseSensitiveIdentifiers` is on) and produces one `ObjectDiff` per object with a list of `Change`s.

Rules that keep false positives down:

- Module text is normalized with the ScriptDom tokenizer (`SqlNormalizer`).
- System-generated names (`PK__Customer__A4AE…`, `DF__…`) are not compared. Primary keys are matched by role; system-named defaults and checks by expression.
- Column order is ignored by default.

Each `Change` has a `ChangeRisk`. The object's risk is the highest of its changes. Type-change risk is in `SchemaComparer.TypeChangeRisk`: widening (bigger length, larger integer type, more precision with the same scale or more) is safe; anything else is treated as possible data loss.

## UI

The app uses the built-in WPF Fluent theme (`ThemeMode="Dark"`) and colour tokens in `Themes/Tokens.xaml`. Diff status always has a glyph (≠ + − =) as well as a colour. Objects are compared once; the type and status filters work on the in-memory result through an `ICollectionView`, so toggling is instant.

## Connections and projects

`ConnectionStore` and `ProjectStore` (Core) keep `connections.json` and `projects.json` in a folder the app passes in (`%LOCALAPPDATA%\DeltaBridge`). Writes go to a temporary file that then replaces the old one; a file that does not parse is renamed `.broken` and the store starts empty, so nothing is lost silently. Neither file holds a password: `ConnectionProfile` has none, and the app's `DpapiCredentialStore` keeps each remembered password in `credentials\<id>.bin`, encrypted for the current Windows user. `ConnectionPasswords` adds passwords typed with "Remember password" off, kept in memory for the session.

A `SavedConnection` records the result of its last test and the server's product name. Editing where a connection points (server, database, authentication, login, encryption) forgets both.

A `ComparisonProject` holds a copy of its source and target profiles, so it still opens after a saved connection is deleted; `ProjectStore.UpdateConnection` keeps the copies in step when a connection is edited. Opening a project uses the saved connection with the same id when there is one.

In the app, Home owns the two `ConnectionInputViewModel`s every page reads. The connection manager (`ConnectionManagerWindow`, `ConnectionManagerViewModel`) is a dialog opened through `ConnectionDialog`. When Home starts a run with "Save as project" ticked, it saves the project and remembers it as the active one; the schema, data and transfer pages raise `RunFinished`, and the shell records the result against the active project if its kind, source and target still match.

`ConnectionTester.TestAsync` reads the version, edition, engine edition and compatibility level in one query. Azure SQL Database and Managed Instance (engine editions 5 and 8) report version 12 and are always treated as supported. `ListDatabasesAsync` lists the online databases the login can open, user databases first.

## Settings

`AppSettings` (app) is `settings.json`: the last source, target and mode on Home, plus one section per page (`SchemaDefaults`, `DataDefaults`, `TransferDefaults`, `ConnectionDefaults`) and `Confirm`, which says which targets need their name typed before a deploy, data sync or transfer (PROD, TEST and PROD, or every target; `NeedsConfirmation` answers it for a tag). Enums are written as names; a missing or unreadable file falls back to the defaults.

`SettingsViewModel` saves a section as soon as one of its values changes and raises `DefaultsChanged` with that section. The schema page reads its options when it runs, so the next compare (or Compare again) uses them. The data compare and transfer pages copy their starting values in when they are created and again on `DefaultsChanged`, unless a run is under way; a page's own choices otherwise stay as the user set them for that run. The connection manager reads `ConnectionDefaults` for a new connection only. Number fields are clamped when saved (chunk 100–1,000,000 rows, batch 100–1,000,000 rows, timeout 1–300 s).

Forget passwords deletes each saved connection's DPAPI file and the session cache, and clears the passwords held by Home's two slots, so the next run asks again. Clear history is `ProjectStore.Clear()`.

## Installer

`installer/Package.wxs` is a WiX 5 package. `build.ps1` publishes the app self-contained for `win-x64` (ReadyToRun) into `artifacts/publish/app` and the CLI as one compressed self-contained `deltabridge.exe` into `artifacts/publish/cli`, then builds the MSI. The CLI has its own `cli` folder because the app's `DeltaBridge.dll` and the CLI's `deltabridge.dll` would be the same file on Windows. The MSI installs per machine, adds a Start menu shortcut and puts the `cli` folder on the system `PATH`; `MajorUpgrade` replaces older versions. WiX is not moved past 5 because later majors come with a maintenance-fee EULA for commercial use.

## Sync scripts

`SyncScriptGenerator` turns the selected `ObjectDiff`s into a `SyncScript`: numbered steps, each a list of T-SQL batches, plus pre-flight `SyncWarning`s. It reads the whole comparison, equal objects included, because those show what else exists in the target, such as foreign keys in other tables that point at a table being changed. Each comparer `Change` carries the element it is about (`ElementType`, `SourceElement`, `TargetElement`), so the generator does not compare anything again.

Step order:

1. Create missing schemas.
2. Drop modules: dependents first, using `sys.sql_expression_dependencies` (`SqlModule.References`).
3. Drop foreign keys: those removed or changed, those on dropped or rebuilt tables, and those in any table that point at a dropped, rebuilt or re-keyed table.
4. Drop tables, then create tables (without foreign keys), then alter and rebuild tables.
5. Add foreign keys, once every table exists.
6. Create or alter modules, used objects first; functions, views, procedures, then triggers otherwise.

Tables change in place where SQL Server allows it:

- `ALTER COLUMN` fails while a check, index, computed column or foreign key uses the column. The generator finds those with `SqlText.Identifiers`, drops them, and adds them back unchanged afterwards. Defaults do not block `ALTER COLUMN`; a dropped column's default is dropped first.
- An in-place change is split into up to three batches: drops and alters, new columns, then defaults, keys, indexes and checks. SQL Server compiles a batch against the table as it was when the batch started, so a filtered index re-created in the same batch as an `ALTER COLUMN` would be checked against the old type.
- Identity changes, and column order when it is compared, need a rebuild: create `tmp_db_<name>` without constraints, copy the rows (`IDENTITY_INSERT` when needed; new columns get their default), drop the old table, `sp_rename`, then add keys, defaults, indexes and checks under their real names. Triggers on the table are created again; rebuilding is a blocker when triggers were not compared.

Changed modules are scripted with `ALTER` (`SqlText.ToAlter`), which keeps permissions and works on SQL Server 2016 RTM. A module whose type changes is dropped and created.

`WarningLevel` runs from `Info` through `Caution` (may fail, or locks a table) and `DataLoss` (the user must tick each one) to `Blocker` (the selection cannot work, for example a dropped table that an unselected table still references). `PreflightChecker` runs each warning's `CountQuery` against the target, read-only and `READ UNCOMMITTED`, to show how many rows a change affects.

`SyncScript.ToSql()` renders a file for SSMS or sqlcmd: session settings, a check that it runs against the database it was made for, one transaction, and after every batch a guard (`IF @@ERROR <> 0 … ROLLBACK; IF @@TRANCOUNT = 0 SET NOEXEC ON`) that stops at the first error. `SyncDeployer` runs the same steps batch by batch inside a `SqlTransaction` and rolls back on the first error, so it never has to split text on `GO`.

In the app, Generate sync script opens the review page: the script, the pre-flight checks with row counts, and Deploy. Deploy stays disabled until every data-loss warning is ticked, there are no blockers, and, for a target that `AppSettings.NeedsConfirmation` covers (PROD by default), the database name is typed out. After a deploy the databases are compared again.

Not handled yet: renames (a rename shows as drop + create), moving data between columns, rollback scripts, backups before deploy, and objects the catalog reader does not read.

## Data transfer

`TransferPlanner` is pure: it matches each source table to the target table of the same name and its columns by name, and says why a table cannot be copied (`TableTransfer.Problem`), for example a NOT NULL target column with no default and no source column. Computed and `rowversion` columns are skipped. Rows are read in the order of the target's clustered key when the source has all its columns, and `SqlBulkCopy.ColumnOrderHints` tells the server so, which avoids a sort.

SqlBulkCopy refuses text from a `SqlDataReader` when the source and target collations have different locales, or when a non-text value goes into a text column. `TransferPlanner.Expression` converts such columns on the source side (and, since SqlBulkCopy will not turn one SQL type into another, a column whose base type differs, such as money into decimal, to the target's type), to `(N)VARCHAR(MAX) COLLATE <target>`: never to the target's length, so a value that is too long still fails the table instead of being cut.

`DataTransferService.RunAsync`:

1. Reads the target schema and switches off what would make load order matter: enabled foreign keys and checks on copied tables are set to `NOCHECK`. When rows are replaced, foreign keys that point at a copied table are dropped instead, because SQL Server refuses to `TRUNCATE` a table that a key points at, even a disabled one; `DELETE` would work but is slow and fully logged.
2. Copies tables with `Parallel.ForEachAsync`, biggest first. Each table gets its own connection and transaction: `TRUNCATE` (when replacing), disable non-unique nonclustered indexes for large loads, stream the source reader into `SqlBulkCopy` (`EnableStreaming`, `KeepIdentity`, `KeepNulls`, `TableLock`), rebuild the indexes, commit. A failure rolls back that table only. Triggers do not fire.
3. In `finally`, even after a cancel, adds the dropped keys back and switches the others on `WITH CHECK`. If loaded rows break one, it is switched on `WITH NOCHECK` instead and logged: it guards new rows, but SQL Server marks it not trusted.

Progress comes through `IProgress<TableProgress>` (from `SqlRowsCopied`, every `ProgressEvery` rows) and `IProgress<TransferLogEntry>`. Row totals are estimates from `sys.partitions`, which is instant.

The Transfer page uses the Home page's source and target. Nothing is selected by default, and a PROD target (or any target Settings › Safety covers) needs its database name typed out. A 500 ms timer works out the totals, the rate over the last 5 seconds and the time remaining.

After a run, "Verify with data compare" opens the Data page and compares the copied tables.

Not yet: pause and resume, column mapping by hand, row filters, and creating missing target tables as part of a transfer.

## Data compare

`DataComparePlanner` is pure. For each table in both databases it picks the key (the target's primary key when the source has its columns, otherwise a unique index on NOT NULL columns without a filter) and the compared columns: those in both tables, except computed and `rowversion` columns, identity columns outside the key, geography, geometry and hierarchyid, and columns the user ignores. Tables without a usable key, or missing in the target, are listed with the reason.

`RowHash` writes the T-SQL that hashes rows identically on both servers. Each value becomes canonical text: style 3 for float (all 17 digits), 2 for money, 121 for dates, hex for binary, `~` for NULL, and text prefixed with its byte length so values cannot run together. Text compares exactly, whatever the collation. When a non-text column has different types on the two sides, the source value is converted to the target's type first (`TRY_CONVERT`; a value that does not convert never matches); text on either side means both are compared as text. The row text is `NVARCHAR(4000)` when every value is sure to fit, which is much faster than `NVARCHAR(MAX)`, and `MAX` otherwise.

`DataCompareService.CompareAsync` compares several tables at once. Per table:

1. **Fast mode:** rows are put into chunks by a `CHECKSUM` of the key text's bytes (about 10,000 rows a chunk). Each side returns, per chunk, the row count and the sum of the first 56 bits of every row's SHA-256. A sum, not XOR, so two changes cannot cancel out. Each row is hashed once: SQL Server computes an expression again wherever it is used, and `HASHBYTES` is most of the cost.
2. Chunks that differ are read row by row: key text, row hash and key values. The hash sits in a `CASE` on the chunk filter, so rows outside it are never hashed. When more than half the chunks differ, the whole table is read. **Exact mode** skips step 1 and reads every row.
3. The two sides are matched by key text: different hashes are *different*, unmatched keys are *only in source* or *only in target*.

`LoadRowsAsync` shows the values of up to a few hundred rows: the keys go into a `#keys` temp table with `SqlBulkCopy` (`KeyTable`), and the rows are read with a join, so any number of keys works without parameters or IN lists.

`DataSyncService.SyncAsync` applies the differences in one target transaction. Deletes go first, child tables before parents (from the target's foreign keys); then, parents first, each table's source rows to insert or update are streamed into a `#stage` table on the target with `SqlBulkCopy` and applied with one `UPDATE … JOIN` and one `INSERT … WHERE NOT EXISTS` (with `IDENTITY_INSERT` when needed). Triggers on the target fire as usual. `ScriptAsync` writes the same changes as literal statements (`SqlLiteral`) in a `SyncScript`, so the file has the same transaction, guards and database check as a schema sync script, and `SyncDeployer` can run it.

Measured on SQL Server 2022 in Docker with both databases on one 4-core container: 1.2 million identical rows compare in about 9 seconds; with a few dozen scattered differences, about 15 seconds. Hashing (about 7 µs a row in `HASHBYTES`) is the floor; with source and target on separate servers each does half the work.

Not yet: matching rows on columns the user picks, row filters (`WHERE`), comparing views, and comparing text case-insensitively.
