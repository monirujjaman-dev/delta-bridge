using System.Data;
using DeltaBridge.Core.Model;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.DataCompare;

/// <summary>
/// Puts a set of row keys into a temporary table on a connection, so rows can be read or changed by
/// joining to it. Scales to any number of keys, unlike an IN list or parameters.
/// </summary>
internal static class KeyTable
{
    /// <summary>Creates <paramref name="name"/> with the table's key columns (their own types and collations) and loads the keys.</summary>
    public static async Task CreateAsync(SqlConnection connection, SqlTransaction? transaction, TableCompare table, string name, IReadOnlyList<RowKey> keys, CancellationToken ct)
    {
        var columns = table.KeyColumns.ToList();
        var create = $"SELECT TOP (0) {string.Join(", ", columns.Select(c => SqlIdentifier.Quote(c.Name)))} INTO {name} FROM {table.Name.Quoted};";
        await using (var command = new SqlCommand(create, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        using var data = new DataTable();
        for (var i = 0; i < columns.Count; i++)
        {
            var type = keys.Count > 0 ? keys[0].Values[i].GetType() : typeof(object);
            data.Columns.Add(columns[i].Name, type);
        }

        foreach (var key in keys)
        {
            data.Rows.Add([.. key.Values]);
        }

        // SELECT INTO copies an identity property along with the column.
        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.KeepIdentity, transaction) { DestinationTableName = name, BulkCopyTimeout = 0 };
        for (var i = 0; i < columns.Count; i++)
        {
            bulk.ColumnMappings.Add(i, i);
        }

        await bulk.WriteToServerAsync(data, ct).ConfigureAwait(false);
    }

    /// <summary><c>t.[a] = k.[a] AND t.[b] = k.[b]</c></summary>
    public static string Join(TableCompare table, string left = "t", string right = "k") =>
        string.Join(" AND ", table.KeyColumns.Select(c => $"{left}.{SqlIdentifier.Quote(c.Name)} = {right}.{SqlIdentifier.Quote(c.Name)}"));

    /// <summary>Reads the compared columns of the rows with these keys, by key text.</summary>
    public static async Task<Dictionary<string, object?[]>> ReadRowsAsync(string connectionString, TableCompare table, Side side, IReadOnlyList<RowKey> keys, CancellationToken ct)
    {
        var rows = new Dictionary<string, object?[]>(StringComparer.Ordinal);
        if (keys.Count == 0)
        {
            return rows;
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await CreateAsync(connection, null, table, "#keys", keys, ct).ConfigureAwait(false);

        var select = $"""
            SELECT k.kt, {string.Join(", ", table.Columns.Select(c => "t." + SqlIdentifier.Quote(c.Name)))}
            FROM {table.Name.Quoted} AS t
            JOIN #keys AS x ON {Join(table, "t", "x")}
            CROSS APPLY (SELECT {RowHash.KeyText(table, side)} AS kt) AS k;
            DROP TABLE #keys;
            """;
        await using var command = new SqlCommand(select, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values = new object?[table.Columns.Count];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = reader.IsDBNull(i + 1) ? null : reader.GetValue(i + 1);
            }

            rows[reader.GetString(0)] = values;
        }

        return rows;
    }
}
