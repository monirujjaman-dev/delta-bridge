using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.DataCompare;

/// <summary>
/// Matches source tables to the target by name and decides how rows are matched (the key) and which
/// columns are compared. Pure, so it is easy to test.
/// </summary>
public static class DataComparePlanner
{
    public static DataComparePlan Plan(DatabaseModel source, DatabaseModel target, DataCompareOptions? options = null)
    {
        options ??= DataCompareOptions.Default;
        var ignored = new HashSet<string>(options.IgnoredColumns, StringComparer.OrdinalIgnoreCase);
        var targetTables = target.Tables.ToDictionary(t => t.Name, ObjectName.IgnoreCase);
        var tables = source.Tables
            .OrderBy(t => t.Name.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(s => targetTables.TryGetValue(s.Name, out var t)
                ? PlanTable(s, t, ignored)
                : new TableCompare(s.Name, [], null, [], [], "Not in the target. Create it with a schema sync, or copy it with Data transfer.") { MissingInTarget = true })
            .ToList();
        return new DataComparePlan(source.Info, target.Info, tables);
    }

    private static TableCompare PlanTable(Table source, Table target, HashSet<string> ignored)
    {
        var sourceColumns = source.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();

        var (key, keyName) = ChooseKey(target, sourceColumns);
        if (key is null)
        {
            return new TableCompare(target.Name, [], null, [], notes,
                "No primary key or unique index that both tables can use, so rows cannot be matched.");
        }

        var columns = new List<CompareColumn>();
        foreach (var name in key)
        {
            var to = target.Columns.First(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            columns.Add(new CompareColumn(to.Name, sourceColumns[name], to, IsKey: true));
        }

        var isKey = new HashSet<string>(key, StringComparer.OrdinalIgnoreCase);
        foreach (var to in target.Columns.OrderBy(c => c.Ordinal).Where(c => !isKey.Contains(c.Name)))
        {
            if (ignored.Contains(to.Name))
            {
                notes.Add($"{to.Name} is ignored.");
            }
            else if (!sourceColumns.TryGetValue(to.Name, out var from))
            {
                notes.Add($"{to.Name} is only in the target and is not compared" +
                    (to.IsNullable || to.Default is not null || to.Identity is not null || to.Computed is not null ? "." : "; inserted rows need a value for it, so inserts fail."));
            }
            else if ((Skip(from) ?? Skip(to)) is { } reason)
            {
                notes.Add($"{to.Name} is not compared: {reason}.");
            }
            else if (to.Identity is not null)
            {
                // An identity column outside the key cannot be updated; comparing it would report rows the sync cannot fix.
                notes.Add($"{to.Name} is an identity column outside the key and is not compared.");
            }
            else
            {
                columns.Add(new CompareColumn(to.Name, from, to, IsKey: false));
                if (!SqlTypeFormatter.Format(from.DataType).Equals(SqlTypeFormatter.Format(to.DataType), StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add($"{to.Name} is {from.DataType} in the source and {to.DataType} in the target; values are compared as {to.DataType}.");
                }
            }
        }

        var targetNames = new HashSet<string>(target.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        notes.AddRange(source.Columns.Where(c => !targetNames.Contains(c.Name)).Select(c => $"{c.Name} is only in the source and is not compared."));

        return new TableCompare(target.Name, key, keyName, columns, notes)
        {
            References = [.. target.ForeignKeys.Select(k => k.ReferencedTable).Where(r => !ObjectName.IgnoreCase.Equals(r, target.Name)).Distinct(ObjectName.IgnoreCase)],
        };
    }

    /// <summary>
    /// The target's primary key when the source has all its columns, or else the first unique index
    /// (no filter, NOT NULL columns) that works on both sides.
    /// </summary>
    private static (IReadOnlyList<string>? Key, string? Name) ChooseKey(Table target, Dictionary<string, Column> sourceColumns)
    {
        var candidates = target.Indexes
            .Where(i => i.IsPrimaryKey || (i.IsUnique && i.Filter is null))
            .OrderByDescending(i => i.IsPrimaryKey)
            .ThenByDescending(i => i.IsUniqueConstraint)
            .ThenBy(i => i.KeyColumns.Count);
        foreach (var index in candidates)
        {
            var usable = index.KeyColumns.All(k =>
                target.Columns.FirstOrDefault(c => string.Equals(c.Name, k.Name, StringComparison.OrdinalIgnoreCase)) is { } to &&
                sourceColumns.TryGetValue(k.Name, out var from) &&
                to.Computed is null && Skip(to) is null && Skip(from) is null &&
                (index.IsPrimaryKey || (!to.IsNullable && !from.IsNullable)));
            if (usable)
            {
                return ([.. index.KeyColumns.Select(k => target.Columns.First(c => string.Equals(c.Name, k.Name, StringComparison.OrdinalIgnoreCase)).Name)], index.Name);
            }
        }

        return (null, null);
    }

    /// <summary>Why a column cannot be compared, or <c>null</c> when it can.</summary>
    private static string? Skip(Column column)
    {
        if (column.Computed is not null)
        {
            return "it is computed";
        }

        return RowHash.KindOf(column.DataType) switch
        {
            ValueKind.RowVersion => "rowversion values differ between databases by design",
            ValueKind.Clr => $"{column.DataType.Name} values are not supported yet",
            _ => null,
        };
    }
}
