using System.Diagnostics;
using System.Globalization;
using System.Text;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;
using DeltaBridge.Core.Sync;
using DeltaBridge.Core.Transfer;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.DataCompare;

/// <summary>Which kinds of difference a data sync fixes.</summary>
public sealed record DataSyncOptions
{
    public static DataSyncOptions Default { get; } = new();

    /// <summary>Insert rows that are only in the source.</summary>
    public bool Insert { get; init; } = true;

    /// <summary>Update rows whose values differ.</summary>
    public bool Update { get; init; } = true;

    /// <summary>Delete rows that are only in the target. Off by default: it removes data.</summary>
    public bool Delete { get; init; }
}

public sealed record TableSyncResult(ObjectName Table, long Inserted, long Updated, long Deleted);

/// <param name="FailedTable">The table being changed when the sync failed.</param>
public sealed record DataSyncResult(bool Succeeded, TimeSpan Elapsed, IReadOnlyList<TableSyncResult> Tables, string? Error = null, ObjectName? FailedTable = null)
{
    public long Inserted => Tables.Sum(t => t.Inserted);

    public long Updated => Tables.Sum(t => t.Updated);

    public long Deleted => Tables.Sum(t => t.Deleted);
}

/// <summary>
/// Makes target rows match the source for compared tables, using the keys a compare found.
/// <para>
/// <see cref="SyncAsync"/> works in bulk: the needed source rows are streamed into a staging table on
/// the target with <see cref="SqlBulkCopy"/>, then applied with one DELETE, UPDATE and INSERT per table.
/// Everything runs in one transaction, so a failure leaves the target as it was. Deletes go child tables
/// first, inserts and updates parent tables first, following the target's foreign keys.
/// </para>
/// <para>
/// <see cref="ScriptAsync"/> writes the same changes as plain statements with literal values, to review
/// or run elsewhere.
/// </para>
/// </summary>
public sealed class DataSyncService
{
    private const int StatementsPerBatch = 500;
    private const int RowsPerInsert = 200;
    private const int KeysPerRead = 20_000;

    public async Task<DataSyncResult> SyncAsync(
        string sourceConnectionString,
        string targetConnectionString,
        IReadOnlyList<TableDataResult> tables,
        DataSyncOptions options,
        IProgress<TransferLogEntry>? log = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        void Log(LogLevel level, string text) => log?.Report(new TransferLogEntry(DateTimeOffset.Now, level, text));

        var ordered = Order(tables.Where(t => t.State == DataTableState.Different).ToList());
        var counts = ordered.ToDictionary(t => t.Table.Name, t => new TableSyncResult(t.Table.Name, 0, 0, 0), ObjectName.IgnoreCase);

        await using var target = new SqlConnection(targetConnectionString);
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DataTransferService.ExecuteAsync(target, null, SyncScript.SessionSettings, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        ObjectName? current = null;
        try
        {
            if (options.Delete)
            {
                foreach (var table in Enumerable.Reverse(ordered).Where(t => t.TargetOnly.Count > 0))
                {
                    current = table.Table.Name;
                    var deleted = await DeleteAsync(target, transaction, table, cancellationToken).ConfigureAwait(false);
                    counts[table.Table.Name] = counts[table.Table.Name] with { Deleted = deleted };
                    Log(LogLevel.Info, Count(table.Table.Name, deleted, "deleted"));
                }
            }

            foreach (var table in ordered)
            {
                current = table.Table.Name;
                var (inserted, updated) = await UpsertAsync(sourceConnectionString, target, transaction, table, options, cancellationToken).ConfigureAwait(false);
                if (inserted + updated > 0)
                {
                    counts[table.Table.Name] = counts[table.Table.Name] with { Inserted = inserted, Updated = updated };
                    Log(LogLevel.Info, string.Create(CultureInfo.CurrentCulture, $"{table.Table.Name}: {inserted:N0} inserted, {updated:N0} updated."));
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            var result = new DataSyncResult(true, stopwatch.Elapsed, [.. ordered.Select(t => counts[t.Table.Name])]);
            Log(LogLevel.Success, string.Create(CultureInfo.CurrentCulture,
                $"Sync committed in {stopwatch.Elapsed.TotalSeconds:0.0} s: {result.Inserted:N0} inserted, {result.Updated:N0} updated, {result.Deleted:N0} deleted."));
            return result;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or OperationCanceledException)
        {
            await DataTransferService.RollBackAsync(transaction).ConfigureAwait(false);
            var error = ex is OperationCanceledException ? "Cancelled." : ex.Message;
            Log(LogLevel.Error, $"Sync failed{(current is null ? string.Empty : $" on {current}")} and was rolled back: {error}");
            return new DataSyncResult(false, stopwatch.Elapsed, [.. ordered.Select(t => new TableSyncResult(t.Table.Name, 0, 0, 0))], error, current);
        }
    }

    private static async Task<long> DeleteAsync(SqlConnection target, SqlTransaction transaction, TableDataResult table, CancellationToken ct)
    {
        await KeyTable.CreateAsync(target, transaction, table.Table, "#delete", table.TargetOnly, ct).ConfigureAwait(false);
        return await ScalarAsync(target, transaction, $"""
            DECLARE @n BIGINT;
            DELETE t FROM {table.Table.Name.Quoted} AS t JOIN #delete AS k ON {KeyTable.Join(table.Table)};
            SET @n = @@ROWCOUNT;
            DROP TABLE #delete;
            SELECT @n;
            """, ct).ConfigureAwait(false);
    }

    /// <summary>Streams the source rows to insert or update into <c>#stage</c> on the target, then applies them.</summary>
    private static async Task<(long Inserted, long Updated)> UpsertAsync(
        string sourceConnectionString, SqlConnection target, SqlTransaction transaction, TableDataResult table, DataSyncOptions options, CancellationToken ct)
    {
        var plan = table.Table;
        var update = options.Update && table.Different.Count > 0 && plan.ValueColumns.Any();
        var insert = options.Insert && table.SourceOnly.Count > 0;
        if (!update && !insert)
        {
            return (0, 0);
        }

        var keys = (update ? table.Different : []).Concat(insert ? table.SourceOnly : []).ToList();
        var columns = plan.Columns.Select(c => SqlIdentifier.Quote(c.Name)).ToList();
        var name = plan.Name.Quoted;

        await DataTransferService.ExecuteAsync(target, transaction, $"SELECT TOP (0) {string.Join(", ", columns)} INTO #stage FROM {name};", ct).ConfigureAwait(false);

        await using (var source = new SqlConnection(sourceConnectionString))
        {
            await source.OpenAsync(ct).ConfigureAwait(false);
            await KeyTable.CreateAsync(source, null, plan, "#keys", keys, ct).ConfigureAwait(false);
            var select = $"""
                SELECT {string.Join(", ", plan.Columns.Select(c => $"{TransferPlanner.Expression(c.Source, c.Target, "t") ?? "t." + SqlIdentifier.Quote(c.Name)} AS {SqlIdentifier.Quote(c.Name)}"))}
                FROM {name} AS t
                JOIN #keys AS k ON {KeyTable.Join(plan)};
                """;
            await using var command = new SqlCommand(select, source) { CommandTimeout = 0 };
            await using var rows = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            using var bulk = new SqlBulkCopy(target, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls, transaction)
            {
                DestinationTableName = "#stage",
                BulkCopyTimeout = 0,
                EnableStreaming = true,
            };
            foreach (var column in plan.Columns)
            {
                bulk.ColumnMappings.Add(column.Name, column.Name);
            }

            await bulk.WriteToServerAsync(rows, ct).ConfigureAwait(false);
        }

        var sql = new StringBuilder("DECLARE @updated BIGINT = 0, @inserted BIGINT = 0;\n");
        if (update)
        {
            sql.AppendLine(CultureInfo.InvariantCulture,
                $"UPDATE t SET {string.Join(", ", plan.ValueColumns.Select(c => $"{SqlIdentifier.Quote(c.Name)} = s.{SqlIdentifier.Quote(c.Name)}"))} FROM {name} AS t JOIN #stage AS s ON {KeyTable.Join(plan, "t", "s")};");
            sql.AppendLine("SET @updated = @@ROWCOUNT;");
        }

        if (insert)
        {
            var identity = plan.HasIdentity;
            if (identity)
            {
                sql.AppendLine(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {name} ON;");
            }

            sql.AppendLine(CultureInfo.InvariantCulture,
                $"INSERT INTO {name} ({string.Join(", ", columns)}) SELECT {string.Join(", ", columns.Select(c => "s." + c))} FROM #stage AS s WHERE NOT EXISTS (SELECT 1 FROM {name} AS t WHERE {KeyTable.Join(plan, "t", "s")});");
            sql.AppendLine("SET @inserted = @@ROWCOUNT;");
            if (identity)
            {
                sql.AppendLine(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {name} OFF;");
            }
        }

        sql.AppendLine("DROP TABLE #stage;");
        sql.AppendLine("SELECT @inserted, @updated;");

        await using var apply = new SqlCommand(sql.ToString(), target, transaction) { CommandTimeout = 0 };
        await using var result = await apply.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await result.ReadAsync(ct).ConfigureAwait(false);
        return (result.GetInt64(0), result.GetInt64(1));
    }

    /// <summary>The same changes as a reviewable script of literal statements, in one transaction.</summary>
    public async Task<SyncScript> ScriptAsync(
        string sourceConnectionString,
        string targetConnectionString,
        DataCompareResult compare,
        IReadOnlyList<TableDataResult> tables,
        DataSyncOptions options,
        CancellationToken cancellationToken = default)
    {
        var ordered = Order(tables.Where(t => t.State == DataTableState.Different).ToList());
        var steps = new List<SyncStep>();

        if (options.Delete)
        {
            foreach (var table in Enumerable.Reverse(ordered).Where(t => t.TargetOnly.Count > 0))
            {
                var statements = table.TargetOnly.Select(k => $"DELETE FROM {table.Table.Name.Quoted} WHERE {KeyPredicate(table.Table, k)};");
                steps.Add(Step($"Delete {Rows(table.TargetOnly.Count)} from {table.Table.Name}", table.Table.Name, statements));
            }
        }

        foreach (var table in ordered)
        {
            var plan = table.Table;
            if (options.Update && table.Different.Count > 0 && plan.ValueColumns.Any())
            {
                var statements = new List<string>();
                foreach (var chunk in table.Different.Chunk(KeysPerRead))
                {
                    var sourceTask = KeyTable.ReadRowsAsync(sourceConnectionString, plan, Side.Source, chunk, cancellationToken);
                    var targetTask = KeyTable.ReadRowsAsync(targetConnectionString, plan, Side.Target, chunk, cancellationToken);
                    var source = await sourceTask.ConfigureAwait(false);
                    var target = await targetTask.ConfigureAwait(false);
                    foreach (var key in chunk)
                    {
                        if (!source.TryGetValue(key.Text, out var from) || !target.TryGetValue(key.Text, out var to))
                        {
                            continue; // changed since the compare
                        }

                        var changed = Enumerable.Range(0, plan.Columns.Count).Where(i => !plan.Columns[i].IsKey && !DataValue.AreEqual(from[i], to[i])).ToList();
                        if (changed.Count == 0)
                        {
                            // Equal to .NET but not to the hash, e.g. trailing spaces: set every value.
                            changed = [.. Enumerable.Range(0, plan.Columns.Count).Where(i => !plan.Columns[i].IsKey)];
                        }

                        statements.Add($"UPDATE {plan.Name.Quoted} SET {string.Join(", ", changed.Select(i => $"{SqlIdentifier.Quote(plan.Columns[i].Name)} = {SqlLiteral.Format(from[i], plan.Columns[i].Target.DataType)}"))} WHERE {KeyPredicate(plan, key)};");
                    }
                }

                steps.Add(Step($"Update {Rows(statements.Count)} in {plan.Name}", plan.Name, statements));
            }

            if (options.Insert && table.SourceOnly.Count > 0)
            {
                var values = new List<string>();
                foreach (var chunk in table.SourceOnly.Chunk(KeysPerRead))
                {
                    var source = await KeyTable.ReadRowsAsync(sourceConnectionString, plan, Side.Source, chunk, cancellationToken).ConfigureAwait(false);
                    values.AddRange(chunk.Where(k => source.ContainsKey(k.Text)).Select(k =>
                        "(" + string.Join(", ", source[k.Text].Select((v, i) => SqlLiteral.Format(v, plan.Columns[i].Target.DataType))) + ")"));
                }

                var head = $"INSERT INTO {plan.Name.Quoted} ({string.Join(", ", plan.Columns.Select(c => SqlIdentifier.Quote(c.Name)))}) VALUES";
                var statements = values.Chunk(RowsPerInsert).Select(rows => head + Environment.NewLine + "    " + string.Join("," + Environment.NewLine + "    ", rows) + ";");
                var step = Step($"Insert {Rows(values.Count)} into {plan.Name}", plan.Name, statements);
                if (plan.HasIdentity)
                {
                    step = step with
                    {
                        Batches = [.. step.Batches.Select(b => $"SET IDENTITY_INSERT {plan.Name.Quoted} ON;{Environment.NewLine}{b}{Environment.NewLine}SET IDENTITY_INSERT {plan.Name.Quoted} OFF;")],
                    };
                }

                steps.Add(step);
            }
        }

        var warnings = options.Delete && ordered.Any(t => t.TargetOnly.Count > 0)
            ? new[] { new SyncWarning(WarningLevel.DataLoss, null, "Rows are deleted", $"{Rows(ordered.Sum(t => t.TargetOnly.Count))} only in the target {(ordered.Sum(t => t.TargetOnly.Count) == 1 ? "is" : "are")} deleted.") }
            : [];
        return new SyncScript(compare.Source, compare.Target, steps, warnings) { Title = "DeltaBridge data sync script", FileKind = "data_sync" };
    }

    private static SyncStep Step(string title, ObjectName table, IEnumerable<string> statements) =>
        new(title, table, SchemaObjectType.Table, [.. statements.Chunk(StatementsPerBatch).Select(c => string.Join(Environment.NewLine, c))]);

    private static string KeyPredicate(TableCompare table, RowKey key) =>
        string.Join(" AND ", table.KeyColumns.Select((c, i) => $"{SqlIdentifier.Quote(c.Name)} = {SqlLiteral.Format(key.Values[i], c.Target.DataType)}"));

    private static string Rows(int count) => string.Create(CultureInfo.CurrentCulture, $"{count:N0} {(count == 1 ? "row" : "rows")}");

    private static string Count(ObjectName table, long rows, string what) => string.Create(CultureInfo.CurrentCulture, $"{table}: {rows:N0} {what}.");

    /// <summary>Parents before the tables that reference them; tables in a cycle keep their order.</summary>
    internal static List<TableDataResult> Order(IReadOnlyList<TableDataResult> tables)
    {
        var byName = tables.ToDictionary(t => t.Table.Name, ObjectName.IgnoreCase);
        var ordered = new List<TableDataResult>();
        var state = new Dictionary<ObjectName, bool>(ObjectName.IgnoreCase); // false: visiting, true: done

        void Visit(TableDataResult table)
        {
            if (state.ContainsKey(table.Table.Name))
            {
                return;
            }

            state[table.Table.Name] = false;
            foreach (var parent in table.Table.References)
            {
                if (byName.TryGetValue(parent, out var p))
                {
                    Visit(p);
                }
            }

            state[table.Table.Name] = true;
            ordered.Add(table);
        }

        foreach (var table in tables.OrderBy(t => t.Table.Name.ToString(), StringComparer.OrdinalIgnoreCase))
        {
            Visit(table);
        }

        return ordered;
    }

    private static async Task<long> ScalarAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }
}
