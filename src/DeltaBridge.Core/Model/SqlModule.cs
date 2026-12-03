namespace DeltaBridge.Core.Model;

/// <summary>
/// A view, stored procedure, function or trigger: an object whose body is T-SQL text
/// stored in <c>sys.sql_modules</c>.
/// </summary>
/// <param name="Definition">The CREATE statement, or <c>null</c> when the module is encrypted.</param>
/// <param name="Parent">The table or view a trigger belongs to; <c>null</c> for other modules.</param>
public sealed record SqlModule(
    ObjectName Name,
    SchemaObjectType Type,
    string? Definition,
    ObjectName? Parent = null,
    bool IsSchemaBound = false) : ISchemaObject
{
    public bool IsEncrypted => Definition is null;

    /// <summary>
    /// Tables, views, functions and procedures this module refers to, from
    /// <c>sys.sql_expression_dependencies</c>. Used to create and drop modules in a working order.
    /// </summary>
    public IReadOnlyList<ObjectName> References { get; init; } = [];
}
