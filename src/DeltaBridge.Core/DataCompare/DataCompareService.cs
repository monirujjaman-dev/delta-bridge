using System.Diagnostics;
using System.Globalization;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Transfer;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.DataCompare;

/// <summary>
/// Compares table rows between two databases, matched by key, several tables at once.
/// <para>
/// Each row is hashed on its own server (<see cref="RowHash"/>), so only hashes cross the network. In
/// <see cref="DataCompareMode.Fast"/> mode rows are first grouped into chunks by a hash of their key,
/// and each chunk's count and summed hashes are compared; only chunks that differ are read row by row.
/// Identical tables therefore cost one aggregate query per side.
/// </para>
/// </summary>
public sealed class DataCompareService(ICatalogReader reader)
{
    /// <summary>Above this many differing chunks, reading the whole table is cheaper than listing them.</summary>
    private const int MaxListedChunks = 2_000;

    public async Task<DataComparePlan> PlanAsync(string sourceConnectionString, string targetConnectionString, DataCompareOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sourceTask = reader.ReadAsync(sourceConnectionString, ObjectTypeFilter.Tables, cancellationToken);
        var targetTask = reader.ReadAsync(targetConnectionString, ObjectTypeFilter.Tables, cancellationToken);
        var sourceRowsTask = DataTransferService.EstimateRowsAsync(sourceConnectionString, cancellationToken);
        var targetRowsTask = DataTransferService.EstimateRowsAsync(targetConnectionString, cancellationToken);
        await Task.WhenAll(sourceTask, targetTask, sourceRowsTask, targetRowsTask).ConfigureAwait(false);

        var plan = DataComparePlanner.Plan(await sourceTask.ConfigureAwait(false), await targetTask.ConfigureAwait(false), options);
        var sourceRows = await sourceRowsTask.ConfigureAwait(false);
        var targetRows = await targetRowsTask.ConfigureAwait(false);
        return plan with
        {
            Tables = [.. plan.Tables.Select(t => t with
            {
                EstimatedSourceRows = sourceRows.GetValueOrDefault(t.Name),
                EstimatedTargetRows = t.MissingInTarget ? null : targetRows.GetValueOrDefault(t.Name),
            })],
        };
    }

    public async Task<DataCompareResult> CompareAsync(
        string sourceConnectionString,
        string targetConnectionString,
        DataComparePlan plan,
        IReadOnlyList<TableCompare> tables,
        DataCompareOptions options,
        IProgress<TableDataResult>? progress = null,
        IProgress<TransferLogEntry>? log = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var results = new Dictionary<ObjectName, TableDataResult>(ObjectName.IgnoreCase);

        void Report(TableDataResult result)
        {
            lock (results)
            {
                results[result.Table.Name] = result;
            }

            progress?.Report(result);
        }

        void Log(LogLevel level, string text) => log?.Report(new TransferLogEntry(DateTimeOffset.Now, level, text));

        foreach (var table in tables)
        {
            Report(new TableDataResult(table, table.CanCompare ? DataTableState.Queued : DataTableState.Skipped)
            {
                SourceRows = table.EstimatedSourceRows ?? 0,
                Error = table.Problem,
            });
        }

        var cancelled = false;
        try
        {
            await Parallel.ForEachAsync(
                tables.Where(t => t.CanCompare).OrderByDescending(t => Math.Max(t.EstimatedSourceRows ?? 0, t.EstimatedTargetRows ?? 0)),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelTables), CancellationToken = cancellationToken },
                async (table, ct) =>
                {
                    Report(new TableDataResult(table, DataTableState.Comparing) { SourceRows = table.EstimatedSourceRows ?? 0 });
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        var result = await CompareTableAsync(sourceConnectionString, targetConnectionString, table, options, ct).ConfigureAwait(false);
                        Report(result with { Elapsed = watch.Elapsed });
                    }
                    catch (SqlException ex)
                    {
                        Report(new TableDataResult(table, DataTableState.Failed) { Error = ex.Message, Elapsed = watch.Elapsed });
                        Log(LogLevel.Error, $"{table.Name} could not be compared: {ex.Message}");
                    }
                })
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        lock (results)
        {
            var ordered = tables.Select(t => results[t.Name] is { State: DataTableState.Queued or DataTableState.Comparing } open
                ? open with { State = DataTableState.Cancelled }
                : results[t.Name]).ToList();
            var summary = new DataCompareResult(plan.Source, plan.Target, ordered, stopwatch.Elapsed, cancelled);
            Log(cancelled ? LogLevel.Warning : LogLevel.Info, cancelled ? "Compare cancelled." : Summary(summary, options));
            return summary;
        }
    }

    /// <summary>One table: chunk checksums first (Fast), then row hashes where they differ.</summary>
    private static async Task<TableDataResult> CompareTableAsync(string sourceConnectionString, string targetConnectionString, TableCompare table, DataCompareOptions options, CancellationToken ct)
    {
        var rows = Math.Max(table.EstimatedSourceRows ?? 0, table.EstimatedTargetRows ?? 0);
        var buckets = (int)Math.Clamp((rows + options.ChunkSize - 1) / Math.Max(1, options.ChunkSize), 1, 1_000_000);

        IReadOnlyCollection<long>? read = null;
        long sourceRows = 0, targetRows = 0;
        if (options.Mode == DataCompareMode.Fast)
        {
            var sourceTask = ChunksAsync(sourceConnectionString, RowHash.ChunkQuery(table, Side.Source, buckets), ct);
            var targetTask = ChunksAsync(targetConnectionString, RowHash.ChunkQuery(table, Side.Target, buckets), ct);
            var source = await sourceTask.ConfigureAwait(false);
            var target = await targetTask.ConfigureAwait(false);
            sourceRows = source.Values.Sum(c => c.Rows);
            targetRows = target.Values.Sum(c => c.Rows);

            var differing = source.Keys.Union(target.Keys)
                .Where(b => !source.TryGetValue(b, out var s) || !target.TryGetValue(b, out var t) || s != t)
                .ToList();
            if (differing.Count == 0)
            {
                return new TableDataResult(table, DataTableState.Identical) { SourceRows = sourceRows, TargetRows = targetRows, Chunks = buckets };
            }

            read = differing.Count > MaxListedChunks || differing.Count * 2 > buckets ? null : differing;
        }

        var sourceRowsTask = HashesAsync(sourceConnectionString, RowHash.RowQuery(table, Side.Source, buckets, read), table, ct);
        var targetRowsTask = HashesAsync(targetConnectionString, RowHash.RowQuery(table, Side.Target, buckets, read), table, ct);
        var sourceHashes = await sourceRowsTask.ConfigureAwait(false);
        var targetHashes = await targetRowsTask.ConfigureAwait(false);

        var different = new List<RowKey>();
        var targetOnly = new List<RowKey>();
        foreach (var (text, target) in targetHashes)
        {
            if (sourceHashes.Remove(text, out var source))
            {
                if (source.Hash != target.Hash)
                {
                    different.Add(source.Key);
                }
            }
            else
            {
                targetOnly.Add(target.Key);
            }
        }

        var sourceOnly = sourceHashes.Values.Select(v => v.Key).ToList();
        different.Sort(DataValue.KeyOrder);
        sourceOnly.Sort(DataValue.KeyOrder);
        targetOnly.Sort(DataValue.KeyOrder);

        if (options.Mode == DataCompareMode.Exact)
        {
            sourceRows = sourceOnly.Count + targetHashes.Count - targetOnly.Count;
            targetRows = targetHashes.Count;
        }

        var differs = different.Count + sourceOnly.Count + targetOnly.Count > 0;
        return new TableDataResult(table, differs ? DataTableState.Different : DataTableState.Identical)
        {
            SourceRows = sourceRows,
            TargetRows = targetRows,
            Different = different,
            SourceOnly = sourceOnly,
            TargetOnly = targetOnly,
            Chunks = options.Mode == DataCompareMode.Fast ? buckets : 0,
            ChunksRead = options.Mode == DataCompareMode.Fast ? read?.Count ?? buckets : 0,
        };
    }

    /// <summary>
    /// Reads up to <paramref name="max"/> rows of one category, with their values on both sides where
    /// they exist, for display.
    /// </summary>
    public static async Task<IReadOnlyList<RowPair>> LoadRowsAsync(
        string sourceConnectionString,
        string targetConnectionString,
        TableDataResult result,
        RowCategory category,
        int max,
        CancellationToken cancellationToken = default)
    {
        var keys = result.Keys(category).Take(max).ToList();
        var sourceTask = category == RowCategory.TargetOnly
            ? Task.FromResult(new Dictionary<string, object?[]>())
            : KeyTable.ReadRowsAsync(sourceConnectionString, result.Table, Side.Source, keys, cancellationToken);
        var targetTask = category == RowCategory.SourceOnly
            ? Task.FromResult(new Dictionary<string, object?[]>())
            : KeyTable.ReadRowsAsync(targetConnectionString, result.Table, Side.Target, keys, cancellationToken);
        var source = await sourceTask.ConfigureAwait(false);
        var target = await targetTask.ConfigureAwait(false);

        // A row changed since the compare is simply not shown.
        return [.. keys
            .Select(k => new RowPair(k, source.GetValueOrDefault(k.Text), target.GetValueOrDefault(k.Text)))
            .Where(r => r.Source is not null || r.Target is not null)];
    }

    private readonly record struct Chunk(long Rows, decimal Sum);

    private static async Task<Dictionary<long, Chunk>> ChunksAsync(string connectionString, string query, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(query, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var chunks = new Dictionary<long, Chunk>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            chunks[reader.GetInt64(0)] = new Chunk(reader.GetInt64(1), reader.GetDecimal(2));
        }

        return chunks;
    }

    private readonly record struct Hashed(UInt128 Hash, RowKey Key);

    private static async Task<Dictionary<string, Hashed>> HashesAsync(string connectionString, string query, TableCompare table, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(query, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var keyCount = table.Key.Count;
        var rows = new Dictionary<string, Hashed>(StringComparer.Ordinal);
        var hash = new byte[32];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var text = reader.GetString(0);
            reader.GetBytes(1, 0, hash, 0, 32);
            var values = new object[keyCount];
            for (var i = 0; i < keyCount; i++)
            {
                values[i] = reader.GetValue(i + 2);
            }

            rows[text] = new Hashed(new UInt128(BitConverter.ToUInt64(hash, 0), BitConverter.ToUInt64(hash, 8)), new RowKey(text, values));
        }

        return rows;
    }

    private static string Summary(DataCompareResult result, DataCompareOptions options)
    {
        var compared = result.Tables.Where(t => t.State is DataTableState.Identical or DataTableState.Different).ToList();
        var text = string.Create(CultureInfo.CurrentCulture,
            $"Compared {DataTransferService.Plural(compared.Count, "table")} in {result.Elapsed.TotalSeconds:0.0} s · {compared.Count(t => t.State == DataTableState.Different)} with differences");
        if (options.Mode == DataCompareMode.Fast)
        {
            text += string.Create(CultureInfo.CurrentCulture, $" · {compared.Sum(t => (long)t.Chunks):N0} chunks checksummed, {compared.Sum(t => (long)t.ChunksRead):N0} read row by row");
        }

        return text + (result.Failed > 0 ? $" · {result.Failed} failed." : ".");
    }
}
