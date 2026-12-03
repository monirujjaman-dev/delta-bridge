using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace DeltaBridge.Core.Scripting;

/// <summary>Token-level helpers built on the ScriptDom tokenizer, so string literals and comments are never misread.</summary>
public static class SqlText
{
    /// <summary>
    /// Every identifier in an expression, unquoted, e.g. the columns a check constraint,
    /// computed column or index filter uses. Compared case-insensitively.
    /// </summary>
    public static IReadOnlySet<string> Identifiers(string? sql)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sql))
        {
            return names;
        }

        List<TSqlParserToken> tokens;
        try
        {
            tokens = Tokenize(sql);
        }
        catch (FormatException)
        {
            // Unreadable text: treat every word as a possible name, which errs on the safe side.
            names.UnionWith(sql.Split([.. sql.Where(c => !char.IsLetterOrDigit(c) && c != '_').Distinct()], StringSplitOptions.RemoveEmptyEntries));
            return names;
        }

        foreach (var token in tokens)
        {
            if (token.TokenType is TSqlTokenType.Identifier)
            {
                names.Add(token.Text);
            }
            else if (token.TokenType is TSqlTokenType.QuotedIdentifier)
            {
                names.Add(Unquote(token.Text));
            }
        }

        return names;
    }

    /// <summary>
    /// Rewrites the leading <c>CREATE</c> (or <c>CREATE OR ALTER</c>) of a module definition to <c>ALTER</c>,
    /// keeping everything else, comments included, exactly as written. <c>ALTER</c> keeps the
    /// object's permissions, and works on every SQL Server version from 2016 RTM.
    /// </summary>
    /// <exception cref="FormatException">The text does not start with a CREATE statement.</exception>
    public static string ToAlter(string definition)
    {
        var tokens = Tokenize(definition);
        var create = tokens.FindIndex(t => IsSignificant(t));
        if (create < 0 || tokens[create].TokenType is not TSqlTokenType.Create)
        {
            if (create >= 0 && tokens[create].TokenType is TSqlTokenType.Alter)
            {
                return definition;
            }

            throw new FormatException("The module definition does not start with CREATE.");
        }

        var sb = new StringBuilder();
        for (var i = 0; i < create; i++)
        {
            sb.Append(tokens[i].Text);
        }

        sb.Append("ALTER");
        var next = NextSignificant(tokens, create);
        var afterOr = next < 0 ? -1 : NextSignificant(tokens, next);
        var resume = next >= 0 && tokens[next].TokenType is TSqlTokenType.Or && afterOr >= 0 && tokens[afterOr].TokenType is TSqlTokenType.Alter
            ? afterOr + 1
            : create + 1;

        for (var i = resume; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType is not TSqlTokenType.EndOfFile)
            {
                sb.Append(tokens[i].Text);
            }
        }

        return sb.ToString();
    }

    /// <summary>Escapes text for an <c>N'…'</c> literal.</summary>
    public static string Literal(string value) => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static List<TSqlParserToken> Tokenize(string sql)
    {
        var tokens = new TSql160Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out var errors);
        if (errors.Count > 0)
        {
            throw new FormatException($"T-SQL could not be read: {errors[0].Message}");
        }

        return [.. tokens];
    }

    private static bool IsSignificant(TSqlParserToken token) => token.TokenType is not (
        TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile);

    private static int NextSignificant(List<TSqlParserToken> tokens, int after)
    {
        for (var i = after + 1; i < tokens.Count; i++)
        {
            if (IsSignificant(tokens[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Unquote(string text) =>
        text.Length >= 2 && text[0] == '[' ? text[1..^1].Replace("]]", "]", StringComparison.Ordinal)
        : text.Length >= 2 && text[0] == '"' ? text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
        : text;
}
