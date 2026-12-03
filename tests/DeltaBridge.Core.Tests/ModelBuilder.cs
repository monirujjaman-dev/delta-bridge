using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Tests;

/// <summary>Small helpers to build schema snapshots in tests without a database.</summary>
internal static class ModelBuilder
{
    public static DatabaseModel Db(params ISchemaObject[] objects) => new(
        new DatabaseInfo("test", "TestDb", "16.0.1000.6", 160, "SQL_Latin1_General_CP1_CI_AS"),
        objects.OfType<Table>(),
        objects.OfType<SqlModule>());

    public static ObjectName N(string name)
    {
        var parts = name.Split('.');
        return new ObjectName(parts[0], parts[1]);
    }

    public static SqlDataType Type(string name, short maxLength = 0, byte precision = 0, byte scale = 0) =>
        new(name, null, false, maxLength, precision, scale);

    public static Column Col(string name, SqlDataType type, bool nullable = false, int ordinal = 0, DefaultConstraint? @default = null, IdentitySpec? identity = null) =>
        new(name, ordinal, type, nullable, identity, null, null, @default);

    public static TableIndex Pk(string name, params string[] columns) =>
        new(name, true, true, true, false, false, [.. columns.Select(c => new IndexColumn(c))], []);

    public static TableIndex Ix(string name, bool unique, params string[] columns) =>
        new(name, false, unique, false, false, false, [.. columns.Select(c => new IndexColumn(c))], []);

    public static Table Table(string name, Column[] columns, TableIndex[]? indexes = null, ForeignKey[]? foreignKeys = null, CheckConstraint[]? checks = null) =>
        new(N(name), [.. columns.Select((c, i) => c with { Ordinal = c.Ordinal == 0 ? i + 1 : c.Ordinal })], indexes ?? [], foreignKeys ?? [], checks ?? []);

    public static SqlModule Proc(string name, string definition) => new(N(name), SchemaObjectType.StoredProcedure, definition);

    public static SqlModule View(string name, string definition) => new(N(name), SchemaObjectType.View, definition);

    public static SqlModule Function(string name, string definition) => new(N(name), SchemaObjectType.Function, definition);

    public static SqlModule Trigger(string name, string parent, string definition) => new(N(name), SchemaObjectType.Trigger, definition, N(parent));
}
