using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Compare;

public sealed record SchemaCompareOptions
{
    public static SchemaCompareOptions Default { get; } = new();

    /// <summary>Object types to compare. Others are not read from either database.</summary>
    public ObjectTypeFilter Types { get; init; } = ObjectTypeFilter.All;

    /// <summary>Treat module definitions that differ only in spacing and line breaks as equal.</summary>
    public bool IgnoreWhitespace { get; init; } = true;

    /// <summary>Treat module definitions that differ only in comments as equal.</summary>
    public bool IgnoreComments { get; init; } = true;

    /// <summary>Ignore column position; only names and definitions matter.</summary>
    public bool IgnoreColumnOrder { get; init; } = true;

    /// <summary>Compare identifiers case-sensitively (for databases with a case-sensitive collation).</summary>
    public bool CaseSensitiveIdentifiers { get; init; }
}
