using System.Data;
using System.Diagnostics;
using System.Globalization;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Transfer;

public enum TableState
{
    Queued,
    Copying,

    /// <summary>Rows are in; disabled indexes are being rebuilt.</summary>
    RebuildingIndexes,
    Done,
    Failed,
    Cancelled,

    /// <summary>The table cannot be copied; see <see cref="TableTransfer.Problem"/>.</summary>
    Skipped,
}

/// <summary>Progress of one table.</summary>
public sealed record TableProgress(ObjectName Table, TableState State, long RowsCopied, TimeSpan Elapsed, string? Error = null);

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed record TransferLogEntry(DateTimeOffset Time, LogLevel Level, string Text);

public sealed record TransferResult(IReadOnlyList<TableProgress> Tables, TimeSpan Elapsed, bool Cancelled)
{
    public long RowsCopied => Tables.Where(t => t.State == TableState.Done).Sum(t => t.RowsCopied);

    /// <summary>Every table that could be copied was copied.</summary>
    public bool Succeeded => !Cancelled && Tables.All(t => t.State is TableState.Done or TableState.Skipped);

    public int Failed => Tables.Count(t => t.State == TableState.Failed);
}

/// <summary>
/// Copies table data from source to target with streamed <see cref="SqlBulkCopy"/>, several tables at once.
/// <para>
/// Before the load, enabled foreign keys and checks on the target tables are switched off, so tables can
/// load in any order; when target rows are replaced, keys pointing at copied tables are dropped so every
/// table can be truncated. Each table loads in its own
/// transaction: a table that fails is rolled back to how it was, and the others carry on. Afterwards the
/// constraints are switched on again <c>WITH CHECK</c>, so SQL Server trusts them; one that existing rows
/// break is switched on without the check, and reported.
/// </para>
/// </summary>
public sealed class DataTransferService(ICatalogReader reader)
{
    /// <summary>Reads both schemas and plans every source table, with row estimates.</summary>
    public async Task<TransferPlan> PlanAsync(string sourceConnectionString, string targetConnectionString, CancellationToken cancellationToken = default)
    {
        var sourceTask = reader.ReadAsync(sourceConnectionString, ObjectTypeFilter.Tables, cancellationToken);
        var targetTask = reader.ReadAsync(targetConnectionString, ObjectTypeFilter.Tables, cancellationToken);
        var countsTask = EstimateRowsAsync(sourceConnectionString, cancellationToken);
        await Task.WhenAll(sourceTask, targetTask, countsTask).ConfigureAwait(false);

        var plan = TransferPlanner.Plan(await sourceTask.ConfigureAwait(false), await targetTask.ConfigureAwait(false));
        var counts = await countsTask.ConfigureAwait(false);
        return plan with
        {
            Tables = [.. plan.Tables.Select(t => t with { EstimatedRows = counts.TryGetValue(t.Name, out var rows) ? rows : 0 })],
        };
    }

    public async Task<TransferResult> RunAsync(
        string sourceConnectionString,
        string targetConnectionString,
        IReadOnlyList<TableTransfer> tables,
        TransferOptions options,
        IProgress<TableProgress>? progress = null,
        IProgress<TransferLogEntry>? log = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var copyable = tables.Where(t => t.CanCopy).ToList();
        var results = new Dictionary<ObjectName, TableProgress>(ObjectName.IgnoreCase);
        foreach (var table in tables)
        {
            var state = table.CanCopy ? TableState.Queued : TableState.Skipped;
            results[table.Name] = new TableProgress(table.Name, state, 0, TimeSpan.Zero, table.Problem);
            progress?.Report(results[table.Name]);
        }

        void Report(TableProgress p)
        {
            lock (results)
            {
                results[p.Table] = p;
            }

            progress?.Report(p);
        }

        void Log(LogLevel level, string text) => log?.Report(new TransferLogEntry(DateTimeOffset.Now, level, text));

        var constraints = await PrepareConstraintsAsync(targetConnectionString, copyable, options, cancellationToken).ConfigureAwait(false);
        Log(LogLevel.Info, $"Load prepared for {Plural(copyable.Count, "table")}: {Plural(constraints.Disabled.Count, "constraint")} switched off"
            + (constraints.Dropped.Count > 0 ? $", {Plural(constraints.Dropped.Count, "foreign key")} pointing at copied tables dropped so they can be truncated." : "."));

        var cancelled = false;
        try
        {
            // Biggest first, so a large table does not start last and hold up the finish.
            await Parallel.ForEachAsync(
                copyable.OrderByDescending(t => t.EstimatedRows ?? 0),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelTables), CancellationToken = cancellationToken },
                async (table, ct) =>
                {
                    try
                    {
                        await CopyTableAsync(sourceConnectionString, targetConnectionString, table, options, Report, Log, ct).ConfigureAwait(false);
                    }
                    catch (SqlException ex)
                    {
                        // Could not even connect or start the transaction for this table.
                        Report(new TableProgress(table.Name, TableState.Failed, 0, TimeSpan.Zero, ex.Message));
                        Log(LogLevel.Error, $"{table.Name} failed: {ex.Message}");
                    }
                })
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            Log(LogLevel.Warning, "Cancelled. Tables that had not finished were rolled back.");
        }
        finally
        {
            // Always, even when cancelled: the target must not be left without its constraints.
            await RestoreConstraintsAsync(targetConnectionString, constraints, Log).ConfigureAwait(false);
        }

        lock (results)
        {
            foreach (var table in copyable.Where(t => results[t.Name].State is TableState.Queued or TableState.Copying or TableState.RebuildingIndexes))
            {
                Report(results[table.Name] with { State = TableState.Cancelled });
            }

            var ordered = tables.Select(t => results[t.Name]).ToList();
            return new TransferResult(ordered, stopwatch.Elapsed, cancelled);
        }
    }

    private static async Task CopyTableAsync(
        string sourceConnectionString,
        string targetConnectionString,
        TableTransfer table,
        TransferOptions options,
        Action<TableProgress> report,
        Action<LogLevel, string> log,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var name = table.Name.Quoted;
        report(new TableProgress(table.Name, TableState.Copying, 0, TimeSpan.Zero));

        await using var target = new SqlConnection(targetConnectionString);
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var disabledIndexes = new List<string>();
        try
        {
            // Minimally logged, and fires no triggers. Keys pointing at the table were dropped for the load.
            var emptied = options.ExistingRows == ExistingRows.Replace;
            if (emptied)
            {
                await ExecuteAsync(target, transaction, $"TRUNCATE TABLE {name};", cancellationToken).ConfigureAwait(false);
            }

            if (emptied && options.RebuildIndexes && (table.EstimatedRows ?? 0) >= options.RebuildIndexesFromRows && table.IndexesToRebuild.Count > 0)
            {
                disabledIndexes.AddRange(table.IndexesToRebuild);
                await ExecuteAsync(target, transaction,
                    string.Join(Environment.NewLine, disabledIndexes.Select(i => $"ALTER INDEX {SqlIdentifier.Quote(i)} ON {name} DISABLE;")), cancellationToken).ConfigureAwait(false);
            }

            log(LogLevel.Info, $"{table.Name} started{(emptied ? string.Empty : " (appending)")}.");

            await using var source = new SqlConnection(sourceConnectionString);
            await source.OpenAsync(cancellationToken).ConfigureAwait(false);
            var select = $"SELECT {string.Join(", ", table.Columns.Select(c => $"{c.Expression ?? SqlIdentifier.Quote(c.Source)} AS {SqlIdentifier.Quote(c.Target)}"))} FROM {name}"
                + (table.OrderBy.Count > 0 ? " ORDER BY " + string.Join(", ", table.OrderBy.Select(c => SqlIdentifier.Quote(c.Name) + (c.IsDescending ? " DESC" : string.Empty))) : string.Empty)
                + ";";
            await using var command = new SqlCommand(select, source) { CommandTimeout = 0 };
            await using var rows = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);

            var bulkOptions = SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock;
            if (options.KeepIdentity && table.HasIdentity)
            {
                bulkOptions |= SqlBulkCopyOptions.KeepIdentity;
            }

            using var bulk = new SqlBulkCopy(target, bulkOptions, transaction)
            {
                DestinationTableName = name,
                BatchSize = options.BatchSize,
                BulkCopyTimeout = 0,
                EnableStreaming = true,
                NotifyAfter = Math.Max(1, options.ProgressEvery),
            };
            foreach (var column in table.Columns)
            {
                bulk.ColumnMappings.Add(column.Target, column.Target); // the SELECT names each column after its target
            }

            foreach (var key in table.OrderBy)
            {
                bulk.ColumnOrderHints.Add(key.Name, key.IsDescending ? Microsoft.Data.SqlClient.SortOrder.Descending : Microsoft.Data.SqlClient.SortOrder.Ascending);
            }

            bulk.SqlRowsCopied += (_, e) => report(new TableProgress(table.Name, TableState.Copying, e.RowsCopied, stopwatch.Elapsed));
            await bulk.WriteToServerAsync(rows, cancellationToken).ConfigureAwait(false);
            var copied = bulk.RowsCopied64;

            if (disabledIndexes.Count > 0)
            {
                report(new TableProgress(table.Name, TableState.RebuildingIndexes, copied, stopwatch.Elapsed));
                log(LogLevel.Info, string.Create(CultureInfo.CurrentCulture, $"{table.Name}: {copied:N0} rows copied; rebuilding {Plural(disabledIndexes.Count, "index", "indexes")}."));
                await ExecuteAsync(target, transaction,
                    string.Join(Environment.NewLine, disabledIndexes.Select(i => $"ALTER INDEX {SqlIdentifier.Quote(i)} ON {name} REBUILD;")), cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            report(new TableProgress(table.Name, TableState.Done, copied, stopwatch.Elapsed));
            log(LogLevel.Success, string.Create(CultureInfo.CurrentCulture, $"{table.Name} done: {copied:N0} rows in {stopwatch.Elapsed.TotalSeconds:0.0} s."));
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or OperationCanceledException)
        {
            await RollBackAsync(transaction).ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                report(new TableProgress(table.Name, TableState.Cancelled, 0, stopwatch.Elapsed));
                throw;
            }

            report(new TableProgress(table.Name, TableState.Failed, 0, stopwatch.Elapsed, ex.Message));
            log(LogLevel.Error, $"{table.Name} failed and was rolled back: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ constraints

    private sealed record ConstraintRef(ObjectName Table, string Name);

    /// <param name="Disabled">Enabled foreign keys and checks switched off for the load.</param>
    /// <param name="Dropped">Foreign keys dropped for the load, with their definitions, to be added again.</param>
    private sealed record LoadConstraints(IReadOnlyList<ConstraintRef> Disabled, IReadOnlyList<(ObjectName Table, ForeignKey Key)> Dropped);

    /// <summary>
    /// Switches off what would make the load order matter. With <see cref="ExistingRows.Replace"/>,
    /// foreign keys that point at a copied table are dropped instead: SQL Server refuses to TRUNCATE a
    /// table a key points at, even a disabled one, and the alternative, DELETE, is slow and fully logged.
    /// </summary>
    private async Task<LoadConstraints> PrepareConstraintsAsync(string connectionString, IReadOnlyList<TableTransfer> tables, TransferOptions options, CancellationToken ct)
    {
        if (tables.Count == 0)
        {
            return new LoadConstraints([], []);
        }

        var model = await reader.ReadAsync(connectionString, ObjectTypeFilter.Tables, ct).ConfigureAwait(false);
        var copied = tables.Select(t => t.Name).ToHashSet(ObjectName.IgnoreCase);

        var dropped = options.ExistingRows == ExistingRows.Replace
            ? model.Tables.SelectMany(t => t.ForeignKeys.Where(k => copied.Contains(k.ReferencedTable)).Select(k => (t.Name, k))).ToList()
            : [];
        var disabled = model.Tables.Where(t => copied.Contains(t.Name)).SelectMany(t =>
                t.ForeignKeys.Where(k => !k.IsDisabled && !dropped.Any(d => ObjectName.IgnoreCase.Equals(d.Name, t.Name) && d.k.Name == k.Name)).Select(k => new ConstraintRef(t.Name, k.Name))
                .Concat(t.CheckConstraints.Where(c => !c.IsDisabled).Select(c => new ConstraintRef(t.Name, c.Name))))
            .ToList();

        var sql = dropped.Select(d => ObjectScripter.DropConstraint(d.Name, d.k.Name))
            .Concat(disabled.Select(c => $"ALTER TABLE {c.Table.Quoted} NOCHECK CONSTRAINT {SqlIdentifier.Quote(c.Name)};"))
            .ToList();
        if (sql.Count > 0)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, string.Join(Environment.NewLine, sql), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return new LoadConstraints(disabled, [.. dropped.Select(d => (d.Name, d.k))]);
    }

    /// <summary>
    /// Switches constraints back on and adds dropped keys again, all WITH CHECK so SQL Server trusts them.
    /// One that the loaded rows break goes back without the check instead: it guards new rows, but is
    /// marked as not trusted, and the log says which and why.
    /// </summary>
    private static async Task RestoreConstraintsAsync(string connectionString, LoadConstraints constraints, Action<LogLevel, string> log)
    {
        var total = constraints.Disabled.Count + constraints.Dropped.Count;
        if (total == 0)
        {
            return;
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        var broken = 0;

        async Task RestoreAsync(ObjectName table, string name, string withCheck, string withoutCheck)
        {
            try
            {
                await ExecuteAsync(connection, null, withCheck, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqlException ex)
            {
                broken++;
                log(LogLevel.Warning, $"{name} on {table} is broken by the loaded rows, so it is back on but not trusted: {ex.Message}");
                try
                {
                    await ExecuteAsync(connection, null, withoutCheck, CancellationToken.None).ConfigureAwait(false);
                }
                catch (SqlException again)
                {
                    log(LogLevel.Error, $"{name} on {table} could not be restored: {again.Message} Its definition: {withCheck}");
                }
            }
        }

        foreach (var (table, key) in constraints.Dropped)
        {
            await RestoreAsync(table, key.Name, ObjectScripter.AddForeignKey(table, key), ObjectScripter.AddForeignKey(table, key with { IsNotTrusted = true })).ConfigureAwait(false);
        }

        foreach (var constraint in constraints.Disabled)
        {
            var name = SqlIdentifier.Quote(constraint.Name);
            await RestoreAsync(constraint.Table, constraint.Name,
                $"ALTER TABLE {constraint.Table.Quoted} WITH CHECK CHECK CONSTRAINT {name};",
                $"ALTER TABLE {constraint.Table.Quoted} CHECK CONSTRAINT {name};").ConfigureAwait(false);
        }

        log(broken == 0 ? LogLevel.Success : LogLevel.Warning,
            $"{Plural(total, "constraint")} back on WITH CHECK · {Plural(broken, "violation")}.");
    }

    // -------------------------------------------------------------------- helpers

    /// <summary>Row counts for every user table, from partition metadata: instant, and exact enough for progress.</summary>
    internal static async Task<Dictionary<ObjectName, long>> EstimateRowsAsync(string connectionString, CancellationToken ct)
    {
        const string sql = """
            SELECT SCHEMA_NAME(t.schema_id), t.name, SUM(p.rows)
            FROM sys.tables AS t
            JOIN sys.partitions AS p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
            WHERE t.is_ms_shipped = 0
            GROUP BY t.schema_id, t.name;
            """;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var counts = new Dictionary<ObjectName, long>(ObjectName.IgnoreCase);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            counts[new ObjectName(reader.GetString(0), reader.GetString(1))] = reader.GetInt64(2);
        }

        return counts;
    }

    internal static async Task ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static async Task RollBackAsync(SqlTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException)
        {
            // Already rolled back by the server.
        }
    }

    internal static string Plural(int count, string one, string? many = null) =>
        string.Create(CultureInfo.CurrentCulture, $"{count:N0} {(count == 1 ? one : many ?? one + "s")}");
}
