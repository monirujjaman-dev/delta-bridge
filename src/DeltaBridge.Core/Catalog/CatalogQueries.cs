using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Catalog;

/// <summary>
/// Set-based catalog queries. Each returns one result set; the reader sends the ones it needs
/// as a single batch, so a whole schema is read in one round trip.
/// All queries work on SQL Server 2016 (compatibility level 100) and later.
/// </summary>
internal static class CatalogQueries
{
    public const string DatabaseInfo = """
        SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)),
               DB_NAME(),
               CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)),
               d.compatibility_level,
               d.collation_name
        FROM sys.databases AS d
        WHERE d.database_id = DB_ID();

        """;

    public const string Tables = """
        SELECT t.object_id, s.name, t.name
        FROM sys.tables AS t
        JOIN sys.schemas AS s ON s.schema_id = t.schema_id
        WHERE t.is_ms_shipped = 0
        ORDER BY s.name, t.name;

        """;

    public const string Columns = """
        SELECT c.object_id, c.column_id, c.name,
               ty.name, SCHEMA_NAME(ty.schema_id), ty.is_user_defined,
               c.max_length, c.precision, c.scale, c.is_nullable,
               c.is_identity, CAST(ic.seed_value AS bigint), CAST(ic.increment_value AS bigint),
               c.collation_name,
               cc.definition, CAST(ISNULL(cc.is_persisted, 0) AS bit),
               dc.name, dc.definition, CAST(ISNULL(dc.is_system_named, 0) AS bit)
        FROM sys.columns AS c
        JOIN sys.tables AS t ON t.object_id = c.object_id AND t.is_ms_shipped = 0
        JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
        LEFT JOIN sys.identity_columns AS ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints AS dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
        ORDER BY c.object_id, c.column_id;

        """;

    // Rowstore indexes only (1 = clustered, 2 = nonclustered); heaps, columnstore, XML and
    // spatial indexes are not compared yet.
    public const string Indexes = """
        SELECT i.object_id, i.index_id, i.name, i.type, i.is_unique, i.is_primary_key,
               i.is_unique_constraint, CAST(ISNULL(kc.is_system_named, 0) AS bit), i.filter_definition
        FROM sys.indexes AS i
        JOIN sys.tables AS t ON t.object_id = i.object_id AND t.is_ms_shipped = 0
        LEFT JOIN sys.key_constraints AS kc ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
        WHERE i.type IN (1, 2) AND i.is_hypothetical = 0
        ORDER BY i.object_id, i.index_id;

        """;

    public const string IndexColumns = """
        SELECT ic.object_id, ic.index_id, c.name, ic.is_descending_key, ic.is_included_column
        FROM sys.index_columns AS ic
        JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id AND i.type IN (1, 2)
        JOIN sys.tables AS t ON t.object_id = ic.object_id AND t.is_ms_shipped = 0
        JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.key_ordinal > 0 OR ic.is_included_column = 1
        ORDER BY ic.object_id, ic.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;

        """;

    public const string ForeignKeys = """
        SELECT fk.object_id, fk.parent_object_id, fk.name,
               SCHEMA_NAME(rt.schema_id), rt.name,
               fk.delete_referential_action_desc, fk.update_referential_action_desc,
               fk.is_disabled, fk.is_not_trusted
        FROM sys.foreign_keys AS fk
        JOIN sys.tables AS pt ON pt.object_id = fk.parent_object_id AND pt.is_ms_shipped = 0
        JOIN sys.tables AS rt ON rt.object_id = fk.referenced_object_id
        ORDER BY fk.parent_object_id, fk.name;

        """;

    public const string ForeignKeyColumns = """
        SELECT fkc.constraint_object_id, pc.name, rc.name
        FROM sys.foreign_key_columns AS fkc
        JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        ORDER BY fkc.constraint_object_id, fkc.constraint_column_id;

        """;

    public const string CheckConstraints = """
        SELECT cc.parent_object_id, cc.name, cc.definition, cc.is_disabled, cc.is_system_named
        FROM sys.check_constraints AS cc
        JOIN sys.tables AS t ON t.object_id = cc.parent_object_id AND t.is_ms_shipped = 0
        ORDER BY cc.parent_object_id, cc.name;

        """;

    /// <summary>Views, procedures, functions and DML triggers, filtered to the requested types.</summary>
    public static string Modules(ObjectTypeFilter types)
    {
        var codes = ModuleTypeCodes(types);
        return $"""
            SELECT SCHEMA_NAME(o.schema_id), o.name, RTRIM(o.type), m.definition,
                   SCHEMA_NAME(p.schema_id), p.name, m.is_schema_bound
            FROM sys.objects AS o
            JOIN sys.sql_modules AS m ON m.object_id = o.object_id
            LEFT JOIN sys.triggers AS tr ON tr.object_id = o.object_id AND tr.parent_class = 1
            LEFT JOIN sys.objects AS p ON p.object_id = tr.parent_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ({string.Join(", ", codes.Select(c => $"'{c}'"))})
            ORDER BY 1, 2;

            """;
    }

    /// <summary>
    /// Which objects each module refers to. Only references SQL Server could resolve are listed
    /// (<c>referenced_id</c> is set), which covers everything that must exist before a module is created.
    /// </summary>
    public static string ModuleReferences(ObjectTypeFilter types)
    {
        var codes = ModuleTypeCodes(types);
        return $"""
            SELECT DISTINCT SCHEMA_NAME(o.schema_id), o.name, SCHEMA_NAME(r.schema_id), r.name
            FROM sys.sql_expression_dependencies AS d
            JOIN sys.objects AS o ON o.object_id = d.referencing_id
            JOIN sys.objects AS r ON r.object_id = d.referenced_id
            WHERE d.referencing_class = 1 AND d.referenced_class = 1 AND d.referencing_id <> d.referenced_id
              AND o.is_ms_shipped = 0 AND o.type IN ({string.Join(", ", codes.Select(c => $"'{c}'"))});

            """;
    }

    /// <summary>The <c>sys.objects.type</c> codes for the requested module types.</summary>
    public static IReadOnlyList<string> ModuleTypeCodes(ObjectTypeFilter types)
    {
        var codes = new List<string>();
        if (types.HasFlag(ObjectTypeFilter.Views)) codes.Add("V");
        if (types.HasFlag(ObjectTypeFilter.StoredProcedures)) codes.Add("P");
        if (types.HasFlag(ObjectTypeFilter.Functions)) codes.AddRange(["FN", "IF", "TF"]);
        if (types.HasFlag(ObjectTypeFilter.Triggers)) codes.Add("TR");
        return codes;
    }

    public static SchemaObjectType ModuleType(string code) => code switch
    {
        "V" => SchemaObjectType.View,
        "P" => SchemaObjectType.StoredProcedure,
        "FN" or "IF" or "TF" => SchemaObjectType.Function,
        "TR" => SchemaObjectType.Trigger,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unexpected module type."),
    };
}
