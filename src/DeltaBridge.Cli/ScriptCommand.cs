using System.Globalization;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Sync;

namespace DeltaBridge.Cli;

internal static class ScriptCommand
{
    public const int Success = 0;
    public const int Error = 2;

    public sealed record Settings(
        string Source,
        string Target,
        string[] Types,
        string? Output,
        bool NoDrops,
        bool Preflight,
        bool Apply,
        string? ConfirmDatabase);

    public static async Task<int> RunAsync(Settings settings, TextWriter output, TextWriter errors, CancellationToken cancellationToken)
    {
        SchemaCompareOptions options;
        try
        {
            options = SchemaCompareOptions.Default with { Types = ObjectTypeFilterExtensions.Parse(settings.Types) };
        }
        catch (FormatException ex)
        {
            await errors.WriteLineAsync(ex.Message);
            return Error;
        }

        if (settings.Apply && settings.ConfirmDatabase is null)
        {
            await errors.WriteLineAsync("--apply changes the target database. Add --confirm-database <name of the target database> to confirm.");
            return Error;
        }

        try
        {
            var comparison = await new CompareService(new SqlCatalogReader()).CompareAsync(settings.Source, settings.Target, options, cancellationToken);
            var selection = comparison.Differences.Where(d => !settings.NoDrops || d.Status != DiffStatus.OnlyInTarget).ToList();
            if (selection.Count == 0)
            {
                await errors.WriteLineAsync("Nothing to do: the target already matches the source.");
                return Success;
            }

            var script = new SyncScriptGenerator().Generate(comparison, selection);
            if (settings.Preflight)
            {
                script = script.WithWarnings(await new PreflightChecker().CountAsync(settings.Target, script.Warnings, cancellationToken));
            }

            await WriteWarningsAsync(script, errors);

            if (settings.Output is null && !settings.Apply)
            {
                await output.WriteAsync(script.ToSql());
            }
            else if (settings.Output is not null)
            {
                await File.WriteAllTextAsync(settings.Output, script.ToSql(), cancellationToken);
                await errors.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"Wrote {script.Steps.Count} steps for {selection.Count} objects to {settings.Output}."));
            }

            if (script.HasBlockers)
            {
                await errors.WriteLineAsync("The script has blockers; resolve them before deploying.");
                return Error;
            }

            return settings.Apply ? await ApplyAsync(settings, script, errors, cancellationToken) : Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await errors.WriteLineAsync($"Failed: {ex.Message}");
            return Error;
        }
    }

    private static async Task<int> ApplyAsync(Settings settings, SyncScript script, TextWriter errors, CancellationToken cancellationToken)
    {
        if (!string.Equals(settings.ConfirmDatabase, script.Target.DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            await errors.WriteLineAsync($"--confirm-database is '{settings.ConfirmDatabase}', but the target is '{script.Target.DatabaseName}'. Nothing was changed.");
            return Error;
        }

        var progress = new ImmediateProgress<DeployProgress>(p =>
            errors.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  [{p.StepIndex + 1}/{p.StepCount}] {p.Step.Title}")));
        var result = await new SyncDeployer().DeployAsync(settings.Target, script, progress, cancellationToken);
        if (!result.Succeeded)
        {
            await errors.WriteLineAsync($"Deploy failed{(result.FailedStep is { } step ? $" at step {step + 1}" : string.Empty)}: {result.Error}");
            await errors.WriteLineAsync("All changes were rolled back.");
            return Error;
        }

        await errors.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"Deployed in {result.Elapsed.TotalSeconds:0.0} s."));
        return Success;
    }

    private static async Task WriteWarningsAsync(SyncScript script, TextWriter errors)
    {
        foreach (var warning in script.Warnings)
        {
            var rows = warning.AffectedRowsText is { } text ? $" ({text})" : string.Empty;
            await errors.WriteLineAsync($"[{SyncScript.Label(warning.Level)}] {warning.Title}: {warning.Detail}{rows}");
        }
    }
}

/// <summary>Reports on the calling thread, so progress lines print in order (<see cref="Progress{T}"/> posts to the thread pool).</summary>
internal sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
