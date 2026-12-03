using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Compare;

/// <summary>
/// Compares two in-memory schema snapshots. The source is the desired state; the
/// target is the database that a sync would change. Pure and synchronous, so it is
/// fast and easy to unit test.
/// </summary>
public sealed class SchemaComparer
{
    private readonly SchemaCompareOptions _options;
    private readonly SqlNormalizer _normalizer;
    private readonly StringComparer _names;

    public SchemaComparer(SchemaCompareOptions? options = null)
    {
        _options = options ?? SchemaCompareOptions.Default;
        _normalizer = new SqlNormalizer(_options);
        _names = _options.CaseSensitiveIdentifiers ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    }

    public SchemaComparison Compare(DatabaseModel source, DatabaseModel target)
    {
        var results = new List<ObjectDiff>();

        if (_options.Types.HasFlag(ObjectTypeFilter.Tables))
        {
            results.AddRange(Match(source.Tables, target.Tables, CompareTable, DropTableChange));
        }

        var sourceModules = source.Modules.Where(m => _options.Types.Includes(m.Type));
        var targetModules = target.Modules.Where(m => _options.Types.Includes(m.Type));
        results.AddRange(Match(sourceModules, targetModules, CompareModule, _ => []));

        results.Sort((a, b) => a.Type != b.Type
            ? a.Type.CompareTo(b.Type)
            : string.Compare(a.Name.ToString(), b.Name.ToString(), StringComparison.OrdinalIgnoreCase));

        return new SchemaComparison(source.Info, target.Info, results, _options);
    }

    private IEnumerable<ObjectDiff> Match<T>(
        IEnumerable<T> source,
        IEnumerable<T> target,
        Func<T, T, IReadOnlyList<Change>> compare,
        Func<T, IReadOnlyList<Change>> dropChanges)
        where T : ISchemaObject
    {
        var comparer = _options.CaseSensitiveIdentifiers ? EqualityComparer<ObjectName>.Default : ObjectName.IgnoreCase;
        var targetByName = target.ToDictionary(t => t.Name, comparer);
        var seen = new HashSet<ObjectName>(comparer);

        foreach (var s in source)
        {
            seen.Add(s.Name);
            if (!targetByName.TryGetValue(s.Name, out var t))
            {
                yield return new ObjectDiff(s.Name, s.Type, DiffStatus.OnlyInSource,
                    [new Change(ChangeKind.Added, string.Empty, $"Create {s.Type.ToDisplayName().ToLowerInvariant()}")], s, null);
                continue;
            }

            var changes = compare(s, t);
            yield return new ObjectDiff(s.Name, s.Type, changes.Count == 0 ? DiffStatus.Equal : DiffStatus.Different, changes, s, t);
        }

        foreach (var t in targetByName.Values.Where(t => !seen.Contains(t.Name)))
        {
            IReadOnlyList<Change> changes = [new Change(ChangeKind.Removed, string.Empty, $"Drop {t.Type.ToDisplayName().ToLowerInvariant()}"), .. dropChanges(t)];
            yield return new ObjectDiff(t.Name, t.Type, DiffStatus.OnlyInTarget, changes, null, t);
        }
    }

    private static IReadOnlyList<Change> DropTableChange(Table table) =>
        [new Change(ChangeKind.Removed, string.Empty, "All rows in the table are deleted", ChangeRisk.DataLoss)];

    // ---------------------------------------------------------------- modules

    private IReadOnlyList<Change> CompareModule(SqlModule source, SqlModule target)
    {
        if (source.Type != target.Type)
        {
            return [new Change(ChangeKind.Modified, string.Empty,
                $"Type changes from {target.Type.ToDisplayName()} to {source.Type.ToDisplayName()} (drop and create)")];
        }

        if (source.IsEncrypted || target.IsEncrypted)
        {
            return source.IsEncrypted && target.IsEncrypted
                ? []
                : [new Change(ChangeKind.Modified, string.Empty, "Encrypted on one side only; definitions cannot be compared")];
        }

        return _normalizer.Normalize(source.Definition) == _normalizer.Normalize(target.Definition)
            ? []
            : [new Change(ChangeKind.Modified, string.Empty, "Definition changed")];
    }

    // ----------------------------------------------------------------- tables

    private IReadOnlyList<Change> CompareTable(Table source, Table target)
    {
        var changes = new List<Change>();
        CompareColumns(source, target, changes);
        CompareIndexes(source, target, changes);
        CompareForeignKeys(source, target, changes);
        CompareChecks(source, target, changes);
        return changes;
    }

    private void CompareColumns(Table source, Table target, List<Change> changes)
    {
        var targetColumns = target.Columns.ToDictionary(c => c.Name, _names);
        var sourceNames = new HashSet<string>(source.Columns.Select(c => c.Name), _names);

        foreach (var s in source.Columns)
        {
            if (!targetColumns.TryGetValue(s.Name, out var t))
            {
                var risk = !s.IsNullable && s.Default is null && s.Identity is null && s.Computed is null
                    ? ChangeRisk.MayFail // NOT NULL without a default fails when the table has rows
                    : ChangeRisk.None;
                changes.Add(new Change(ChangeKind.Added, s.Name, $"Add column {s.Name} {Describe(s)}", risk) { ElementType = ElementType.Column, SourceElement = s });
                continue;
            }

            CompareColumn(s, t, changes);
        }

        foreach (var t in target.Columns.Where(c => !sourceNames.Contains(c.Name)))
        {
            changes.Add(new Change(ChangeKind.Removed, t.Name, $"Drop column {t.Name} {t.DataType}", ChangeRisk.DataLoss) { ElementType = ElementType.Column, TargetElement = t });
        }

        if (!_options.IgnoreColumnOrder)
        {
            var sourceOrder = source.Columns.Where(c => targetColumns.ContainsKey(c.Name)).Select(c => c.Name);
            var targetOrder = target.Columns.Where(c => sourceNames.Contains(c.Name)).Select(c => c.Name);
            if (!sourceOrder.SequenceEqual(targetOrder, _names))
            {
                changes.Add(new Change(ChangeKind.Modified, string.Empty, "Column order changed", ChangeRisk.Rebuild) { ElementType = ElementType.ColumnOrder });
            }
        }
    }

    private void CompareColumn(Column s, Column t, List<Change> changes)
    {
        if (s.Computed is not null || t.Computed is not null)
        {
            if (s.Computed is null || t.Computed is null
                || s.Computed.IsPersisted != t.Computed.IsPersisted
                || !SameExpression(s.Computed.Definition, t.Computed.Definition))
            {
                changes.Add(new Change(ChangeKind.Modified, s.Name,
                    $"Computed column {s.Name}: {Describe(t)} → {Describe(s)}", ComputedChangeRisk(s, t))
                    { ElementType = ElementType.ComputedColumn, SourceElement = s, TargetElement = t });
            }

            return;
        }

        if (!SameType(s.DataType, t.DataType))
        {
            var risk = TypeChangeRisk(from: t.DataType, to: s.DataType);
            changes.Add(new Change(ChangeKind.Modified, s.Name, $"{s.Name}: {t.DataType} → {s.DataType}", risk) { ElementType = ElementType.DataType, SourceElement = s, TargetElement = t });
        }

        if (s.IsNullable != t.IsNullable)
        {
            var change = s.IsNullable
                ? new Change(ChangeKind.Modified, s.Name, $"{s.Name}: NOT NULL → NULL")
                : new Change(ChangeKind.Modified, s.Name, $"{s.Name}: NULL → NOT NULL (fails if NULLs exist)", ChangeRisk.MayFail);
            changes.Add(change with { ElementType = ElementType.Nullability, SourceElement = s, TargetElement = t });
        }

        if (s.Identity != t.Identity)
        {
            changes.Add(new Change(ChangeKind.Modified, s.Name,
                $"{s.Name}: identity {DescribeIdentity(t.Identity)} → {DescribeIdentity(s.Identity)}", ChangeRisk.Rebuild)
                { ElementType = ElementType.Identity, SourceElement = s, TargetElement = t });
        }

        if (s.Collation is not null && t.Collation is not null && !string.Equals(s.Collation, t.Collation, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(new Change(ChangeKind.Modified, s.Name, $"{s.Name}: collation {t.Collation} → {s.Collation}", ChangeRisk.MayFail)
                { ElementType = ElementType.Collation, SourceElement = s, TargetElement = t });
        }

        if (!SameDefault(s.Default, t.Default))
        {
            changes.Add(new Change(ChangeKind.Modified, s.Name,
                $"{s.Name}: default {t.Default?.Definition ?? "(none)"} → {s.Default?.Definition ?? "(none)"}")
                { ElementType = ElementType.Default, SourceElement = s, TargetElement = t });
        }
    }

    private void CompareIndexes(Table source, Table target, List<Change> changes)
    {
        // Primary keys are matched by role, not name: their names are often system-generated.
        var sPk = source.PrimaryKey;
        var tPk = target.PrimaryKey;
        if (sPk is not null && tPk is null)
        {
            changes.Add(new Change(ChangeKind.Added, sPk.Name, $"Add primary key {Columns(sPk)}") { ElementType = ElementType.PrimaryKey, SourceElement = sPk });
        }
        else if (sPk is null && tPk is not null)
        {
            changes.Add(new Change(ChangeKind.Removed, tPk.Name, $"Drop primary key {tPk.Name}") { ElementType = ElementType.PrimaryKey, TargetElement = tPk });
        }
        else if (sPk is not null && tPk is not null && !SameIndex(sPk, tPk, compareNames: !sPk.IsSystemNamed && !tPk.IsSystemNamed))
        {
            changes.Add(new Change(ChangeKind.Modified, sPk.Name, $"Primary key {Columns(tPk)} → {Columns(sPk)}")
                { ElementType = ElementType.PrimaryKey, SourceElement = sPk, TargetElement = tPk });
        }

        var targetIndexes = target.Indexes.Where(i => !i.IsPrimaryKey).ToDictionary(i => i.Name, _names);
        var sourceIndexNames = new HashSet<string>(source.Indexes.Select(i => i.Name), _names);

        foreach (var s in source.Indexes.Where(i => !i.IsPrimaryKey))
        {
            if (!targetIndexes.TryGetValue(s.Name, out var t))
            {
                changes.Add(new Change(ChangeKind.Added, s.Name, $"Add {DescribeIndex(s)} {s.Name} {Columns(s)}") { ElementType = ElementType.Index, SourceElement = s });
            }
            else if (!SameIndex(s, t, compareNames: false))
            {
                changes.Add(new Change(ChangeKind.Modified, s.Name, $"Index {s.Name}: {DescribeIndex(t)} {Columns(t)} → {DescribeIndex(s)} {Columns(s)}")
                    { ElementType = ElementType.Index, SourceElement = s, TargetElement = t });
            }
        }

        foreach (var t in targetIndexes.Values.Where(i => !sourceIndexNames.Contains(i.Name)))
        {
            changes.Add(new Change(ChangeKind.Removed, t.Name, $"Drop {DescribeIndex(t)} {t.Name}") { ElementType = ElementType.Index, TargetElement = t });
        }
    }

    private void CompareForeignKeys(Table source, Table target, List<Change> changes)
    {
        var targetKeys = target.ForeignKeys.ToDictionary(f => f.Name, _names);
        var sourceNames = new HashSet<string>(source.ForeignKeys.Select(f => f.Name), _names);

        foreach (var s in source.ForeignKeys)
        {
            if (!targetKeys.TryGetValue(s.Name, out var t))
            {
                changes.Add(new Change(ChangeKind.Added, s.Name, $"Add foreign key {s.Name} → {s.ReferencedTable}", ChangeRisk.MayFail)
                    { ElementType = ElementType.ForeignKey, SourceElement = s });
            }
            else if (!SameForeignKey(s, t))
            {
                changes.Add(new Change(ChangeKind.Modified, s.Name, $"Foreign key {s.Name} changed", ChangeRisk.MayFail)
                    { ElementType = ElementType.ForeignKey, SourceElement = s, TargetElement = t });
            }
        }

        foreach (var t in target.ForeignKeys.Where(f => !sourceNames.Contains(f.Name)))
        {
            changes.Add(new Change(ChangeKind.Removed, t.Name, $"Drop foreign key {t.Name}") { ElementType = ElementType.ForeignKey, TargetElement = t });
        }
    }

    private void CompareChecks(Table source, Table target, List<Change> changes)
    {
        // System-named checks are matched by their expression; named ones by name.
        var unmatchedTarget = target.CheckConstraints.ToList();
        foreach (var s in source.CheckConstraints)
        {
            var t = unmatchedTarget.FirstOrDefault(c =>
                s.IsSystemNamed || c.IsSystemNamed
                    ? SameExpression(c.Definition, s.Definition)
                    : _names.Equals(c.Name, s.Name));

            if (t is null)
            {
                changes.Add(new Change(ChangeKind.Added, s.Name, $"Add check {s.Definition}", ChangeRisk.MayFail) { ElementType = ElementType.CheckConstraint, SourceElement = s });
                continue;
            }

            unmatchedTarget.Remove(t);
            if (!SameExpression(s.Definition, t.Definition) || s.IsDisabled != t.IsDisabled)
            {
                changes.Add(new Change(ChangeKind.Modified, s.Name, $"Check {s.Name}: {t.Definition} → {s.Definition}", ChangeRisk.MayFail)
                    { ElementType = ElementType.CheckConstraint, SourceElement = s, TargetElement = t });
            }
        }

        changes.AddRange(unmatchedTarget.Select(t => new Change(ChangeKind.Removed, t.Name, $"Drop check {t.Name}") { ElementType = ElementType.CheckConstraint, TargetElement = t }));
    }

    // ---------------------------------------------------------------- helpers

    private bool SameExpression(string? a, string? b) => _normalizer.Normalize(a) == _normalizer.Normalize(b);

    private bool SameDefault(DefaultConstraint? s, DefaultConstraint? t)
    {
        if (s is null || t is null)
        {
            return s is null && t is null;
        }

        var compareNames = !s.IsSystemNamed && !t.IsSystemNamed;
        return SameExpression(s.Definition, t.Definition) && (!compareNames || _names.Equals(s.Name, t.Name));
    }

    private bool SameIndex(TableIndex s, TableIndex t, bool compareNames) =>
        (!compareNames || _names.Equals(s.Name, t.Name))
        && s.IsClustered == t.IsClustered
        && s.IsUnique == t.IsUnique
        && s.IsUniqueConstraint == t.IsUniqueConstraint
        && s.KeyColumns.Count == t.KeyColumns.Count
        && s.KeyColumns.Zip(t.KeyColumns).All(p => _names.Equals(p.First.Name, p.Second.Name) && p.First.IsDescending == p.Second.IsDescending)
        && new HashSet<string>(s.IncludedColumns, _names).SetEquals(t.IncludedColumns)
        && SameExpression(s.Filter, t.Filter);

    private bool SameForeignKey(ForeignKey s, ForeignKey t) =>
        ObjectName.IgnoreCase.Equals(s.ReferencedTable, t.ReferencedTable)
        && s.Columns.SequenceEqual(t.Columns, _names)
        && s.ReferencedColumns.SequenceEqual(t.ReferencedColumns, _names)
        && s.OnDelete == t.OnDelete
        && s.OnUpdate == t.OnUpdate
        && s.IsDisabled == t.IsDisabled;

    private static bool SameType(SqlDataType a, SqlDataType b) =>
        string.Equals(SqlTypeFormatter.Format(a), SqlTypeFormatter.Format(b), StringComparison.OrdinalIgnoreCase);

    private static readonly string[] IntegerWidths = ["tinyint", "smallint", "int", "bigint"];

    /// <summary>Widening a type keeps all existing values; anything else may truncate or fail.</summary>
    internal static ChangeRisk TypeChangeRisk(SqlDataType from, SqlDataType to)
    {
        var f = from.Name.ToLowerInvariant();
        var t = to.Name.ToLowerInvariant();

        if (Array.IndexOf(IntegerWidths, f) is var fi and >= 0 && Array.IndexOf(IntegerWidths, t) is var ti and >= 0)
        {
            return ti >= fi ? ChangeRisk.None : ChangeRisk.DataLoss;
        }

        if (f == t && (f is "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary"))
        {
            var widened = to.MaxLength == -1 || (from.MaxLength != -1 && to.MaxLength >= from.MaxLength);
            return widened ? ChangeRisk.None : ChangeRisk.DataLoss;
        }

        if ((f is "varchar" && t is "nvarchar") || (f is "char" && t is "nchar"))
        {
            var widened = to.MaxLength == -1 || (from.MaxLength != -1 && to.MaxLength >= from.MaxLength * 2);
            return widened ? ChangeRisk.None : ChangeRisk.DataLoss;
        }

        if (f == t && f is "decimal" or "numeric")
        {
            var keepsDigits = to.Scale >= from.Scale && to.Precision - to.Scale >= from.Precision - from.Scale;
            return keepsDigits ? ChangeRisk.None : ChangeRisk.DataLoss;
        }

        if (f == t && f is "datetime2" or "datetimeoffset" or "time")
        {
            return to.Scale >= from.Scale ? ChangeRisk.None : ChangeRisk.DataLoss;
        }

        return ChangeRisk.DataLoss;
    }

    /// <summary>
    /// Computed columns are dropped and added again. Values are only lost when a stored column
    /// becomes computed; a computed column that becomes stored starts out NULL or with its default.
    /// </summary>
    private static ChangeRisk ComputedChangeRisk(Column source, Column target) =>
        target.Computed is null ? ChangeRisk.DataLoss
        : source.Computed is null && !source.IsNullable && source.Default is null ? ChangeRisk.MayFail
        : ChangeRisk.None;

    private static string Describe(Column c) =>
        c.Computed is not null
            ? $"AS {c.Computed.Definition}{(c.Computed.IsPersisted ? " PERSISTED" : string.Empty)}"
            : $"{c.DataType} {(c.IsNullable ? "NULL" : "NOT NULL")}{(c.Default is null ? string.Empty : $" DEFAULT {c.Default.Definition}")}";

    private static string DescribeIdentity(IdentitySpec? identity) =>
        identity is null ? "(none)" : $"({identity.Seed}, {identity.Increment})";

    private static string DescribeIndex(TableIndex i) =>
        (i.IsUniqueConstraint ? "unique constraint" : i.IsUnique ? "unique index" : "index")
        + (i.IsClustered ? " (clustered)" : string.Empty);

    private static string Columns(TableIndex i) =>
        "(" + string.Join(", ", i.KeyColumns.Select(c => c.IsDescending ? $"{c.Name} DESC" : c.Name)) + ")"
        + (i.IncludedColumns.Count > 0 ? $" INCLUDE ({string.Join(", ", i.IncludedColumns)})" : string.Empty);
}
