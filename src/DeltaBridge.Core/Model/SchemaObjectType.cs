namespace DeltaBridge.Core.Model;

/// <summary>The kinds of schema object DeltaBridge compares.</summary>
public enum SchemaObjectType
{
    Table,
    View,
    StoredProcedure,
    Function,
    Trigger,
}

/// <summary>Which object types to read and compare. Combine with <c>|</c>.</summary>
[Flags]
public enum ObjectTypeFilter
{
    None = 0,
    Tables = 1,
    Views = 2,
    StoredProcedures = 4,
    Functions = 8,
    Triggers = 16,
    All = Tables | Views | StoredProcedures | Functions | Triggers,
}

public static class ObjectTypeFilterExtensions
{
    public static ObjectTypeFilter ToFilter(this SchemaObjectType type) => type switch
    {
        SchemaObjectType.Table => ObjectTypeFilter.Tables,
        SchemaObjectType.View => ObjectTypeFilter.Views,
        SchemaObjectType.StoredProcedure => ObjectTypeFilter.StoredProcedures,
        SchemaObjectType.Function => ObjectTypeFilter.Functions,
        SchemaObjectType.Trigger => ObjectTypeFilter.Triggers,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    public static bool Includes(this ObjectTypeFilter filter, SchemaObjectType type) => (filter & type.ToFilter()) != 0;

    /// <summary>Human-readable label, e.g. "Stored procedure".</summary>
    public static string ToDisplayName(this SchemaObjectType type) => type switch
    {
        SchemaObjectType.Table => "Table",
        SchemaObjectType.View => "View",
        SchemaObjectType.StoredProcedure => "Stored procedure",
        SchemaObjectType.Function => "Function",
        SchemaObjectType.Trigger => "Trigger",
        _ => type.ToString(),
    };

    /// <summary>
    /// Parses user input such as <c>tables,views</c> or <c>procs triggers</c>.
    /// Accepts singular and plural names and common short forms; <c>all</c> selects everything.
    /// </summary>
    /// <exception cref="FormatException">An unknown type name was given.</exception>
    public static ObjectTypeFilter Parse(IEnumerable<string> values)
    {
        var result = ObjectTypeFilter.None;
        foreach (var raw in values.SelectMany(v => v.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            result |= raw.ToLowerInvariant() switch
            {
                "all" or "*" => ObjectTypeFilter.All,
                "table" or "tables" => ObjectTypeFilter.Tables,
                "view" or "views" => ObjectTypeFilter.Views,
                "procedure" or "procedures" or "proc" or "procs" or "sp" or "storedprocedures" => ObjectTypeFilter.StoredProcedures,
                "function" or "functions" or "fn" or "udf" => ObjectTypeFilter.Functions,
                "trigger" or "triggers" or "tr" => ObjectTypeFilter.Triggers,
                _ => throw new FormatException($"Unknown object type '{raw}'. Use tables, views, procedures, functions, triggers or all."),
            };
        }

        return result;
    }
}
