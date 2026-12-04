<#
.SYNOPSIS
  Builds the DeltaBridge MSI: publishes the desktop app and the CLI for win-x64, then packages them with WiX.

.EXAMPLE
  ./installer/build.ps1
  ./installer/build.ps1 -Version 0.2.0

  The installer is written to artifacts\installer\DeltaBridge-<version>-x64.msi.
  Both programs are self-contained, so the PCs they are installed on need no .NET runtime.
#>
param(
    [string]$Version,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish'
$app = Join-Path $publish 'app'
$cli = Join-Path $publish 'cli'
$out = Join-Path $root 'artifacts\installer'

$versionArgs = @()
if ($Version) { $versionArgs = @("-p:Version=$Version") }

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE" }
}

Remove-Item -Recurse -Force $publish, $out -ErrorAction SilentlyContinue

Write-Host 'Publishing the desktop app…'
Invoke-Dotnet publish (Join-Path $root 'src\DeltaBridge.App') -c $Configuration -r win-x64 --self-contained `
    -p:PublishReadyToRun=true -o $app @versionArgs

# One compressed exe in its own folder: the app's DeltaBridge.dll and the CLI's deltabridge.dll
# would be the same file on Windows' case-insensitive file system.
Write-Host 'Publishing the command-line tool…'
Invoke-Dotnet publish (Join-Path $root 'src\DeltaBridge.Cli') -c $Configuration -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $cli @versionArgs

Write-Host 'Building the installer…'
Invoke-Dotnet build (Join-Path $PSScriptRoot 'DeltaBridge.Installer.wixproj') -c $Configuration `
    "-p:AppDir=$app" "-p:CliDir=$cli" -o $out @versionArgs

Get-ChildItem $out -Filter *.msi | ForEach-Object { Write-Host "Built $($_.FullName) ($([math]::Round($_.Length / 1MB, 1)) MB)" }
