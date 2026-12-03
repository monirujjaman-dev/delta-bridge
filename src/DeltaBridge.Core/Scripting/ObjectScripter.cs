using System.Text;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Scripting;

/// <summary>
/// Produces the CREATE script for an object, used for side-by-side diffs and,
/// later, by the sync script generator.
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

    public static string ScriptTable(Table table, string? databaseCollation = null)
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(table.Name.Quoted).AppendLine(" (");

        var lines = table.Columns.OrderBy(c => c.Ordinal).Select(c => "    " + ScriptColumn(c, databaseCollation)).ToList();
        if (table.PrimaryKey is { } pk)
        {
            var name = pk.IsSystemNamed ? string.Empty : $"CONSTRAINT {SqlIdentifier.Quote(pk.Name)} ";
            lines.Add($"    {name}PRIMARY KEY {Clustering(pk)} ({KeyColumns(pk)})");
        }

        sb.AppendJoin("," + Environment.NewLine, lines).AppendLine().AppendLine(");");

        foreach (var index in table.Indexes.Where(i => !i.IsPrimaryKey).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            if (index.IsUniqueConstraint)
            {
                sb.Append("ALTER TABLE ").Append(table.Name.Quoted)
                  .Append(" ADD CONSTRAINT ").Append(SqlIdentifier.Quote(index.Name))
                  .Append(" UNIQUE ").Append(Clustering(index)).Append(" (").Append(KeyColumns(index)).AppendLine(");");
                continue;
            }

            sb.Append("CREATE ").Append(index.IsUnique ? "UNIQUE " : string.Empty).Append(Clustering(index))
              .Append(" INDEX ").Append(SqlIdentifier.Quote(index.Name)).AppendLine()
              .Append("    ON ").Append(table.Name.Quoted).Append(" (").Append(KeyColumns(index)).Append(')');
            if (index.IncludedColumns.Count > 0)
            {
                sb.AppendLine().Append("    INCLUDE (").AppendJoin(", ", index.IncludedColumns.Select(SqlIdentifier.Quote)).Append(')');
            }

            if (index.Filter is not null)
            {
                sb.AppendLine().Append("    WHERE ").Append(index.Filter);
            }

            sb.AppendLine(";");
        }

        foreach (var fk in table.ForeignKeys.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine()
              .Append("ALTER TABLE ").Append(table.Name.Quoted).Append(fk.IsNotTrusted ? " WITH NOCHECK" : string.Empty)
              .Append(" ADD CONSTRAINT ").Append(SqlIdentifier.Quote(fk.Name)).AppendLine()
              .Append("    FOREIGN KEY (").AppendJoin(", ", fk.Columns.Select(SqlIdentifier.Quote)).Append(')')
              .Append(" REFERENCES ").Append(fk.ReferencedTable.Quoted)
              .Append(" (").AppendJoin(", ", fk.ReferencedColumns.Select(SqlIdentifier.Quote)).Append(')')
              .Append(ReferentialAction("DELETE", fk.OnDelete)).Append(ReferentialAction("UPDATE", fk.OnUpdate))
              .AppendLine(";");
        }

        foreach (var check in table.CheckConstraints.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine()
              .Append("ALTER TABLE ").Append(table.Name.Quoted)
              .Append(" ADD ").Append(check.IsSystemNamed ? string.Empty : $"CONSTRAINT {SqlIdentifier.Quote(check.Name)} ")
              .Append("CHECK ").Append(check.Definition).AppendLine(";");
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

        sb.Append(column.DataType);
        if (column.Identity is not null)
        {
            sb.Append(" IDENTITY(").Append(column.Identity.Seed).Append(", ").Append(column.Identity.Increment).Append(')');
        }

        if (column.Collation is not null && !string.Equals(column.Collation, databaseCollation, StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(" COLLATE ").Append(column.Collation);
        }

        sb.Append(column.IsNullable ? " NULL" : " NOT NULL");
        if (column.Default is not null)
        {
            if (!column.Default.IsSystemNamed)
            {
                sb.Append(" CONSTRAINT ").Append(SqlIdentifier.Quote(column.Default.Name));
            }

            sb.Append(" DEFAULT ").Append(column.Default.Definition);
        }

        return sb.ToString();
    }

    private static string Clustering(TableIndex index) => index.IsClustered ? "CLUSTERED" : "NONCLUSTERED";

    private static string KeyColumns(TableIndex index) =>
        string.Join(", ", index.KeyColumns.Select(c => $"{SqlIdentifier.Quote(c.Name)} {(c.IsDescending ? "DESC" : "ASC")}"));

    private static string ReferentialAction(string verb, string action) =>
        action is "NO_ACTION" or "" ? string.Empty : $" ON {verb} {action.Replace('_', ' ')}";
}
