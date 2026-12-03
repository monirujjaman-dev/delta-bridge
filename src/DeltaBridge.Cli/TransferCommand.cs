using System.Globalization;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Transfer;

namespace DeltaBridge.Cli;

internal static class TransferCommand
{
    public const int Success = 0;
    public const int Error = 2;

    public sealed record Settings(
        string Source,
        string Target,
        string? ConfirmDatabase,
        string[] Tables,
        bool Append,
        int Parallel,
        int BatchSize);

    public static async Task<int> RunAsync(Settings settings, TextWriter output, TextWriter errors, CancellationToken cancellationToken)
    {
        try
        {
            var service = new DataTransferService(new SqlCatalogReader());
            var plan = await service.PlanAsync(settings.Source, settings.Target, cancellationToken);

            if (!string.Equals(settings.ConfirmDatabase, plan.Target.DatabaseName, StringComparison.OrdinalIgnoreCase))
            {
                await errors.WriteLineAsync($"Transfer changes data in '{plan.Target.DatabaseName}'. Add --confirm-database {plan.Target.DatabaseName} to confirm. Nothing was changed.");
                return Error;
            }

            var wanted = settings.Tables.SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            var tables = plan.Tables.Where(t => wanted.Count == 0 || wanted.Any(w =>
                string.Equals(w, t.Name.ToString(), StringComparison.OrdinalIgnoreCase) || string.Equals(w, t.Name.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            var unknown = wanted.Where(w => !plan.Tables.Any(t =>
                string.Equals(w, t.Name.ToString(), StringComparison.OrdinalIgnoreCase) || string.Equals(w, t.Name.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            if (unknown.Count > 0)
            {
                await errors.WriteLineAsync($"Not in the source: {string.Join(", ", unknown)}.");
                return Error;
            }

            var options = TransferOptions.Default with
            {
                ExistingRows = settings.Append ? ExistingRows.Append : ExistingRows.Replace,
                MaxParallelTables = Math.Clamp(settings.Parallel, 1, 32),
                BatchSize = Math.Max(1, settings.BatchSize),
            };

            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"Copying {tables.Count(t => t.CanCopy)} tables (about {tables.Where(t => t.CanCopy).Sum(t => t.EstimatedRows ?? 0):N0} rows) " +
                $"from {plan.Source.DatabaseName} to {plan.Target.DatabaseName}; existing rows: {(settings.Append ? "kept" : "replaced")}; {options.MaxParallelTables} at a time."));
            foreach (var table in tables.Where(t => !t.CanCopy))
            {
                await output.WriteLineAsync($"  skip {table.Name}: {table.Problem}");
            }

            var log = new ImmediateProgress<TransferLogEntry>(entry => output.WriteLine(
                $"{entry.Time:HH:mm:ss} {(entry.Level is LogLevel.Error or LogLevel.Warning ? entry.Level.ToString().ToUpperInvariant() + " " : string.Empty)}{entry.Text}"));
            var result = await service.RunAsync(settings.Source, settings.Target, tables, options, log: log, cancellationToken: cancellationToken);

            var seconds = Math.Max(0.001, result.Elapsed.TotalSeconds);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{result.RowsCopied:N0} rows in {result.Elapsed.TotalSeconds:0.0} s ({result.RowsCopied / seconds:N0} rows/s). " +
                $"Done: {result.Tables.Count(t => t.State == TableState.Done)}, failed: {result.Failed}, skipped: {result.Tables.Count(t => t.State == TableState.Skipped)}."));
            return result.Succeeded ? Success : Error;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await errors.WriteLineAsync($"Transfer failed: {ex.Message}");
            return Error;
        }
    }
}
