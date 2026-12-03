using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;
using static DeltaBridge.Core.Tests.ModelBuilder;

namespace DeltaBridge.Core.Tests;

public class DataCompareTests
{
    private static readonly SqlDataType Int = Type("int", 4, 10);

    private static TableCompare Single(Table source, Table target, DataCompareOptions? options = null) =>
        Assert.Single(DataComparePlanner.Plan(Db(source), Db(target), options).Tables);

    private static CompareColumn Column(string name, SqlDataType source, SqlDataType target, bool key = false) =>
        new(name, Col(name, source, nullable: true), Col(name, target, nullable: true), key);

    private static TableCompare Plan(params CompareColumn[] columns) => new(N("dbo.T"), [columns[0].Name], "PK_T", columns, []);

    [Fact]
    public void Rows_are_matched_by_the_target_primary_key_and_unusable_columns_are_noted()
    {
        var source = Table("dbo.T", [Col("Id", Int), Col("Name", Type("nvarchar", 100)), Col("Version", Type("timestamp", 8)), Col("ModifiedAt", Type("datetime2", 8)), Col("Old", Int),
            new Column("Twice", 6, Int, true, Computed: new ComputedSpec("([Id]*(2))", false))]);
        var target = Table("dbo.T",
            [Col("name", Type("nvarchar", 100)), Col("ID", Int), Col("Version", Type("rowversion", 8)), Col("ModifiedAt", Type("datetime2", 8)), Col("New", Int, nullable: true),
             new Column("Twice", 6, Int, true, Computed: new ComputedSpec("([Id]*(2))", false))],
            [Pk("PK_T", "ID")]);

        var table = Single(source, target, DataCompareOptions.Default with { IgnoredColumns = ["modifiedat"] });

        Assert.True(table.CanCompare);
        Assert.Equal(["ID"], table.Key);
        Assert.Equal("PK_T", table.KeyName);
        Assert.Equal([("ID", true), ("name", false)], table.Columns.Select(c => (c.Name, c.IsKey)));
        Assert.Contains(table.Notes, n => n.StartsWith("Version is not compared: rowversion", StringComparison.Ordinal));
        Assert.Contains("ModifiedAt is ignored.", table.Notes);
        Assert.Contains("New is only in the target and is not compared.", table.Notes);
        Assert.Contains("Old is only in the source and is not compared.", table.Notes);
        Assert.Contains(table.Notes, n => n.StartsWith("Twice is not compared: it is computed", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_primary_key_a_unique_index_on_not_null_columns_is_used()
    {
        Column[] columns = [Col("Code", Type("varchar", 10)), Col("Maybe", Int, nullable: true), Col("Name", Type("nvarchar", 50))];
        var target = Table("dbo.T", columns, [Ix("UX_Maybe", true, "Maybe"), Ix("UX_Code", true, "Code"), Ix("IX_Name", false, "Name")]);

        var table = Single(Table("dbo.T", columns), target);

        Assert.Equal(["Code"], table.Key);
        Assert.Equal("UX_Code", table.KeyName);
    }

    [Fact]
    public void A_table_without_a_usable_key_or_missing_in_the_target_cannot_be_compared()
    {
        var heap = Single(Table("dbo.T", [Col("A", Int)]), Table("dbo.T", [Col("A", Int, nullable: true)], [Ix("UX_A", true, "A")]));
        Assert.False(heap.CanCompare);
        Assert.Contains("No primary key", heap.Problem);

        var missing = Assert.Single(DataComparePlanner.Plan(Db(Table("dbo.New", [Col("A", Int)], [Pk("PK", "A")])), Db()).Tables);
        Assert.True(missing.MissingInTarget);
        Assert.False(missing.CanCompare);
    }

    [Fact]
    public void Foreign_keys_to_other_tables_are_kept_for_ordering()
    {
        var child = Table("dbo.Child", [Col("Id", Int), Col("ParentId", Int), Col("Up", Int, nullable: true)], [Pk("PK", "Id")],
            [new ForeignKey("FK_Parent", ["ParentId"], N("dbo.Parent"), ["Id"]), new ForeignKey("FK_Self", ["Up"], N("dbo.Child"), ["Id"])]);

        Assert.Equal([N("dbo.Parent")], Single(child, child).References);
    }

    [Fact]
    public void Text_on_either_side_makes_both_sides_hash_text()
    {
        var column = Column("Code", Type("tinyint", 1, 3), Type("varchar", 5));

        var source = RowHash.Value(column, Side.Source);
        var target = RowHash.Value(column, Side.Target);

        Assert.Contains("DATALENGTH", source);
        Assert.Contains("DATALENGTH", target);
        Assert.DoesNotContain("TRY_CONVERT", source);
    }

    [Fact]
    public void A_differing_non_text_type_is_converted_on_the_source_only()
    {
        var column = Column("Amount", Type("decimal", 9, 9, 4), Type("decimal", 5, 5, 2));

        Assert.Contains("TRY_CONVERT(DECIMAL(5, 2), t.[Amount])", RowHash.Value(column, Side.Source));
        Assert.Contains("THEN N'!'", RowHash.Value(column, Side.Source));
        Assert.DoesNotContain("TRY_CONVERT", RowHash.Value(column, Side.Target));
        Assert.Contains(", 3)", RowHash.Value(Column("R", Type("float", 8, 53), Type("float", 8, 53)), Side.Target));
        Assert.Contains(", 121)", RowHash.Value(Column("D", Type("datetime2", 8, 27, 7), Type("datetime2", 8, 27, 7)), Side.Target));
    }

    [Fact]
    public void Rows_use_bounded_text_unless_a_value_can_be_long()
    {
        var narrow = Plan(Column("Id", Int, Int, key: true), Column("Name", Type("nvarchar", 200), Type("nvarchar", 200)));
        var wide = Plan(Column("Id", Int, Int, key: true), Column("Note", Type("nvarchar", -1), Type("nvarchar", -1)));
        var many = Plan(Column("Id", Int, Int, key: true), Column("A", Type("varchar", 3000), Type("varchar", 3000)), Column("B", Type("varchar", 3000), Type("varchar", 3000)));

        Assert.Equal("4000", RowHash.Width(narrow));
        Assert.Equal("MAX", RowHash.Width(wide));
        Assert.Equal("MAX", RowHash.Width(many));
        Assert.Contains("NVARCHAR(4000)", RowHash.ChunkQuery(narrow, Side.Source, 10));
    }

    [Fact]
    public void The_chunk_query_hashes_each_row_once_and_the_row_query_hashes_only_chunks_it_reads()
    {
        var table = Plan(Column("Id", Int, Int, key: true), Column("Name", Type("nvarchar", 200), Type("nvarchar", 200)));

        var chunks = RowHash.ChunkQuery(table, Side.Source, 10);
        var rows = RowHash.RowQuery(table, Side.Target, 10, [3, 7]);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(chunks, "HASHBYTES"));
        Assert.Contains("% 10 AS b", chunks);
        Assert.Contains("CASE WHEN ABS(CAST(CHECKSUM(", rows);
        Assert.Contains("% 10 IN (3, 7)", rows);
        Assert.DoesNotContain("WHERE", RowHash.RowQuery(table, Side.Target, 10, null));
    }

    [Fact]
    public void Literals_suit_the_target_column_type()
    {
        Assert.Equal("NULL", SqlLiteral.Format(null, Int));
        Assert.Equal("N'O''Brien'", SqlLiteral.Format("O'Brien", Type("nvarchar", 100)));
        Assert.Equal("'abc'", SqlLiteral.Format("abc", Type("varchar", 10)));
        Assert.Equal("0x00AB", SqlLiteral.Format(new byte[] { 0, 0xAB }, Type("varbinary", 10)));
        Assert.Equal("'2026-01-02T03:04:05.123'", SqlLiteral.Format(new DateTime(2026, 1, 2, 3, 4, 5, 123), Type("datetime", 8)));
        Assert.Equal("'2026-01-02'", SqlLiteral.Format(new DateTime(2026, 1, 2), Type("date", 3)));
        Assert.Equal("'2026-01-02T03:04:05.1230000'", SqlLiteral.Format(new DateTime(2026, 1, 2, 3, 4, 5, 123), Type("datetime2", 8)));
        Assert.Equal("0.1E0", SqlLiteral.Format(0.1d, Type("float", 8)));
        Assert.Equal("1E+20", SqlLiteral.Format(1e20d, Type("float", 8)));
        Assert.Equal("12.5000", SqlLiteral.Format(12.5000m, Type("decimal", 9, 19, 4)));
        Assert.Equal("1", SqlLiteral.Format(true, Type("bit", 1)));
        Assert.Equal("'03:04:05.0000000'", SqlLiteral.Format(new TimeSpan(3, 4, 5), Type("time", 5)));
    }

    [Fact]
    public void Value_equality_and_key_order_follow_the_values()
    {
        Assert.True(DataValue.AreEqual(1.50m, 1.5m));
        Assert.False(DataValue.AreEqual("a", "A"));
        Assert.True(DataValue.AreEqual(new byte[] { 1 }, new byte[] { 1 }));
        Assert.False(DataValue.AreEqual(null, ""));

        var keys = new[] { new RowKey("10", [10]), new RowKey("9", [9]), new RowKey("100", [100]) }.Order(DataValue.KeyOrder);
        Assert.Equal([9, 10, 100], keys.Select(k => (int)k.Values[0]));
    }

    [Fact]
    public void Parents_are_synced_before_the_tables_that_reference_them()
    {
        TableDataResult Result(string name, params string[] references) =>
            new(new TableCompare(N(name), ["Id"], "PK", [], []) { References = [.. references.Select(N)] }, DataTableState.Different);

        var ordered = DataSyncService.Order([Result("dbo.A", "dbo.C"), Result("dbo.B"), Result("dbo.C", "dbo.B"), Result("dbo.D", "dbo.E")]);

        Assert.Equal(["B", "C", "A", "D"], ordered.Select(t => t.Table.Name.Name));
    }
}
