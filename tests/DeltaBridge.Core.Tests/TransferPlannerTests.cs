using DeltaBridge.Core.Model;
using DeltaBridge.Core.Transfer;
using static DeltaBridge.Core.Tests.ModelBuilder;

namespace DeltaBridge.Core.Tests;

public class TransferPlannerTests
{
    private static readonly SqlDataType Int = Type("int", 4, 10);

    private static TableTransfer Single(Table source, Table target) =>
        Assert.Single(TransferPlanner.Plan(Db(source), Db(target)).Tables);

    [Fact]
    public void Columns_are_matched_by_name_and_computed_and_rowversion_columns_are_left_out()
    {
        var source = Table("dbo.T", [Col("Id", Int), Col("Name", Type("nvarchar", 100)), Col("Version", Type("timestamp", 8))]);
        var target = Table("dbo.T",
            [Col("name", Type("nvarchar", 100)), Col("ID", Int), Col("Version", Type("rowversion", 8)), new Column("Twice", 4, Int, true, Computed: new ComputedSpec("([Id]*(2))", false))],
            [Pk("PK_T", "ID")]);

        var table = Single(source, target);

        Assert.True(table.CanCopy);
        Assert.Equal([("Name", "name"), ("Id", "ID")], table.Columns.Select(c => (c.Source, c.Target)));
        Assert.Equal(["ID"], table.OrderBy.Select(k => k.Name));
    }

    [Fact]
    public void A_required_target_column_missing_from_the_source_stops_the_table()
    {
        var table = Single(Table("dbo.T", [Col("Id", Int)]), Table("dbo.T", [Col("Id", Int), Col("Code", Type("varchar", 10))]));

        Assert.False(table.CanCopy);
        Assert.Contains("Code", table.Problem);
    }

    [Fact]
    public void Optional_target_columns_and_source_only_columns_are_noted()
    {
        var table = Single(
            Table("dbo.T", [Col("Id", Int), Col("Legacy", Int)]),
            Table("dbo.T", [Col("Id", Int), Col("Flag", Type("bit"), @default: new DefaultConstraint("DF", "((0))", false)), Col("Note", Int, nullable: true)]));

        Assert.True(table.CanCopy);
        Assert.Contains("Flag is not in the source; it gets its default.", table.Notes);
        Assert.Contains("Note is not in the source; it gets NULL.", table.Notes);
        Assert.Contains("Legacy is not in the target and is not copied.", table.Notes);
    }

    [Fact]
    public void Tables_missing_from_the_target_cannot_be_copied()
    {
        var plan = TransferPlanner.Plan(Db(Table("dbo.New", [Col("Id", Int)])), Db());

        Assert.False(Assert.Single(plan.Tables).CanCopy);
    }

    [Fact]
    public void Text_is_converted_on_the_source_when_the_bulk_copy_cannot_take_it()
    {
        var number = Col("Status", Type("tinyint", 1, 3));
        var latin = Col("Status", Type("varchar", 20)) with { Collation = "Latin1_General_CI_AS" };
        var other = latin with { Collation = "SQL_Latin1_General_CP1_CI_AS" };

        Assert.Equal("CAST([Status] AS VARCHAR(MAX)) COLLATE Latin1_General_CI_AS", TransferPlanner.Expression(number, latin));
        Assert.Equal("[Status] COLLATE Latin1_General_CI_AS", TransferPlanner.Expression(other, latin));
        Assert.Null(TransferPlanner.Expression(latin, latin));
        Assert.Null(TransferPlanner.Expression(latin, number));
    }

    [Fact]
    public void Identity_and_indexes_to_rebuild_come_from_the_target()
    {
        var columns = new[] { Col("Id", Int, identity: new IdentitySpec(1, 1)), Col("Code", Int) };
        var target = Table("dbo.T", columns, [Pk("PK_T", "Id"), Ix("IX_Code", false, "Code"), Ix("UX_Code", true, "Code")]);

        var table = Single(Table("dbo.T", columns), target);

        Assert.True(table.HasIdentity);
        Assert.Equal(["IX_Code"], table.IndexesToRebuild);
    }
}
