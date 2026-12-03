using System.Text;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Scripting;

/// <summary>
/// Produces T-SQL for objects and their parts: whole CREATE scripts for side-by-side diffs,
/// and the single statements (add a key, drop an index, …) the sync script generator is built from.
/// </summary>
public static class ObjectScripter
{
    public static string Script(ISchemaObject obj, string? databaseCollation = null) => obj switch
    {
        Table table => ScriptTable(table, databaseCollation),
        SqlModule { IsEncrypted: true } module => $"-- {module.Name} is encrypted (WITH ENCRYPTION); its definition cannot be read.",
        SqlModule module => module.Definition!.Trim(),
        _ => throw new ArgumentException($"Unsupported object type {obj.GetType().Name}.", nameof(obj)),
    };

    /// <param name="databaseCollation">Collation of the database the script is for; column collations equal to it are not written.</param>
    /// <param name="includeForeignKeys">The sync script adds foreign keys once every table exists, so it leaves them out here.</param>
    public static string ScriptTable(Table table, string? databaseCollation = null, bool includeForeignKeys = true)
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(table.Name.Quoted).AppendLine(" (");

        var lines = table.Columns.OrderBy(c => c.Ordinal).Select(c => "    " + ScriptColumn(c, databaseCollation)).ToList();
        if (table.PrimaryKey is { } pk)
        {
            lines.Add("    " + PrimaryKeyClause(pk));
        }

        sb.AppendJoin("," + Environment.NewLine, lines).AppendLine().AppendLine(");");

        foreach (var index in table.Indexes.Where(i => !i.IsPrimaryKey).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine().AppendLine(CreateIndex(table.Name, index));
        }

        if (includeForeignKeys)
        {
            foreach (var fk in table.ForeignKeys.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine().AppendLine(AddForeignKey(table.Name, fk));
            }
        }

        foreach (var check in table.CheckConstraints.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine().AppendLine(AddCheck(table.Name, check));
        }

        return sb.ToString().TrimEnd();
    }

    public static string ScriptColumn(Column column, string? databaseCollation = null)
    {
        var sb = new StringBuilder(SqlIdentifier.Quote(column.Name)).Append(' ');
        if (column.Computed is not null)
        {
            sb.Append("AS ").Append(column.Computed.Definition);
            if (column.Computed.IsPersisted)
            {
                sb.Append(" PERSISTED");
            }

            return sb.ToString();
        }

        sb.Append(ColumnType(column, databaseCollation));
        if (column.Identity is not null)
        {
            sb.Append(" IDENTITY(").Append(column.Identity.Seed).Append(", ").Append(column.Identity.Increment).Append(')');
        }

        sb.Append(column.IsNullable ? " NULL" : " NOT NULL");
        if (column.Default is not null)
        {
            sb.Append(' ').Append(DefaultClause(column.Default));
        }

        return sb.ToString();
    }

    /// <summary><c>ALTER TABLE … ALTER COLUMN</c>: type, collation and nullability. Defaults and identity are not part of it.</summary>
    public static string AlterColumn(ObjectName table, Column column, string? databaseCollation = null) =>
        $"ALTER TABLE {table.Quoted} ALTER COLUMN {SqlIdentifier.Quote(column.Name)} {ColumnType(column, databaseCollation)}{(column.IsNullable ? " NULL" : " NOT NULL")};";

    public static string AddColumns(ObjectName table, IEnumerable<Column> columns, string? databaseCollation = null) =>
        $"ALTER TABLE {table.Quoted} ADD {string.Join(", ", columns.Select(c => ScriptColumn(c, databaseCollation)))};";

    public static string DropColumns(ObjectName table, IEnumerable<string> columns) =>
        $"ALTER TABLE {table.Quoted} DROP COLUMN {string.Join(", ", columns.Select(SqlIdentifier.Quote))};";

    public static string DropConstraint(ObjectName table, string constraint) =>
        $"ALTER TABLE {table.Quoted} DROP CONSTRAINT {SqlIdentifier.Quote(constraint)};";

    public static string AddDefault(ObjectName table, Column column) =>
        $"ALTER TABLE {table.Quoted} ADD {DefaultClause(column.Default!)} FOR {SqlIdentifier.Quote(column.Name)};";

    public static string AddPrimaryKey(ObjectName table, TableIndex primaryKey) =>
        $"ALTER TABLE {table.Quoted} ADD {PrimaryKeyClause(primaryKey)};";

    /// <summary>Creates an index, or adds a unique constraint or primary key.</summary>
    public static string CreateIndex(ObjectName table, TableIndex index)
    {
        if (index.IsPrimaryKey)
        {
            return AddPrimaryKey(table, index);
        }

        if (index.IsUniqueConstraint)
        {
            return $"ALTER TABLE {table.Quoted} ADD CONSTRAINT {SqlIdentifier.Quote(index.Name)} UNIQUE {Clustering(index)} ({KeyColumns(index)});";
        }

        var sb = new StringBuilder("CREATE ").Append(index.IsUnique ? "UNIQUE " : string.Empty).Append(Clustering(index))
            .Append(" INDEX ").Append(SqlIdentifier.Quote(index.Name)).AppendLine()
            .Append("    ON ").Append(table.Quoted).Append(" (").Append(KeyColumns(index)).Append(')');
        if (index.IncludedColumns.Count > 0)
        {
            sb.AppendLine().Append("    INCLUDE (").AppendJoin(", ", index.IncludedColumns.Select(SqlIdentifier.Quote)).Append(')');
        }

        if (index.Filter is not null)
        {
            sb.AppendLine().Append("    WHERE ").Append(index.Filter);
        }

        return sb.Append(';').ToString();
    }

    /// <summary>Drops an index, or the unique constraint or primary key behind it.</summary>
    public static string DropIndex(ObjectName table, TableIndex index) =>
        index.IsPrimaryKey || index.IsUniqueConstraint
            ? DropConstraint(table, index.Name)
            : $"DROP INDEX {SqlIdentifier.Quote(index.Name)} ON {table.Quoted};";

    public static string AddForeignKey(ObjectName table, ForeignKey fk)
    {
        var sb = new StringBuilder()
            .Append("ALTER TABLE ").Append(table.Quoted).Append(fk.IsNotTrusted ? " WITH NOCHECK" : string.Empty)
            .Append(" ADD CONSTRAINT ").Append(SqlIdentifier.Quote(fk.Name)).AppendLine()
            .Append("    FOREIGN KEY (").AppendJoin(", ", fk.Columns.Select(SqlIdentifier.Quote)).Append(')')
            .Append(" REFERENCES ").Append(fk.ReferencedTable.Quoted)
            .Append(" (").AppendJoin(", ", fk.ReferencedColumns.Select(SqlIdentifier.Quote)).Append(')')
            .Append(ReferentialAction("DELETE", fk.OnDelete)).Append(ReferentialAction("UPDATE", fk.OnUpdate))
            .Append(';');
        if (fk.IsDisabled)
        {
            sb.AppendLine().Append(Disable(table, fk.Name));
        }

        return sb.ToString();
    }

    public static string AddCheck(ObjectName table, CheckConstraint check)
    {
        var sql = $"ALTER TABLE {table.Quoted} ADD {(check.IsSystemNamed ? string.Empty : $"CONSTRAINT {SqlIdentifier.Quote(check.Name)} ")}CHECK {check.Definition};";
        return check.IsDisabled && !check.IsSystemNamed ? sql + Environment.NewLine + Disable(table, check.Name) : sql;
    }

    private static string Disable(ObjectName table, string constraint) =>
        $"ALTER TABLE {table.Quoted} NOCHECK CONSTRAINT {SqlIdentifier.Quote(constraint)};";

    private static string ColumnType(Column column, string? databaseCollation)
    {
        var type = column.DataType.ToString();
        return column.Collation is not null && !string.Equals(column.Collation, databaseCollation, StringComparison.OrdinalIgnoreCase)
            ? $"{type} COLLATE {column.Collation}"
            : type;
    }

    private static string DefaultClause(DefaultConstraint constraint) =>
        (constraint.IsSystemNamed ? string.Empty : $"CONSTRAINT {SqlIdentifier.Quote(constraint.Name)} ") + "DEFAULT " + constraint.Definition;

    private static string PrimaryKeyClause(TableIndex pk) =>
        $"{(pk.IsSystemNamed ? string.Empty : $"CONSTRAINT {SqlIdentifier.Quote(pk.Name)} ")}PRIMARY KEY {Clustering(pk)} ({KeyColumns(pk)})";

    private static string Clustering(TableIndex index) => index.IsClustered ? "CLUSTERED" : "NONCLUSTERED";

    private static string KeyColumns(TableIndex index) =>
        string.Join(", ", index.KeyColumns.Select(c => $"{SqlIdentifier.Quote(c.Name)} {(c.IsDescending ? "DESC" : "ASC")}"));

    private static string ReferentialAction(string verb, string action) =>
        action is "NO_ACTION" or "" ? string.Empty : $" ON {verb} {action.Replace('_', ' ')}";
}
