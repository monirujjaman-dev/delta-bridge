using System.Globalization;

namespace DeltaBridge.Core.Model;

/// <summary>
/// A column's data type as stored in <c>sys.columns</c> / <c>sys.types</c>.
/// <see cref="MaxLength"/> is in bytes, and is -1 for <c>(MAX)</c> types.
/// </summary>
public sealed record SqlDataType(string Name, string? Schema, bool IsUserDefined, short MaxLength, byte Precision, byte Scale)
{
    public override string ToString() => SqlTypeFormatter.Format(this);
}

/// <summary>Formats data types the way they are written in DDL, e.g. <c>NVARCHAR(100)</c>.</summary>
public static class SqlTypeFormatter
{
    public static string Format(SqlDataType type)
    {
        if (type.IsUserDefined)
        {
            return type.Schema is null
                ? SqlIdentifier.Quote(type.Name)
                : $"{SqlIdentifier.Quote(type.Schema)}.{SqlIdentifier.Quote(type.Name)}";
        }

        var name = type.Name.ToUpperInvariant();
        return type.Name.ToLowerInvariant() switch
        {
            "char" or "varchar" or "binary" or "varbinary" => $"{name}({Length(type.MaxLength, 1)})",
            "nchar" or "nvarchar" => $"{name}({Length(type.MaxLength, 2)})",
            "decimal" or "numeric" => $"{name}({type.Precision}, {type.Scale})",
            "datetime2" or "datetimeoffset" or "time" => $"{name}({type.Scale})",
            _ => name,
        };
    }

    private static string Length(short maxLength, int bytesPerChar) =>
        maxLength == -1 ? "MAX" : (maxLength / bytesPerChar).ToString(CultureInfo.InvariantCulture);
}
