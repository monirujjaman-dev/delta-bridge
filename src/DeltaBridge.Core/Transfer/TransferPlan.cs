using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Transfer;

/// <summary>What happens to rows already in a target table.</summary>
public enum ExistingRows
{
    /// <summary>Empty the target table first with TRUNCATE; foreign keys pointing at it are dropped for the load and added back after.</summary>
    Replace,

    /// <summary>Keep them and add the source rows.</summary>
    Append,
}

public sealed record TransferOptions
{
    public static TransferOptions Default { get; } = new();

    public ExistingRows ExistingRows { get; init; } = ExistingRows.Replace;

    /// <summary>How many tables are copied at the same time.</summary>
    public int MaxParallelTables { get; init; } = 4;

    /// <summary>Rows sent to the server per round trip.</summary>
    public int BatchSize { get; init; } = 50_000;

    /// <summary>Insert the source's identity values instead of generating new ones.</summary>
    public bool KeepIdentity { get; init; } = true;

    /// <summary>
    /// When a table is emptied and has at least <see cref="RebuildIndexesFromRows"/> rows to load,
    /// disable its non-unique nonclustered indexes during the load and rebuild them afterwards,
    /// which is faster than maintaining them row by row.
    /// </summary>
    public bool RebuildIndexes { get; init; } = true;

    public long RebuildIndexesFromRows { get; init; } = 100_000;

    /// <summary>Report progress every this many rows.</summary>
    public int ProgressEvery { get; init; } = 10_000;
}

/// <summary>A source column copied into a target column of the same name.</summary>
/// <param name="Expression">
/// What to select instead of the plain column, when the bulk copy cannot take it as is: text going
/// into a column with another collation, or a non-text value going into a text column.
/// </param>
public sealed record ColumnMapping(string Source, string Target, string? Expression = null);

/// <summary>How one table is copied, or why it cannot be.</summary>
/// <param name="Columns">Columns copied; target columns not listed get their default or NULL.</param>
/// <param name="OrderBy">The target's clustered key when the source has all its columns: rows are read in that order and the server is told so.</param>
/// <param name="IndexesToRebuild">Non-unique nonclustered indexes that may be disabled during a large load.</param>
/// <param name="Notes">Things worth knowing, e.g. a column that is not copied.</param>
/// <param name="Problem">Why the table cannot be copied; <c>null</c> when it can.</param>
public sealed record TableTransfer(
    ObjectName Name,
    IReadOnlyList<ColumnMapping> Columns,
    IReadOnlyList<IndexColumn> OrderBy,
    IReadOnlyList<string> IndexesToRebuild,
    bool HasIdentity,
    IReadOnlyList<string> Notes,
    string? Problem = null)
{
    /// <summary>Source row count from the catalog (fast, approximate); <c>null</c> until estimated.</summary>
    public long? EstimatedRows { get; init; }

    public bool CanCopy => Problem is null;
}

/// <summary>Every source table and how it would be copied to the target.</summary>
public sealed record TransferPlan(DatabaseInfo Source, DatabaseInfo Target, IReadOnlyList<TableTransfer> Tables)
{
    public long EstimatedRows => Tables.Where(t => t.CanCopy).Sum(t => t.EstimatedRows ?? 0);
}
