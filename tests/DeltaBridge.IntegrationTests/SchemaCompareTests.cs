using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;

namespace DeltaBridge.IntegrationTests;

public class SchemaCompareTests(SqlServerFixture sql)
{
    private readonly SqlCatalogReader _reader = new();

    [Fact]
    public async Task Catalog_reader_reads_every_object_type()
    {
        sql.RequireSqlServer();

        var model = await _reader.ReadAsync(sql.SourceConnectionString, ObjectTypeFilter.All, TestContext.Current.CancellationToken);

        Assert.True(model.Info.IsSupported);
        Assert.Equal("Source", model.Info.DatabaseName);
        Assert.Equal(["dbo.Customer", "dbo.LoyaltyTier", "dbo.Orders", "dbo.Product", "dbo.Supplier", "dbo.SupplierContact"], model.Tables.Select(t => t.Name.ToString()).Order());
        Assert.Equal(2, model.Modules.Count(m => m.Type == SchemaObjectType.View));
        Assert.Equal(2, model.Modules.Count(m => m.Type == SchemaObjectType.StoredProcedure));
        Assert.Single(model.Modules, m => m.Type == SchemaObjectType.Function);
        Assert.Equal(2, model.Modules.Count(m => m.Type == SchemaObjectType.Trigger));
        Assert.Equal("dbo.Orders", model.Modules.Single(m => m.Name.Name == "trg_Orders_Audit").Parent?.ToString());

        var view = model.Modules.Single(m => m.Name.Name == "vw_CustomerOrders");
        Assert.Equal(["dbo.Customer", "dbo.Orders"], view.References.Select(r => r.ToString()).Order());

        var customer = model.Tables.Single(t => t.Name.Name == "Customer");
        var id = customer.Columns.Single(c => c.Name == "CustomerId");
        Assert.Equal(new IdentitySpec(1, 1), id.Identity);
        Assert.Equal("NVARCHAR(256)", customer.Columns.Single(c => c.Name == "Email").DataType.ToString());
        Assert.Equal("DF_Customer_LoyaltyTier", customer.Columns.Single(c => c.Name == "LoyaltyTier").Default?.Name);
        Assert.True(customer.Columns.Single(c => c.Name == "CreatedAt").Default?.IsSystemNamed);
        Assert.Equal("PK_Customer", customer.PrimaryKey?.Name);

        var emailIndex = customer.Indexes.Single(i => i.Name == "IX_Customer_Email");
        Assert.True(emailIndex.IsUnique);
        Assert.Equal(["FirstName", "LastName"], emailIndex.IncludedColumns);

        var orders = model.Tables.Single(t => t.Name.Name == "Orders");
        Assert.Equal("dbo.Customer", Assert.Single(orders.ForeignKeys).ReferencedTable.ToString());
        Assert.True(orders.Columns.Single(c => c.Name == "TotalWithTax").Computed?.IsPersisted);
        var dateIndex = orders.Indexes.Single(i => i.Name == "IX_Orders_Date");
        Assert.True(dateIndex.KeyColumns[0].IsDescending);
        Assert.NotNull(dateIndex.Filter);

        var tier = model.Tables.Single(t => t.Name.Name == "LoyaltyTier");
        Assert.True(Assert.Single(tier.CheckConstraints).IsSystemNamed);
    }

    [Fact]
    public async Task Compare_finds_the_expected_differences()
    {
        sql.RequireSqlServer();

        var result = await new CompareService(_reader).CompareAsync(
            sql.SourceConnectionString, sql.TargetConnectionString, SchemaCompareOptions.Default, TestContext.Current.CancellationToken);

        var status = result.Objects.ToDictionary(o => o.Name.ToString(), o => o.Status);
        Assert.Equal(DiffStatus.Different, status["dbo.Customer"]);
        Assert.Equal(DiffStatus.Different, status["dbo.Orders"]);
        Assert.Equal(DiffStatus.Equal, status["dbo.Product"]);
        Assert.Equal(DiffStatus.OnlyInSource, status["dbo.LoyaltyTier"]);
        Assert.Equal(DiffStatus.OnlyInTarget, status["dbo.OrderAudit_old"]);
        Assert.Equal(DiffStatus.Different, status["dbo.vw_CustomerOrders"]);
        Assert.Equal(DiffStatus.OnlyInSource, status["sales.vw_MonthlyRevenue"]);
        Assert.Equal(DiffStatus.Equal, status["dbo.usp_GetCustomer"]); // formatting and comments only
        Assert.Equal(DiffStatus.Different, status["dbo.usp_PlaceOrder"]);
        Assert.Equal(DiffStatus.OnlyInTarget, status["dbo.usp_LegacyExport"]);
        Assert.Equal(DiffStatus.Equal, status["dbo.fn_OrderTotal"]);
        Assert.Equal(DiffStatus.Equal, status["dbo.trg_Orders_Audit"]);
        Assert.Equal(DiffStatus.Different, status["dbo.Supplier"]); // identity added
        Assert.Equal(DiffStatus.Equal, status["dbo.SupplierContact"]);
        Assert.Equal(DiffStatus.Equal, status["dbo.trg_Supplier_Touch"]);

        var customer = result.Objects.Single(o => o.Name.Name == "Customer");
        Assert.Contains(customer.Changes, c => c.Element == "Email" && c.Risk == ChangeRisk.None);         // widened
        Assert.Contains(customer.Changes, c => c.Element == "LoyaltyTier" && c.Kind == ChangeKind.Added);
        Assert.Contains(customer.Changes, c => c.Element == "IX_Customer_Email" && c.Kind == ChangeKind.Added);

        var orders = result.Objects.Single(o => o.Name.Name == "Orders");
        Assert.Equal(ChangeRisk.DataLoss, orders.Risk);
        Assert.Contains(orders.Changes, c => c.Element == "LegacyCode" && c.Kind == ChangeKind.Removed);
        Assert.Contains(orders.Changes, c => c.Element == "Status" && c.Risk == ChangeRisk.DataLoss);
        Assert.Contains(orders.Changes, c => c.Element == "IX_Orders_Date"); // filter differs
    }

    [Fact]
    public async Task Type_filter_reads_only_the_requested_types()
    {
        sql.RequireSqlServer();

        var model = await _reader.ReadAsync(sql.SourceConnectionString, ObjectTypeFilter.Views | ObjectTypeFilter.Triggers, TestContext.Current.CancellationToken);

        Assert.Empty(model.Tables);
        Assert.All(model.Modules, m => Assert.True(m.Type is SchemaObjectType.View or SchemaObjectType.Trigger));
        Assert.Equal(4, model.Modules.Count);
    }

    [Fact]
    public async Task Scripted_tables_recreate_an_identical_schema()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;

        var source = await _reader.ReadAsync(sql.SourceConnectionString, ObjectTypeFilter.Tables, ct);
        await sql.CreateDatabaseAsync("RoundTrip");
        var roundTrip = sql.ConnectionString("RoundTrip");

        foreach (var table in OrderByDependencies(source.Tables))
        {
            await SqlServerFixture.ExecuteAsync(roundTrip, ObjectScripter.ScriptTable(table, source.Info.Collation));
        }

        var copy = await _reader.ReadAsync(roundTrip, ObjectTypeFilter.Tables, ct);
        var result = new SchemaComparer(SchemaCompareOptions.Default with { Types = ObjectTypeFilter.Tables, IgnoreColumnOrder = false }).Compare(source, copy);

        Assert.True(result.AreIdentical, string.Join(Environment.NewLine, result.Differences.SelectMany(d => d.Changes.Select(c => $"{d.Name}: {c.Description}"))));
    }

    private static IEnumerable<Table> OrderByDependencies(IReadOnlyList<Table> tables)
    {
        var done = new HashSet<ObjectName>(ObjectName.IgnoreCase);
        var pending = tables.ToList();
        while (pending.Count > 0)
        {
            var ready = pending.First(t => t.ForeignKeys.All(fk => done.Contains(fk.ReferencedTable) || ObjectName.IgnoreCase.Equals(fk.ReferencedTable, t.Name)));
            pending.Remove(ready);
            done.Add(ready.Name);
            yield return ready;
        }
    }
}
