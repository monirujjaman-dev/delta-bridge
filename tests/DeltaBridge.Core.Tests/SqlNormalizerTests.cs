using DeltaBridge.Core.Compare;

namespace DeltaBridge.Core.Tests;

public class SqlNormalizerTests
{
    private static readonly SqlNormalizer Normalizer = new(SchemaCompareOptions.Default);

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1", "create   procedure dbo.p\r\nas\r\n    select 1")]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1", "CREATE PROCEDURE [dbo].[p] AS SELECT 1")]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1", "-- header comment\nCREATE PROCEDURE dbo.p AS /* inline */ SELECT 1")]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1", "CREATE OR ALTER PROCEDURE dbo.p AS SELECT 1")]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1", "ALTER PROCEDURE dbo.p AS SELECT 1")]
    public void Cosmetic_differences_are_ignored(string a, string b) =>
        Assert.Equal(Normalizer.Normalize(a), Normalizer.Normalize(b));

    [Fact]
    public void String_literals_are_compared_exactly()
    {
        var a = Normalizer.Normalize("CREATE VIEW v AS SELECT 'New' AS s");
        var b = Normalizer.Normalize("CREATE VIEW v AS SELECT 'new' AS s");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Whitespace_inside_string_literals_is_kept()
    {
        var a = Normalizer.Normalize("SELECT N'a  b'");
        var b = Normalizer.Normalize("SELECT N'a b'");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Real_code_changes_are_detected()
    {
        var a = Normalizer.Normalize("CREATE FUNCTION f() RETURNS INT AS BEGIN RETURN 1 END");
        var b = Normalizer.Normalize("CREATE FUNCTION f() RETURNS INT AS BEGIN RETURN 2 END");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Comments_count_when_not_ignored()
    {
        var strict = new SqlNormalizer(SchemaCompareOptions.Default with { IgnoreComments = false });
        Assert.NotEqual(strict.Normalize("SELECT 1 -- a"), strict.Normalize("SELECT 1 -- b"));
    }

    [Fact]
    public void Identifier_case_counts_when_case_sensitive()
    {
        var strict = new SqlNormalizer(SchemaCompareOptions.Default with { CaseSensitiveIdentifiers = true });
        Assert.NotEqual(strict.Normalize("SELECT Name FROM t"), strict.Normalize("SELECT name FROM t"));
        Assert.Equal(strict.Normalize("select Name from t"), strict.Normalize("SELECT Name FROM t"));
    }
}
