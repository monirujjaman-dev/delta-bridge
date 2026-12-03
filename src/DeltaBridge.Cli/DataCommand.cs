using System.Globalization;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Sync;
using DeltaBridge.Core.Transfer;

namespace DeltaBridge.Cli;

internal static class DataCommand
{
    public const int Identical = 0;
    public const int Differences = 1;
    public const int Error = 2;

    /// <summary>Example keys listed per kind of difference.</summary>
    private const int Examples = 10;

    public sealed record Settings(
        string Source,
        string Target,
        string[] Tables,
        bool Exact,
        int ChunkSize,
        string[] IgnoreColumns,
        int Parallel,
        string? Output,
        bool Apply,
        string? ConfirmDatabase,
        bool Delete,
        bool NoInsert,
        bool NoUpdate);

    public static async Task<int> RunAsync(Settings settings, TextWriter output, TextWriter errors, CancellationToken cancellationToken)
    {
        try
        {
            var options = DataCompareOptions.Default with
            {
                Mode = settings.Exact ? DataCompareMode.Exact : DataCompareMode.Fast,
                ChunkSize = Math.Max(1, settings.ChunkSize),
                IgnoredColumns = [.. Split(settings.IgnoreColumns)],
                MaxParallelTables = Math.Clamp(settings.Parallel, 1, 32),
            };
            var service = new DataCompareService(new SqlCatalogReader());
            var plan = await service.PlanAsync(settings.Source, settings.Target, options, cancellationToken);

            if (settings.Apply && !string.Equals(settings.ConfirmDatabase, plan.Target.DatabaseName, StringComparison.OrdinalIgnoreCase))
            {
                await errors.WriteLineAsync($"--apply changes data in '{plan.Target.DatabaseName}'. Add --confirm-database {plan.Target.DatabaseName} to confirm. Nothing was changed.");
                return Error;
            }

            var wanted = Split(settings.Tables).ToList();
            bool Matches(string w, TableCompare t) =>
                string.Equals(w, t.Name.ToString(), StringComparison.OrdinalIgnoreCase) || string.Equals(w, t.Name.Name, StringComparison.OrdinalIgnoreCase);
            var unknown = wanted.Where(w => !plan.Tables.Any(t => Matches(w, t))).ToList();
            if (unknown.Count > 0)
            {
                await errors.WriteLineAsync($"Not in the source: {string.Join(", ", unknown)}.");
                return Error;
            }

            var tables = plan.Tables.Where(t => wanted.Count == 0 || wanted.Any(w => Matches(w, t))).ToList();
            await output.WriteLineAsync($"Comparing {tables.Count(t => t.CanCompare)} tables of {plan.Source.DatabaseName} and {plan.Target.DatabaseName} ({(settings.Exact ? "exact: every row hashed" : "fast: chunk checksums")}).");

            var log = new ImmediateProgress<TransferLogEntry>(entry => output.WriteLine(Line(entry)));
            var result = await service.CompareAsync(settings.Source, settings.Target, plan, tables, options, log: log, cancellationToken: cancellationToken);
            await WriteTableAsync(result, output);

            if (settings.Output is null && !settings.Apply)
            {
                return result.Failed > 0 ? Error : result.IsIdentical ? Identical : Differences;
            }

            var sync = DataSyncOptions.Default with { Insert = !settings.NoInsert, Update = !settings.NoUpdate, Delete = settings.Delete };
            var syncer = new DataSyncService();
            if (settings.Output is not null)
            {
                var script = await syncer.ScriptAsync(settings.Source, settings.Target, result, result.Tables, sync, cancellationToken);
                await File.WriteAllTextAsync(settings.Output, script.ToSql(), cancellationToken);
                await errors.WriteLineAsync($"Script written to {settings.Output}: {script.Steps.Count} steps.");
            }

            if (settings.Apply)
            {
                if (result.IsIdentical)
                {
                    await output.WriteLineAsync("Nothing to sync.");
                    return Identical;
                }

                var applied = await syncer.SyncAsync(settings.Source, settings.Target, result.Tables, sync, log, cancellationToken);
                return applied.Succeeded ? Identical : Error;
            }

            return result.Failed > 0 ? Error : Identical;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await errors.WriteLineAsync($"Data compare failed: {ex.Message}");
            return Error;
        }
    }

    private static async Task WriteTableAsync(DataCompareResult result, TextWriter output)
    {
        static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
        var width = Math.Max(5, result.Tables.Max(t => t.Table.Name.ToString().Length));
        await output.WriteLineAsync();
        await output.WriteLineAsync($"{"TABLE".PadRight(width)}  {"SOURCE",10}  {"TARGET",10}  {"IDENTICAL",10}  {"DIFFERENT",10}  {"SOURCE ONLY",11}  {"TARGET ONLY",11}  STATUS");
        foreach (var table in result.Tables)
        {
            var compared = table.State is DataTableState.Identical or DataTableState.Different;
            string Cell(long value, int pad) => (compared ? N(value) : "—").PadLeft(pad);
            var status = table.State switch
            {
                DataTableState.Skipped when table.Table.MissingInTarget => "Missing in target",
                DataTableState.Skipped or DataTableState.Failed => $"{table.State}: {table.Error}",
                _ => table.State.ToString(),
            };
            await output.WriteLineAsync(
                $"{table.Table.Name.ToString().PadRight(width)}  {Cell(table.SourceRows, 10)}  {(compared ? N(table.TargetRows) : "—"),10}  {Cell(table.Identical, 10)}  " +
                $"{Cell(table.Different.Count, 10)}  {Cell(table.SourceOnly.Count, 11)}  {Cell(table.TargetOnly.Count, 11)}  {status}");
        }

        foreach (var table in result.Tables.Where(t => t.HasDifferences))
        {
            await output.WriteLineAsync();
            await output.WriteLineAsync($"{table.Table.Name} (key {string.Join(", ", table.Table.Key)}):");
            foreach (var (label, keys) in new[] { ("different", table.Different), ("only in source", table.SourceOnly), ("only in target", table.TargetOnly) })
            {
                if (keys.Count > 0)
                {
                    var more = keys.Count > Examples ? $" … and {N(keys.Count - Examples)} more" : string.Empty;
                    await output.WriteLineAsync($"  {label}: {string.Join("; ", keys.Take(Examples).Select(k => k.ToString()))}{more}");
                }
            }
        }

        await output.WriteLineAsync();
    }

    private static string Line(TransferLogEntry entry) =>
        $"{entry.Time:HH:mm:ss} {(entry.Level is LogLevel.Error or LogLevel.Warning ? entry.Level.ToString().ToUpperInvariant() + " " : string.Empty)}{entry.Text}";

    private static IEnumerable<string> Split(IEnumerable<string> values) =>
        values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
