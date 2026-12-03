using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.DataCompare;

public enum DataCompareMode
{
    /// <summary>
    /// Rows are spread over chunks by a hash of their key, and each chunk's row count and summed row
    /// hashes are compared first. Only chunks that differ are read row by row.
    /// </summary>
    Fast,

    /// <summary>Every row's SHA-256 hash is read from both sides and compared.</summary>
    Exact,
}

public sealed record DataCompareOptions
{
    public static DataCompareOptions Default { get; } = new();

    public DataCompareMode Mode { get; init; } = DataCompareMode.Fast;

    /// <summary>About how many rows go into one chunk in <see cref="DataCompareMode.Fast"/> mode.</summary>
    public int ChunkSize { get; init; } = 10_000;

    /// <summary>How many tables are compared at the same time.</summary>
    public int MaxParallelTables { get; init; } = 4;

    /// <summary>
    /// Columns left out of the compare in every table, by name, such as <c>ModifiedAt</c>. Key columns
    /// are always compared.
    /// </summary>
    public IReadOnlyList<string> IgnoredColumns { get; init; } = [];
}

/// <summary>A column read from both sides. <see cref="Source"/> and <see cref="Target"/> share its name.</summary>
public sealed record CompareColumn(string Name, Column Source, Column Target, bool IsKey);

/// <summary>How one table's rows are matched and compared, or why they cannot be.</summary>
/// <param name="Key">Columns that identify a row: the target's primary key, or else a unique index.</param>
/// <param name="KeyName">The primary key or unique index the key comes from.</param>
/// <param name="Columns">Every compared column, key columns first.</param>
/// <param name="Notes">Things worth knowing, e.g. a column that is not compared.</param>
/// <param name="Problem">Why the table cannot be compared; <c>null</c> when it can.</param>
public sealed record TableCompare(
    ObjectName Name,
    IReadOnlyList<string> Key,
    string? KeyName,
    IReadOnlyList<CompareColumn> Columns,
    IReadOnlyList<string> Notes,
    string? Problem = null)
{
    /// <summary>The table is not in the target at all.</summary>
    public bool MissingInTarget { get; init; }

    /// <summary>Source row count from the catalog (fast, approximate).</summary>
    public long? EstimatedSourceRows { get; init; }

    public long? EstimatedTargetRows { get; init; }

    /// <summary>Other tables the target table's foreign keys point at: a sync writes those first.</summary>
    public IReadOnlyList<ObjectName> References { get; init; } = [];

    public bool CanCompare => Problem is null;

    public IEnumerable<CompareColumn> KeyColumns => Columns.Where(c => c.IsKey);

    /// <summary>Compared columns outside the key: what an update sets.</summary>
    public IEnumerable<CompareColumn> ValueColumns => Columns.Where(c => !c.IsKey);

    /// <summary>The target column that inserts must give values for explicitly.</summary>
    public bool HasIdentity => Columns.Any(c => c.Target.Identity is not null);
}

/// <summary>Every source table and how its rows would be compared with the target.</summary>
public sealed record DataComparePlan(DatabaseInfo Source, DatabaseInfo Target, IReadOnlyList<TableCompare> Tables);
