using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace DeltaBridge.Core.Compare;

/// <summary>
/// Turns T-SQL text into a canonical form so that cosmetic differences (whitespace,
/// comments, keyword case, [bracketed] identifiers, CREATE vs CREATE OR ALTER) do not
/// show up as changes. Uses the ScriptDom tokenizer, so text inside string literals is
/// never altered.
/// </summary>
public sealed partial class SqlNormalizer
{
    private readonly bool _ignoreWhitespace;
    private readonly bool _ignoreComments;
    private readonly bool _caseSensitiveIdentifiers;

    public SqlNormalizer(SchemaCompareOptions options)
    {
        _ignoreWhitespace = options.IgnoreWhitespace;
        _ignoreComments = options.IgnoreComments;
        _caseSensitiveIdentifiers = options.CaseSensitiveIdentifiers;
    }

    public string Normalize(string? sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return string.Empty;
        }

        if (!_ignoreWhitespace && !_ignoreComments)
        {
            return sql.TrimEnd();
        }

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var tokens = parser.GetTokenStream(new StringReader(sql), out var errors);
        if (errors.Count > 0)
        {
            // Not valid T-SQL (rare for catalog text). Fall back to collapsing whitespace.
            return _ignoreWhitespace ? Whitespace().Replace(sql.Trim(), " ") : sql.TrimEnd();
        }

        var parts = new List<(bool Significant, string Text)>(tokens.Count);
        foreach (var token in tokens)
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.EndOfFile:
                    break;
                case TSqlTokenType.WhiteSpace:
                    if (!_ignoreWhitespace) parts.Add((false, token.Text));
                    break;
                case TSqlTokenType.SingleLineComment:
                case TSqlTokenType.MultilineComment:
                    if (!_ignoreComments) parts.Add((false, token.Text.TrimEnd()));
                    break;
                case TSqlTokenType.QuotedIdentifier:
                    parts.Add((true, Identifier(Unquote(token.Text))));
                    break;
                case TSqlTokenType.Identifier:
                    parts.Add((true, Identifier(token.Text)));
                    break;
                case TSqlTokenType.AsciiStringLiteral:
                case TSqlTokenType.UnicodeStringLiteral:
                    parts.Add((true, token.Text));
                    break;
                default:
                    parts.Add((true, token.Text.ToUpperInvariant()));
                    break;
            }
        }

        NormalizeCreateHeader(parts);
        return string.Join(_ignoreWhitespace ? " " : string.Empty, parts.Select(p => p.Text)).Trim();
    }

    private string Identifier(string name) => _caseSensitiveIdentifiers ? name : name.ToUpperInvariant();

    private static string Unquote(string text) =>
        text.Length >= 2 && text[0] == '[' ? text[1..^1].Replace("]]", "]", StringComparison.Ordinal)
        : text.Length >= 2 && text[0] == '"' ? text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
        : text;

    /// <summary>Rewrites a leading <c>ALTER</c> or <c>CREATE OR ALTER</c> to plain <c>CREATE</c>.</summary>
    private static void NormalizeCreateHeader(List<(bool Significant, string Text)> parts)
    {
        var first = NextSignificant(parts, -1);
        if (first < 0)
        {
            return;
        }

        if (parts[first].Text == "ALTER")
        {
            parts[first] = (true, "CREATE");
            return;
        }

        var second = NextSignificant(parts, first);
        var third = NextSignificant(parts, second);
        if (parts[first].Text == "CREATE" && second > 0 && third > 0 && parts[second].Text == "OR" && parts[third].Text == "ALTER")
        {
            parts.RemoveRange(first + 1, third - first);
        }
    }

    private static int NextSignificant(List<(bool Significant, string Text)> parts, int after)
    {
        if (after < -1)
        {
            return -1;
        }

        for (var i = after + 1; i < parts.Count; i++)
        {
            if (parts[i].Significant)
            {
                return i;
            }
        }

        return -1;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
