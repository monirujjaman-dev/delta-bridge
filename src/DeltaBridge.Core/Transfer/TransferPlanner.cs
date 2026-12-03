using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Transfer;

/// <summary>
/// Matches source tables and columns to the target by name. Pure, so it is easy to test.
/// Columns that cannot be written (computed, rowversion) are left out; a target column that is
/// NOT NULL with no default and no source column makes the table impossible to copy.
/// </summary>
public static class TransferPlanner
{
    public static TransferPlan Plan(DatabaseModel source, DatabaseModel target)
    {
        var targetTables = target.Tables.ToDictionary(t => t.Name, ObjectName.IgnoreCase);
        var tables = source.Tables
            .OrderBy(t => t.Name.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(s => targetTables.TryGetValue(s.Name, out var t)
                ? PlanTable(s, t)
                : new TableTransfer(s.Name, [], [], [], false, [], "Not in the target. Create it with a schema sync first."))
            .ToList();
        return new TransferPlan(source.Info, target.Info, tables);
    }

    private static TableTransfer PlanTable(Table source, Table target)
    {
        var sourceColumns = source.Columns.Where(IsReadable).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var columns = new List<ColumnMapping>();
        var notes = new List<string>();
        string? problem = null;

        foreach (var column in target.Columns.OrderBy(c => c.Ordinal))
        {
            if (!IsWritable(column))
            {
                continue;
            }

            if (!sourceColumns.TryGetValue(column.Name, out var from))
            {
                if (column.IsNullable || column.Default is not null || column.Identity is not null)
                {
                    notes.Add($"{column.Name} is not in the source; it gets {(column.Identity is not null ? "new identity values" : column.Default is not null ? "its default" : "NULL")}.");
                }
                else
                {
                    problem ??= $"Target column {column.Name} is NOT NULL, has no default, and is not in the source.";
                }

                continue;
            }

            columns.Add(new ColumnMapping(from.Name, column.Name, Expression(from, column)));
            if (!SqlTypeFormatter.Format(from.DataType).Equals(SqlTypeFormatter.Format(column.DataType), StringComparison.OrdinalIgnoreCase))
            {
                var risky = SchemaComparer.TypeChangeRisk(from: from.DataType, to: column.DataType) != ChangeRisk.None;
                notes.Add($"{column.Name} is converted from {from.DataType} to {column.DataType}{(risky ? "; values that do not fit fail the table" : string.Empty)}.");
            }

            if (from.IsNullable && !column.IsNullable)
            {
                notes.Add($"{column.Name} is NULL-able in the source but NOT NULL in the target; a NULL fails the table.");
            }
        }

        var mapped = new HashSet<string>(columns.Select(c => c.Target), StringComparer.OrdinalIgnoreCase);
        notes.AddRange(source.Columns.Where(c => IsReadable(c) && !target.Columns.Any(t => string.Equals(t.Name, c.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(c => $"{c.Name} is not in the target and is not copied."));

        if (columns.Count == 0)
        {
            problem ??= "No column exists in both tables.";
        }

        var clustered = target.Indexes.FirstOrDefault(i => i.IsClustered);
        IReadOnlyList<IndexColumn> orderBy = clustered is not null && clustered.KeyColumns.All(k => mapped.Contains(k.Name)) ? clustered.KeyColumns : [];
        var hasIdentity = target.Columns.Any(c => c.Identity is not null && mapped.Contains(c.Name));
        var rebuild = target.Indexes.Where(i => !i.IsClustered && !i.IsUnique && !i.IsPrimaryKey).Select(i => i.Name).ToList();

        return new TableTransfer(target.Name, columns, orderBy, rebuild, hasIdentity, notes, problem);
    }

    /// <summary>
    /// SqlBulkCopy refuses text whose collation's locale differs from the target column's, so such
    /// values are converted on the source. Never to the target's length: a plain CAST would cut
    /// long values silently, while the bulk copy reports them.
    /// </summary>
    internal static string? Expression(Column from, Column to, string? alias = null)
    {
        var column = alias is null ? SqlIdentifier.Quote(from.Name) : $"{alias}.{SqlIdentifier.Quote(from.Name)}";

        // SqlBulkCopy reads a SqlDataReader's values as their own SQL type and will not turn, say,
        // money into decimal. Same-type changes of length or precision it handles, and checks.
        if (!IsText(to.DataType) && !IsText(from.DataType) && !from.DataType.IsUserDefined && !to.DataType.IsUserDefined &&
            !string.Equals(from.DataType.Name, to.DataType.Name, StringComparison.OrdinalIgnoreCase))
        {
            return $"CONVERT({SqlTypeFormatter.Format(to.DataType)}, {column})";
        }

        if (!IsText(to.DataType) || to.Collation is null)
        {
            return null;
        }

        if (!IsText(from.DataType))
        {
            var type = to.DataType.Name.ToLowerInvariant() is "char" or "varchar" or "text" ? "VARCHAR(MAX)" : "NVARCHAR(MAX)";
            return $"CAST({column} AS {type}) COLLATE {to.Collation}";
        }

        return string.Equals(from.Collation, to.Collation, StringComparison.OrdinalIgnoreCase) ? null : $"{column} COLLATE {to.Collation}";
    }

    private static bool IsText(SqlDataType type) =>
        !type.IsUserDefined && type.Name.ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext";

    private static bool IsReadable(Column column) => !IsRowVersion(column.DataType);

    private static bool IsWritable(Column column) => column.Computed is null && !IsRowVersion(column.DataType);

    private static bool IsRowVersion(SqlDataType type) =>
        !type.IsUserDefined && type.Name.ToLowerInvariant() is "timestamp" or "rowversion";
}
