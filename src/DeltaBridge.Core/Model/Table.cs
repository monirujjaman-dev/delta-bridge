namespace DeltaBridge.Core.Model;

/// <summary>Any object that can be compared: a table or a programmable module.</summary>
public interface ISchemaObject
{
    ObjectName Name { get; }

    SchemaObjectType Type { get; }
}

public sealed record Table(
    ObjectName Name,
    IReadOnlyList<Column> Columns,
    IReadOnlyList<TableIndex> Indexes,
    IReadOnlyList<ForeignKey> ForeignKeys,
    IReadOnlyList<CheckConstraint> CheckConstraints) : ISchemaObject
{
    public SchemaObjectType Type => SchemaObjectType.Table;

    public TableIndex? PrimaryKey => Indexes.FirstOrDefault(i => i.IsPrimaryKey);
}

public sealed record Column(
    string Name,
    int Ordinal,
    SqlDataType DataType,
    bool IsNullable,
    IdentitySpec? Identity = null,
    string? Collation = null,
    ComputedSpec? Computed = null,
    DefaultConstraint? Default = null);

public sealed record IdentitySpec(long Seed, long Increment);

public sealed record ComputedSpec(string Definition, bool IsPersisted);

public sealed record DefaultConstraint(string Name, string Definition, bool IsSystemNamed);

public sealed record IndexColumn(string Name, bool IsDescending = false);

/// <summary>A rowstore index, primary key or unique constraint.</summary>
public sealed record TableIndex(
    string Name,
    bool IsClustered,
    bool IsUnique,
    bool IsPrimaryKey,
    bool IsUniqueConstraint,
    bool IsSystemNamed,
    IReadOnlyList<IndexColumn> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    string? Filter = null);

public sealed record ForeignKey(
    string Name,
    IReadOnlyList<string> Columns,
    ObjectName ReferencedTable,
    IReadOnlyList<string> ReferencedColumns,
    string OnDelete = "NO_ACTION",
    string OnUpdate = "NO_ACTION",
    bool IsDisabled = false,
    bool IsNotTrusted = false);

public sealed record CheckConstraint(string Name, string Definition, bool IsDisabled = false, bool IsSystemNamed = false);
