using System.Globalization;
using System.Text;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.DataCompare;

/// <summary>How a value is turned into text for hashing.</summary>
internal enum ValueKind
{
    /// <summary>Strings, XML, sql_variant and alias types: the text itself, length-prefixed.</summary>
    Text,
    Binary,
    Float,
    Money,
    DateTime,

    /// <summary>Integers, bit, decimal, uniqueidentifier: the default conversion is exact.</summary>
    Plain,
    RowVersion,

    /// <summary>geography, geometry, hierarchyid: not read.</summary>
    Clr,
}

internal enum Side
{
    Source,
    Target,
}

/// <summary>
/// Builds the T-SQL that hashes rows the same way on both servers. Each value becomes canonical text
/// (exact styles for float, money, dates and binary; NULL marked apart from an empty string; text
/// prefixed by its length so no two rows can run together), the texts are joined, and the result is
/// hashed with SHA-256. Text compares exactly, whatever the collation: <c>a</c> and <c>A</c> differ.
/// </summary>
/// <remarks>
/// When a non-text column has different types on the two sides, the source value is converted to the
/// target's type first, so <c>DECIMAL(5,2)</c> 1.50 and <c>DECIMAL(9,4)</c> 1.5000 are equal. A value
/// that does not convert never matches.
/// </remarks>
internal static class RowHash
{
    public static ValueKind KindOf(SqlDataType type)
    {
        if (type.IsUserDefined)
        {
            return ValueKind.Text;
        }

        return type.Name.ToLowerInvariant() switch
        {
            "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "xml" or "sql_variant" or "sysname" => ValueKind.Text,
            "binary" or "varbinary" or "image" => ValueKind.Binary,
            "float" or "real" => ValueKind.Float,
            "money" or "smallmoney" => ValueKind.Money,
            "date" or "time" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => ValueKind.DateTime,
            "timestamp" or "rowversion" => ValueKind.RowVersion,
            "geography" or "geometry" or "hierarchyid" => ValueKind.Clr,
            _ => ValueKind.Plain,
        };
    }

    /// <summary>
    /// <c>4000</c> when the whole row's text is sure to fit in <c>NVARCHAR(4000)</c>, else <c>MAX</c>.
    /// Bounded strings are much cheaper, and let SQL Server 2019+ use batch mode; a concatenation of
    /// bounded strings that grew past 4000 characters would be cut silently, hence the check.
    /// </summary>
    public static string Width(TableCompare table)
    {
        var total = 0;
        foreach (var column in table.Columns)
        {
            if (Length(column.Source.DataType) is not { } source || Length(column.Target.DataType) is not { } target)
            {
                return "MAX";
            }

            total += Math.Max(source, target) + 4; // marker and separator
        }

        return total <= 4000 ? "4000" : "MAX";
    }

    /// <summary>Most characters a value's canonical text can have, length prefix included; <c>null</c> when unbounded.</summary>
    private static int? Length(SqlDataType type)
    {
        var name = type.Name.ToLowerInvariant();
        return KindOf(type) switch
        {
            ValueKind.Text when type.IsUserDefined || type.MaxLength < 0 || name is "text" or "ntext" or "xml" or "sql_variant" => null,
            ValueKind.Text => 6 + (name is "nchar" or "nvarchar" or "sysname" ? type.MaxLength / 2 : type.MaxLength),
            ValueKind.Binary when type.MaxLength < 0 || name == "image" => null,
            ValueKind.Binary => 2 + (2 * type.MaxLength),
            ValueKind.Float => 24,
            ValueKind.Money => 30,
            ValueKind.DateTime => 36,
            _ => 45, // decimal(38) with sign and point, bigint, uniqueidentifier
        };
    }

    /// <summary>One column as canonical text; never NULL.</summary>
    public static string Value(CompareColumn column, Side side, string alias = "t", string width = "MAX")
    {
        var reference = $"{alias}.{SqlIdentifier.Quote(column.Name)}";
        var own = side == Side.Source ? column.Source.DataType : column.Target.DataType;
        var convertTo = side == Side.Source && NeedsConversion(column) ? column.Target.DataType : null;
        var value = convertTo is null ? reference : $"TRY_CONVERT({SqlTypeFormatter.Format(convertTo)}, {reference})";
        // Both sides must use the same form: text on either side means both are compared as text.
        var kind = KindOf(column.Source.DataType) == ValueKind.Text || KindOf(column.Target.DataType) == ValueKind.Text
            ? ValueKind.Text
            : KindOf(convertTo ?? own);

        var n = $"NVARCHAR({width})";
        var text = kind switch
        {
            ValueKind.Binary => $"CONVERT({n}, CONVERT(VARBINARY({(width == "MAX" ? "MAX" : "8000")}), {value}), 1)",
            ValueKind.Float => $"CONVERT({n}, {value}, 3)",
            ValueKind.Money => $"CONVERT({n}, {value}, 2)",
            ValueKind.DateTime => $"CONVERT({n}, {value}, 121)",
            _ => $"CONVERT({n}, {value})",
        };

        if (kind == ValueKind.Text)
        {
            return $"CASE WHEN {reference} IS NULL THEN N'~' ELSE CONVERT(NVARCHAR(12), DATALENGTH({text})) + N'=' + {text} END";
        }

        var failed = convertTo is null ? string.Empty : $" WHEN {value} IS NULL THEN N'!'";
        return $"CASE WHEN {reference} IS NULL THEN N'~'{failed} ELSE N'=' + {text} END";
    }

    /// <summary>
    /// Types differ and neither side is text. Text on either side is compared as text, so the number 5
    /// and the string '5' are equal, as a copy would make them.
    /// </summary>
    public static bool NeedsConversion(CompareColumn column) =>
        KindOf(column.Source.DataType) != ValueKind.Text && KindOf(column.Target.DataType) != ValueKind.Text &&
        !SqlTypeFormatter.Format(column.Source.DataType).Equals(SqlTypeFormatter.Format(column.Target.DataType), StringComparison.OrdinalIgnoreCase);

    public static string KeyText(TableCompare table, Side side, string alias = "t")
    {
        var width = Width(table);
        return $"CAST({Join(table.KeyColumns.Select(c => Value(c, side, alias, width)))} AS NVARCHAR({width}))";
    }

    /// <summary>The key text (from <c>k.kt</c>) followed by every other compared value.</summary>
    public static string RowText(TableCompare table, Side side, string alias = "t")
    {
        var width = Width(table);
        var values = table.ValueColumns.Select(c => Value(c, side, alias, width)).ToList();
        return values.Count == 0 ? "k.kt" : $"CAST(k.kt + N'#' + {Join(values)} AS NVARCHAR({width}))";
    }

    private static string Join(IEnumerable<string> values) => string.Join(" + N'|' + ", values);

    /// <summary>
    /// The chunk a row belongs to: a CHECKSUM of the key text's bytes, which is the same on every server
    /// and collation and far cheaper than a second hash. Only spreads rows; the comparison uses SHA-256.
    /// </summary>
    private static string Bucket(TableCompare table, int buckets) =>
        string.Create(CultureInfo.InvariantCulture, $"ABS(CAST(CHECKSUM(CAST(k.kt AS VARBINARY({(Width(table) == "MAX" ? "MAX" : "8000")}))) AS BIGINT)) % {buckets}");

    /// <summary>
    /// Per chunk: chunk number, row count and the sum of the first 56 bits of every row hash. A sum (not
    /// XOR) so that two changed rows cannot cancel out. The hash is used once: SQL Server computes an
    /// expression again for every place it is used, and the hash is most of the query's cost.
    /// </summary>
    public static string ChunkQuery(TableCompare table, Side side, int buckets) => $"""
        SELECT x.b, COUNT_BIG(*), SUM(CAST(CAST(SUBSTRING(x.h, 1, 7) AS BIGINT) AS DECIMAL(38, 0)))
        FROM {table.Name.Quoted} AS t
        CROSS APPLY (SELECT {KeyText(table, side)} AS kt) AS k
        CROSS APPLY (SELECT {Bucket(table, buckets)} AS b, HASHBYTES('SHA2_256', {RowText(table, side)}) AS h) AS x
        GROUP BY x.b;
        """;

    /// <summary>
    /// Key text, row hash and key values for every row, or only for rows in the given chunks. The hash
    /// sits inside a CASE on the same condition as the filter: SQL Server may compute expressions before
    /// it filters, and hashing every row to keep a few would cost as much as reading them all.
    /// </summary>
    public static string RowQuery(TableCompare table, Side side, int buckets, IReadOnlyCollection<long>? chunks)
    {
        var keys = string.Join(", ", table.KeyColumns.Select(c => "t." + SqlIdentifier.Quote(c.Name)));
        var hash = $"HASHBYTES('SHA2_256', {RowText(table, side)})";
        var filter = chunks is null ? null : $"{Bucket(table, buckets)} IN ({string.Join(", ", chunks.Select(c => c.ToString(CultureInfo.InvariantCulture)))})";
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"SELECT k.kt, {(filter is null ? hash : $"CASE WHEN {filter} THEN {hash} END")}, {keys}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"FROM {table.Name.Quoted} AS t");
        sb.AppendLine(CultureInfo.InvariantCulture, $"CROSS APPLY (SELECT {KeyText(table, side)} AS kt) AS k");
        if (filter is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"WHERE {filter}");
        }

        return sb.ToString().TrimEnd() + ";";
    }
}
