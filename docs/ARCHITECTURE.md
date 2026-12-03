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
                     │ Scripting→ CREATE scripts           │
                     │ Connections → profiles, testing     │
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

## Next: sync scripts

The script generator will:

1. Order objects with a dependency graph (foreign keys and `sys.sql_expression_dependencies`).
2. Use `ALTER TABLE` when it is safe, and rebuild the table (create, copy, swap, re-create keys) when it is not.
3. Use `CREATE OR ALTER` for modules (SQL Server 2016 SP1 and later).
4. Run pre-flight checks, for example counting rows that would lose data.
