# DeltaBridge – notes for Claude

SQL Server schema/data compare and sync tool. .NET 10, WPF desktop app plus a CLI.

## Commands

- Build everything: `dotnet build DeltaBridge.slnx` (the WPF app compiles on Linux thanks to `EnableWindowsTargeting`, but only runs on Windows)
- Unit tests: `dotnet test --project tests/DeltaBridge.Core.Tests`
- Integration tests (needs Docker): `dotnet test --project tests/DeltaBridge.IntegrationTests`
- Tests use Microsoft.Testing.Platform (see `global.json`), so pass `--project`, not a bare path.

## Conventions

- Package versions live only in `Directory.Packages.props`.
- Warnings are errors (`Directory.Build.props`).
- Core has no UI dependencies; keep comparison logic pure and unit-tested with `ModelBuilder` helpers.
- Catalog queries must run on SQL Server 2016 (major version 13) and later.
- New schema features need: a catalog query, a model field, comparer rules with a risk level, scripter output, a unit test, and a line in the integration sample schemas.
