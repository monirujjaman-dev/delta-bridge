# DeltaBridge – notes for Claude

SQL Server schema/data compare and sync tool. .NET 10, WPF desktop app plus a CLI.

## Commands

- Build everything: `dotnet build DeltaBridge.slnx` (the WPF app compiles on Linux thanks to `EnableWindowsTargeting`, but only runs on Windows)
- Unit tests: `dotnet test --project tests/DeltaBridge.Core.Tests`
- Integration tests (needs Docker): `dotnet test --project tests/DeltaBridge.IntegrationTests`
- Tests use Microsoft.Testing.Platform (see `global.json`), so pass `--project`, not a bare path.
- Installer (Windows only): `pwsh ./installer/build.ps1`. It is not in the solution. On Linux WiX will not build an MSI, but its compiler still reports authoring errors: `DOTNET_ROLL_FORWARD=Major dotnet exec ~/.nuget/packages/wixtoolset.sdk/5.0.2/tools/net6.0/wix.dll build -arch x64 -d Version=0.1.0 -d AppDir=<dir> -d CliDir=<dir> -ext ~/.nuget/packages/wixtoolset.ui.wixext/5.0.2/wixext5/WixToolset.UI.wixext.dll -out x.msi installer/Package.wxs` (no output other than WIX0000 means no errors).

## Conventions

- Package versions live only in `Directory.Packages.props`.
- Warnings are errors (`Directory.Build.props`).
- Core has no UI dependencies; keep comparison logic pure and unit-tested with `ModelBuilder` helpers.
- Catalog queries must run on SQL Server 2016 (major version 13) and later.
- New schema features need: a catalog query, a model field, comparer rules with a risk level (and `ElementType` plus source/target elements on the `Change`), scripter output, sync generator handling, a unit test, and a line in the integration sample schemas.
- Sync scripts must stay valid on SQL Server 2016 RTM: use `ALTER` for changed modules (not `CREATE OR ALTER`), `DROP … IF EXISTS` is fine.
- `SyncScriptTests` (integration) is the real check for the generator: it deploys Source onto a copy of Target with rows in it and requires a re-compare to be identical.
- Saved connections and projects are JSON files under `%LOCALAPPDATA%\DeltaBridge`, written by the Core stores. Never put a password in them: passwords go through `ICredentialStore` (DPAPI) by connection id.
- The app writes nothing next to its executable, since it is installed under Program Files.
- Data compare: `RowHash` must produce the same text for equal values on both servers, whatever their types and collations. Use each row's hash once per query (SQL Server re-evaluates an expression wherever it is referenced, and `HASHBYTES` is the main cost). `DataCompareTests` (integration) covers type and collation differences and checks that a sync leaves no differences.
- App settings live in `AppSettings` (`settings.json`). A new default needs: a property in its section class, a row on `SettingsView`, an entry in `SettingsViewModel`'s `Sections` map plus `Write`/`Load`, and the page that uses it reading it (on run, or on `DefaultsChanged`). Typed confirmation goes through `NeedsConfirmation`, never `IsProd` alone; `IsProd` is only for red styling.
