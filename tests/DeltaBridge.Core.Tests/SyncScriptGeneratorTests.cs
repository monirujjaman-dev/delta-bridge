using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;
using DeltaBridge.Core.Sync;
using static DeltaBridge.Core.Tests.ModelBuilder;

namespace DeltaBridge.Core.Tests;

public class SyncScriptGeneratorTests
{
    private static readonly SqlDataType Int = Type("int", 4, 10);

    private static Table Parent(bool identity = true, params TableIndex[] extraIndexes) => Table("dbo.Parent",
        [Col("ParentId", Int, identity: identity ? new IdentitySpec(1, 1) : null), Col("Code", Type("varchar", 10))],
        [Pk("PK_Parent", "ParentId"), .. extraIndexes]);

    private static Table Child(params Column[] extra) => Table("dbo.Child",
        [Col("ChildId", Int), Col("ParentId", Int), .. extra],
        [Pk("PK_Child", "ChildId")],
        [new ForeignKey("FK_Child_Parent", ["ParentId"], N("dbo.Parent"), ["ParentId"])]);

    private static SyncScript Sync(DatabaseModel source, DatabaseModel target, SchemaCompareOptions? options = null, Func<ObjectDiff, bool>? select = null)
    {
        var comparison = new SchemaComparer(options).Compare(source, target);
        return new SyncScriptGenerator().Generate(comparison, comparison.Differences.Where(select ?? (_ => true)));
    }

    private static string Sql(SyncScript script) => string.Join(Environment.NewLine, script.Steps.SelectMany(s => s.Batches));

    [Fact]
    public void Nothing_selected_gives_an_empty_script()
    {
        var script = Sync(Db(Parent()), Db(), select: _ => false);

        Assert.True(script.IsEmpty);
        Assert.Empty(script.Warnings);
    }

    [Fact]
    public void New_tables_are_created_before_their_foreign_keys_are_added()
    {
        var script = Sync(Db(Child(), Parent()), Db());

        Assert.Equal(["Create table dbo.Child", "Create table dbo.Parent", "Add foreign key"], script.Steps.Select(s => s.Title));
        Assert.DoesNotContain("FOREIGN KEY", script.Steps[0].Batches[0]);
        Assert.Contains("REFERENCES [dbo].[Parent] ([ParentId])", script.Steps[2].Batches[0]);
    }

    [Fact]
    public void A_column_used_by_a_check_is_altered_between_dropping_and_adding_the_check()
    {
        var check = new CheckConstraint("CK_Child_Qty", "([Qty]>(0))");
        var source = Table("dbo.Child", [Col("ChildId", Int), Col("Qty", Type("bigint", 8, 19))], [Pk("PK_Child", "ChildId")], checks: [check]);
        var target = Table("dbo.Child", [Col("ChildId", Int), Col("Qty", Int)], [Pk("PK_Child", "ChildId")], checks: [check]);

        var sql = Sql(Sync(Db(source), Db(target)));

        var drop = sql.IndexOf("DROP CONSTRAINT [CK_Child_Qty]", StringComparison.Ordinal);
        var alter = sql.IndexOf("ALTER COLUMN [Qty] BIGINT NOT NULL", StringComparison.Ordinal);
        var add = sql.IndexOf("ADD CONSTRAINT [CK_Child_Qty] CHECK", StringComparison.Ordinal);
        Assert.True(drop >= 0 && drop < alter && alter < add, sql);
    }

    [Fact]
    public void Constraints_are_added_in_a_later_batch_than_the_column_change()
    {
        var source = Table("dbo.T", [Col("Id", Int), Col("Status", Type("tinyint", 1, 3))], [Pk("PK_T", "Id"), Ix("IX_T_Status", false, "Status")]);
        var target = Table("dbo.T", [Col("Id", Int), Col("Status", Type("varchar", 20))], [Pk("PK_T", "Id"), Ix("IX_T_Status", false, "Status")]);

        var step = Assert.Single(Sync(Db(source), Db(target)).Steps);

        Assert.Equal(2, step.Batches.Count);
        Assert.Contains("DROP INDEX [IX_T_Status]", step.Batches[0]);
        Assert.Contains("ALTER COLUMN [Status] TINYINT", step.Batches[0]);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T_Status]", step.Batches[1]);
    }

    [Fact]
    public void Dropping_a_column_drops_its_default_first()
    {
        var target = Table("dbo.T", [Col("Id", Int), Col("Flag", Type("bit"), @default: new DefaultConstraint("DF_T_Flag", "((0))", false))]);
        var source = Table("dbo.T", [Col("Id", Int)]);

        var script = Sync(Db(source), Db(target));
        var sql = Sql(script);

        Assert.True(sql.IndexOf("DROP CONSTRAINT [DF_T_Flag]", StringComparison.Ordinal) < sql.IndexOf("DROP COLUMN [Flag]", StringComparison.Ordinal));
        Assert.Contains(script.Warnings, w => w.Level == WarningLevel.DataLoss && w.Title == "Drop column dbo.T.Flag");
    }

    [Fact]
    public void Identity_change_rebuilds_the_table_and_keeps_incoming_keys_and_triggers()
    {
        var trigger = Trigger("dbo.trg_Parent", "dbo.Parent", "CREATE TRIGGER dbo.trg_Parent ON dbo.Parent AFTER INSERT AS SET NOCOUNT ON;");
        var script = Sync(Db(Parent(identity: true), Child(), trigger), Db(Parent(identity: false), Child(), trigger), select: d => d.Name.Name == "Parent");

        Assert.Equal(["Drop foreign key", "Rebuild table dbo.Parent", "Add foreign key", "Create trigger dbo.trg_Parent"], script.Steps.Select(s => s.Title));
        var rebuild = script.Steps[1];
        Assert.Contains("SET IDENTITY_INSERT [dbo].[tmp_db_Parent] ON;", rebuild.Batches[1]);
        Assert.Contains("EXEC sp_rename N'[dbo].[tmp_db_Parent]', N'Parent';", rebuild.Batches[2]);
        Assert.Contains("ADD CONSTRAINT [PK_Parent] PRIMARY KEY", rebuild.Batches[3]);
        Assert.Contains(script.Warnings, w => w.Title == "Table rebuild · dbo.Parent");
        Assert.False(script.HasBlockers);
    }

    [Fact]
    public void Rebuild_is_blocked_when_triggers_were_not_compared()
    {
        var options = SchemaCompareOptions.Default with { Types = ObjectTypeFilter.Tables };

        var script = Sync(Db(Parent(identity: true)), Db(Parent(identity: false)), options);

        Assert.True(script.HasBlockers);
    }

    [Fact]
    public void Changing_a_primary_key_drops_and_restores_keys_that_point_at_it()
    {
        var source = Table("dbo.Parent", [Col("ParentId", Int), Col("Code", Type("varchar", 10))], [Pk("PK_Parent_New", "ParentId")]);

        var script = Sync(Db(source, Child()), Db(Parent(identity: false), Child()), select: d => d.Name.Name == "Parent");
        var sql = Sql(script);

        Assert.Equal(["Drop foreign key", "Alter table dbo.Parent", "Add foreign key"], script.Steps.Select(s => s.Title));
        Assert.Contains("DROP CONSTRAINT [PK_Parent]", sql);
        Assert.Contains("ADD CONSTRAINT [PK_Parent_New] PRIMARY KEY", sql);
        Assert.Contains("ADD CONSTRAINT [FK_Child_Parent]", script.Steps[2].Batches[0]);
    }

    [Fact]
    public void Dropping_a_table_that_an_unselected_table_still_references_is_a_blocker()
    {
        var script = Sync(Db(Child() with { ForeignKeys = [] }), Db(Parent(), Child()), select: d => d.Name.Name == "Parent");

        var blocker = Assert.Single(script.Warnings, w => w.Level == WarningLevel.Blocker);
        Assert.Contains("dbo.Child", blocker.Title);
        Assert.Contains(script.Steps, s => s.Title == "Drop table dbo.Parent");
    }

    [Fact]
    public void A_foreign_key_to_a_table_that_is_not_selected_is_a_blocker()
    {
        var script = Sync(Db(Parent(), Child()), Db(), select: d => d.Name.Name == "Child");

        Assert.Contains(script.Warnings, w => w.Level == WarningLevel.Blocker && w.Title == "dbo.Parent is missing");
    }

    [Fact]
    public void Modules_are_created_after_what_they_use_and_dropped_before()
    {
        var function = Function("dbo.fn_Rate", "CREATE FUNCTION dbo.fn_Rate() RETURNS INT AS BEGIN RETURN 1 END");
        var view = View("dbo.v_Top", "CREATE VIEW dbo.v_Top AS SELECT * FROM dbo.v_Base") with { References = [N("dbo.v_Base")] };
        var baseView = View("dbo.v_Base", "CREATE VIEW dbo.v_Base AS SELECT dbo.fn_Rate() AS r") with { References = [N("dbo.fn_Rate")] };

        var created = Sync(Db(view, baseView, function), Db());
        var dropped = Sync(Db(), Db(view, baseView, function));

        Assert.Equal(["Create function dbo.fn_Rate", "Create view dbo.v_Base", "Create view dbo.v_Top"], created.Steps.Select(s => s.Title));
        Assert.Equal(["Drop view dbo.v_Top", "Drop view dbo.v_Base", "Drop function dbo.fn_Rate"], dropped.Steps.Select(s => s.Title));
    }

    [Fact]
    public void Changed_modules_are_altered_so_permissions_survive()
    {
        var script = Sync(
            Db(Proc("dbo.p", "-- note\nCREATE OR ALTER PROCEDURE dbo.p AS SELECT 2")),
            Db(Proc("dbo.p", "CREATE PROCEDURE dbo.p AS SELECT 1")));

        Assert.Equal("-- note\nALTER PROCEDURE dbo.p AS SELECT 2", Assert.Single(Assert.Single(script.Steps).Batches));
    }

    [Fact]
    public void Objects_in_a_new_schema_get_the_schema_first()
    {
        var script = Sync(Db(View("sales.v", "CREATE VIEW sales.v AS SELECT 1 AS x")), Db());

        Assert.Equal(["Create schema sales", "Create view sales.v"], script.Steps.Select(s => s.Title));
    }

    [Fact]
    public void Encrypted_source_modules_cannot_be_scripted()
    {
        var script = Sync(Db(new SqlModule(N("dbo.secret"), SchemaObjectType.StoredProcedure, null)), Db());

        Assert.True(script.HasBlockers);
        Assert.True(script.IsEmpty);
    }

    [Fact]
    public void Rendered_script_checks_the_database_and_stops_at_the_first_error()
    {
        var sql = Sync(Db(Parent()), Db()).ToSql();

        Assert.Contains("IF DB_NAME() <> N'TestDb'", sql);
        Assert.Contains("BEGIN TRANSACTION;", sql);
        Assert.Contains("IF @@ERROR <> 0 AND @@TRANCOUNT > 0 ROLLBACK TRANSACTION; IF @@TRANCOUNT = 0 SET NOEXEC ON;", sql);
        Assert.EndsWith("GO" + Environment.NewLine, sql);
    }

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT 1", "ALTER VIEW v AS SELECT 1")]
    [InlineData("create or alter procedure p as select 'CREATE'", "ALTER procedure p as select 'CREATE'")]
    [InlineData("/* CREATE */\r\nCREATE TRIGGER t ON x AFTER INSERT AS SELECT 1", "/* CREATE */\r\nALTER TRIGGER t ON x AFTER INSERT AS SELECT 1")]
    public void Create_becomes_alter(string definition, string expected) =>
        Assert.Equal(expected, SqlText.ToAlter(definition));

    [Fact]
    public void Identifiers_ignore_string_literals() =>
        Assert.Equal(["Status", "Code"], SqlText.Identifiers("([Status]>(0) AND Code <> 'Qty')"));

    [Fact]
    public void Row_counts_read_naturally() =>
        Assert.Equal("1 row holds values", new SyncWarning(WarningLevel.DataLoss, null, "t", "d") { CountLabel = "rows hold values", AffectedRows = 1 }.AffectedRowsText);
}
