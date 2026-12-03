using System.Globalization;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Scripting;

/// <summary>Writes values read with SqlClient as T-SQL literals for a column of a given type.</summary>
public static class SqlLiteral
{
    public static string Format(object? value, SqlDataType type)
    {
        var name = type.IsUserDefined ? string.Empty : type.Name.ToLowerInvariant();
        return value switch
        {
            null or DBNull => "NULL",
            string s => name is "char" or "varchar" or "text" ? "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'" : SqlText.Literal(s),
            bool b => b ? "1" : "0",
            byte[] bytes => bytes.Length == 0 ? "0x" : "0x" + Convert.ToHexString(bytes),
            Guid g => "'" + g.ToString("D") + "'",
            DateTime d => name is "datetime" or "smalldatetime"
                ? "'" + d.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture) + "'"
                : name == "date"
                    ? "'" + d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "'"
                    : "'" + d.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "'",
            DateTimeOffset d => "'" + d.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture) + "'",
            TimeSpan t => "'" + t.ToString(@"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture) + "'",

            // Round-trip formats; a float literal needs an exponent to stay a float.
            double d => Float(d.ToString("R", CultureInfo.InvariantCulture)),
            float f => Float(f.ToString("R", CultureInfo.InvariantCulture)),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => SqlText.Literal(value.ToString() ?? string.Empty),
        };
    }

    private static string Float(string text) => text.Contains('E', StringComparison.OrdinalIgnoreCase) ? text : text + "E0";
}
