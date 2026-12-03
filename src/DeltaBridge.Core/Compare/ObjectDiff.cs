using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Compare;

public enum DiffStatus
{
    Equal,
    Different,
    OnlyInSource,
    OnlyInTarget,
}

public enum ChangeKind
{
    Added,
    Removed,
    Modified,
}

/// <summary>How risky applying a change to the target is. Ordered from safest to most dangerous.</summary>
public enum ChangeRisk
{
    None,

    /// <summary>The table must be rebuilt (copied into a new table); it is locked meanwhile.</summary>
    Rebuild,

    /// <summary>The change can fail on existing data, e.g. NULL to NOT NULL.</summary>
    MayFail,

    /// <summary>Data in the target will be lost, e.g. a dropped column or a narrowed type.</summary>
    DataLoss,
}

/// <summary>The part of an object a change applies to.</summary>
public enum ElementType
{
    /// <summary>The whole object: created, dropped, or a module whose definition changed.</summary>
    Object,
    Column,
    DataType,
    Nullability,
    Identity,
    Collation,
    Default,
    ComputedColumn,
    ColumnOrder,
    PrimaryKey,
    Index,
    ForeignKey,
    CheckConstraint,
}

/// <param name="Element">What changed, e.g. a column or index name; empty for the whole object.</param>
public sealed record Change(ChangeKind Kind, string Element, string Description, ChangeRisk Risk = ChangeRisk.None)
{
    public ElementType ElementType { get; init; }

    /// <summary>
    /// The element as the source has it (the desired state): a <see cref="Model.Column"/>,
    /// <see cref="Model.TableIndex"/>, <see cref="Model.ForeignKey"/> or <see cref="Model.CheckConstraint"/>.
    /// <c>null</c> when the element is removed or the change applies to the whole object.
    /// </summary>
    public object? SourceElement { get; init; }

    /// <summary>The element as the target has it today; <c>null</c> when it is added.</summary>
    public object? TargetElement { get; init; }
}

/// <summary>The comparison result for one object. Source is the desired state, target is what will change.</summary>
public sealed record ObjectDiff(
    ObjectName Name,
    SchemaObjectType Type,
    DiffStatus Status,
    IReadOnlyList<Change> Changes,
    ISchemaObject? Source,
    ISchemaObject? Target)
{
    public ChangeRisk Risk => Changes.Count == 0 ? ChangeRisk.None : Changes.Max(c => c.Risk);
}

public sealed record SchemaComparison(
    DatabaseInfo Source,
    DatabaseInfo Target,
    IReadOnlyList<ObjectDiff> Objects,
    SchemaCompareOptions Options)
{
    /// <summary>Wall-clock time for reading both databases and comparing them.</summary>
    public TimeSpan Elapsed { get; init; }

    public IEnumerable<ObjectDiff> Differences => Objects.Where(o => o.Status != DiffStatus.Equal);

    public bool AreIdentical => Objects.All(o => o.Status == DiffStatus.Equal);

    public int Count(DiffStatus status) => Objects.Count(o => o.Status == status);
}
