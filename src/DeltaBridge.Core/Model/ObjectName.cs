namespace DeltaBridge.Core.Model;

/// <summary>A two-part SQL Server object name: <c>schema.name</c>.</summary>
public readonly record struct ObjectName(string Schema, string Name)
{
    /// <summary>
    /// Compares names case-insensitively, which matches the default (CI) collations
    /// SQL Server databases almost always use for identifiers.
    /// </summary>
    public static IEqualityComparer<ObjectName> IgnoreCase { get; } = new IgnoreCaseComparer();

    /// <summary>Bracket-quoted form that is safe to embed in T-SQL, e.g. <c>[dbo].[Customer]</c>.</summary>
    public string Quoted => $"{SqlIdentifier.Quote(Schema)}.{SqlIdentifier.Quote(Name)}";

    public override string ToString() => $"{Schema}.{Name}";

    private sealed class IgnoreCaseComparer : IEqualityComparer<ObjectName>
    {
        public bool Equals(ObjectName x, ObjectName y) =>
            string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(ObjectName obj) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema),
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}

/// <summary>Helpers for SQL Server identifiers.</summary>
public static class SqlIdentifier
{
    /// <summary>Wraps an identifier in brackets, escaping any closing bracket inside it.</summary>
    public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
}
