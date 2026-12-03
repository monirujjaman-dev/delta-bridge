using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using static DeltaBridge.Core.Tests.ModelBuilder;

namespace DeltaBridge.Core.Tests;

public class SchemaComparerTests
{
    private static readonly SqlDataType Int = Type("int", 4, 10);

    private static Table Customer(params Column[] extra) => Table("dbo.Customer",
        [Col("CustomerId", Int, identity: new IdentitySpec(1, 1)), Col("Email", Type("nvarchar", 200)), .. extra],
        [Pk("PK_Customer", "CustomerId")]);

    [Fact]
    public void Identical_databases_have_no_differences()
    {
        var result = new SchemaComparer().Compare(Db(Customer(), Proc("dbo.p", "CREATE PROC dbo.p AS SELECT 1")), Db(Customer(), Proc("dbo.p", "create proc [dbo].[p] as select 1")));

        Assert.True(result.AreIdentical);
        Assert.Equal(2, result.Count(DiffStatus.Equal));
    }

    [Fact]
    public void Objects_on_one_side_only_are_reported()
    {
        var result = new SchemaComparer().Compare(
            Db(Customer(), View("dbo.v_new", "CREATE VIEW dbo.v_new AS SELECT 1 AS x")),
            Db(Customer(), Table("dbo.Old", [Col("Id", Int)])));

        var created = Assert.Single(result.Objects, o => o.Status == DiffStatus.OnlyInSource);
        Assert.Equal(SchemaObjectType.View, created.Type);

        var dropped = Assert.Single(result.Objects, o => o.Status == DiffStatus.OnlyInTarget);
        Assert.Equal("dbo.Old", dropped.Name.ToString());
        Assert.Equal(ChangeRisk.DataLoss, dropped.Risk);
    }

    [Fact]
    public void Names_match_case_insensitively_by_default()
    {
        var result = new SchemaComparer().Compare(Db(Customer()), Db(Customer() with { Name = new ObjectName("DBO", "customer") }));
        Assert.True(result.AreIdentical);
    }

    [Fact]
    public void Added_column_is_safe_when_nullable()
    {
        var diff = CompareSingle(Customer(Col("Phone", Type("varchar", 20), nullable: true)), Customer());

        Assert.Equal(DiffStatus.Different, diff.Status);
        var change = Assert.Single(diff.Changes);
        Assert.Equal(ChangeKind.Added, change.Kind);
        Assert.Equal(ChangeRisk.None, change.Risk);
    }

    [Fact]
    public void Added_not_null_column_without_default_may_fail()
    {
        var diff = CompareSingle(Customer(Col("Tier", Type("tinyint", 1, 3))), Customer());
        Assert.Equal(ChangeRisk.MayFail, Assert.Single(diff.Changes).Risk);
    }

    [Fact]
    public void Dropped_column_is_data_loss()
    {
        var diff = CompareSingle(Customer(), Customer(Col("LegacyCode", Type("char", 8), nullable: true)));

        var change = Assert.Single(diff.Changes);
        Assert.Equal(ChangeKind.Removed, change.Kind);
        Assert.Equal(ChangeRisk.DataLoss, change.Risk);
    }

    [Theory]
    [InlineData("nvarchar", 200, "nvarchar", 512, ChangeRisk.None)]      // widen
    [InlineData("nvarchar", 512, "nvarchar", 200, ChangeRisk.DataLoss)]  // narrow
    [InlineData("nvarchar", 200, "nvarchar", -1, ChangeRisk.None)]       // to MAX
    [InlineData("varchar", 20, "tinyint", 1, ChangeRisk.DataLoss)]       // different family
    public void Type_change_risk(string fromType, short fromLength, string toType, short toLength, ChangeRisk expected)
    {
        var target = Customer(Col("Value", Type(fromType, fromLength)));
        var source = Customer(Col("Value", Type(toType, toLength)));

        Assert.Equal(expected, CompareSingle(source, target).Risk);
    }

    [Theory]
    [InlineData("tinyint", "int", ChangeRisk.None)]
    [InlineData("bigint", "int", ChangeRisk.DataLoss)]
    public void Integer_widening(string from, string to, ChangeRisk expected) =>
        Assert.Equal(expected, SchemaComparer.TypeChangeRisk(Type(from), Type(to)));

    [Fact]
    public void Decimal_must_keep_integer_digits_and_scale()
    {
        Assert.Equal(ChangeRisk.None, SchemaComparer.TypeChangeRisk(Type("decimal", 9, 10, 2), Type("decimal", 9, 12, 2)));
        Assert.Equal(ChangeRisk.DataLoss, SchemaComparer.TypeChangeRisk(Type("decimal", 9, 10, 2), Type("decimal", 9, 10, 4)));
    }

    [Fact]
    public void Null_to_not_null_may_fail()
    {
        var diff = CompareSingle(Customer(Col("Phone", Type("varchar", 20))), Customer(Col("Phone", Type("varchar", 20), nullable: true)));
        Assert.Equal(ChangeRisk.MayFail, Assert.Single(diff.Changes).Risk);
    }

    [Fact]
    public void System_named_defaults_are_compared_by_expression_only()
    {
        var source = Customer(Col("Created", Type("datetime2", 8, 27, 3), @default: new DefaultConstraint("DF__Customer__Created__1A2B", "(sysutcdatetime())", true)));
        var target = Customer(Col("Created", Type("datetime2", 8, 27, 3), @default: new DefaultConstraint("DF__Customer__Created__9F8E", "(SYSUTCDATETIME())", true)));

        Assert.True(new SchemaComparer().Compare(Db(source), Db(target)).AreIdentical);
    }

    [Fact]
    public void Column_order_is_ignored_unless_asked()
    {
        Column[] ordered = [Col("A", Int), Col("B", Int)];
        Column[] swapped = [Col("B", Int), Col("A", Int)];
        var source = Db(Table("dbo.T", ordered));
        var target = Db(Table("dbo.T", swapped));

        Assert.True(new SchemaComparer().Compare(source, target).AreIdentical);

        var strict = new SchemaComparer(SchemaCompareOptions.Default with { IgnoreColumnOrder = false }).Compare(source, target);
        Assert.Equal(ChangeRisk.Rebuild, Assert.Single(strict.Objects).Risk);
    }

    [Fact]
    public void System_named_primary_keys_match_by_role()
    {
        var source = Customer() with { Indexes = [Pk("PK__Customer__A4AE64D8", "CustomerId") with { IsSystemNamed = true }] };
        var target = Customer() with { Indexes = [Pk("PK__Customer__0B1C2D3E", "CustomerId") with { IsSystemNamed = true }] };

        Assert.True(new SchemaComparer().Compare(Db(source), Db(target)).AreIdentical);
    }

    [Fact]
    public void Index_changes_are_reported()
    {
        var source = Customer() with { Indexes = [Pk("PK_Customer", "CustomerId"), Ix("IX_Email", unique: true, "Email")] };
        var target = Customer() with { Indexes = [Pk("PK_Customer", "CustomerId"), Ix("IX_Email", unique: false, "Email"), Ix("IX_Old", false, "Email")] };

        var diff = CompareSingle(source, target);
        Assert.Contains(diff.Changes, c => c.Kind == ChangeKind.Modified && c.Element == "IX_Email");
        Assert.Contains(diff.Changes, c => c.Kind == ChangeKind.Removed && c.Element == "IX_Old");
    }

    [Fact]
    public void Foreign_key_changes_are_reported()
    {
        var orders = Table("dbo.Orders", [Col("OrderId", Int), Col("CustomerId", Int)]);
        var fk = new ForeignKey("FK_Orders_Customer", ["CustomerId"], N("dbo.Customer"), ["CustomerId"]);

        var added = CompareSingle(orders with { ForeignKeys = [fk] }, orders);
        Assert.Equal(ChangeKind.Added, Assert.Single(added.Changes).Kind);

        var cascade = CompareSingle(orders with { ForeignKeys = [fk with { OnDelete = "CASCADE" }] }, orders with { ForeignKeys = [fk] });
        Assert.Equal(ChangeKind.Modified, Assert.Single(cascade.Changes).Kind);
    }

    [Fact]
    public void Module_type_change_is_reported()
    {
        var result = new SchemaComparer().Compare(
            Db(View("dbo.x", "CREATE VIEW dbo.x AS SELECT 1 AS a")),
            Db(Proc("dbo.x", "CREATE PROC dbo.x AS SELECT 1 AS a")));

        var diff = Assert.Single(result.Objects);
        Assert.Equal(DiffStatus.Different, diff.Status);
        Assert.Contains("drop and create", Assert.Single(diff.Changes).Description);
    }

    [Fact]
    public void Type_filter_limits_what_is_compared()
    {
        var source = Db(Customer(), Proc("dbo.p", "CREATE PROC dbo.p AS SELECT 1"), Function("dbo.f", "CREATE FUNCTION dbo.f() RETURNS INT AS BEGIN RETURN 1 END"));
        var target = Db(View("dbo.v", "CREATE VIEW dbo.v AS SELECT 1 AS a"), Trigger("dbo.tr", "dbo.Customer", "CREATE TRIGGER dbo.tr ON dbo.Customer AFTER INSERT AS SELECT 1"));

        var options = SchemaCompareOptions.Default with { Types = ObjectTypeFilter.StoredProcedures | ObjectTypeFilter.Views };
        var result = new SchemaComparer(options).Compare(source, target);

        Assert.Equal(["dbo.p", "dbo.v"], result.Objects.Select(o => o.Name.ToString()).Order());
    }

    [Fact]
    public void Results_are_sorted_by_type_then_name()
    {
        var source = Db(Proc("dbo.b", "CREATE PROC dbo.b AS SELECT 1"), Table("dbo.Z", [Col("Id", Int)]), Proc("dbo.a", "CREATE PROC dbo.a AS SELECT 1"));
        var result = new SchemaComparer().Compare(source, Db());

        Assert.Equal(["dbo.Z", "dbo.a", "dbo.b"], result.Objects.Select(o => o.Name.ToString()));
    }

    private static ObjectDiff CompareSingle(Table source, Table target) =>
        Assert.Single(new SchemaComparer().Compare(Db(source), Db(target)).Objects);
}
