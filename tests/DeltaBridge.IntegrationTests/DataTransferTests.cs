using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Transfer;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.IntegrationTests;

public class DataTransferTests(SqlServerFixture sql)
{
    /// <summary>Rows for a database with the Source schema; a gap in Supplier ids checks that identity values are kept.</summary>
    internal const string SourceRows = """
        INSERT INTO dbo.LoyaltyTier (LoyaltyTierId, Name, MinSpend) VALUES (0, N'Basic', 0), (1, N'Gold', 1000);
        WITH n AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
        INSERT INTO dbo.Customer (FirstName, LastName, Email, LoyaltyTier) SELECT N'First' + CAST(n AS nvarchar(10)), N'Last', N'user' + CAST(n AS nvarchar(10)) + N'@example.com', n % 2 FROM n;
        INSERT INTO dbo.Customer (FirstName, LastName, Email) VALUES (N'Long', N'Email', REPLICATE(N'x', 120) + N'@example.com');
        WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
        INSERT INTO dbo.Orders (CustomerId, OrderDate, Status, Total) SELECT (n % 500) + 1, DATEADD(day, n % 365, '2026-01-01'), n % 3, n * 1.5 FROM n;
        INSERT INTO dbo.Product (Sku, Price) VALUES ('A-1', 10), ('B-2', 20);
        INSERT INTO dbo.Supplier (Name) VALUES (N'Northwind'), (N'Contoso');
        DELETE FROM dbo.Supplier WHERE SupplierId = 1;
        INSERT INTO dbo.Supplier (Name) VALUES (N'Fabrikam');
        INSERT INTO dbo.SupplierContact (SupplierContactId, SupplierId, Email) VALUES (1, 2, N'a@contoso.example'), (2, 3, N'b@fabrikam.example');
        """;

    private static readonly string[] Tables = ["dbo.LoyaltyTier", "dbo.Customer", "dbo.Orders", "dbo.Product", "dbo.Supplier", "dbo.SupplierContact"];

    private readonly DataTransferService _service = new(new SqlCatalogReader());

    [Fact]
    public async Task Replace_copies_every_row_and_leaves_constraints_trusted()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var source = await CreateAsync("XferSource", SampleSchemas.Source, SourceRows);
        var target = await CreateAsync("XferTarget", SampleSchemas.Source,
            "INSERT INTO dbo.Customer (FirstName, LastName, Email) VALUES (N'Old', N'Row', N'old@example.com'); INSERT INTO dbo.Supplier (Name) VALUES (N'Old');");

        var plan = await _service.PlanAsync(source, target, ct);
        Assert.All(plan.Tables, t => Assert.True(t.CanCopy, t.Problem));
        Assert.Equal(20000, plan.Tables.Single(t => t.Name.Name == "Orders").EstimatedRows);

        var updates = new List<TableProgress>();
        var options = TransferOptions.Default with { RebuildIndexesFromRows = 1, ProgressEvery = 5000, BatchSize = 4000 };
        var result = await _service.RunAsync(source, target, plan.Tables, options, new ImmediateProgress<TableProgress>(updates.Add), cancellationToken: ct);

        Assert.True(result.Succeeded, string.Join("; ", result.Tables.Select(t => $"{t.Table} {t.State} {t.Error}")));
        Assert.Equal(20000 + 501 + 2 + 2 + 2 + 2, result.RowsCopied);
        Assert.Contains(updates, u => u.Table.Name == "Orders" && u.State == TableState.Copying && u.RowsCopied == 10000);

        foreach (var table in Tables)
        {
            Assert.Equal(await ScalarAsync(source, $"SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM {table}"), await ScalarAsync(target, $"SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM {table}"));
        }

        Assert.Equal(3L, await ScalarAsync(target, "SELECT MAX(SupplierId) FROM dbo.Supplier"));
        Assert.Equal(0L, await ScalarAsync(target, "SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1"));
        Assert.Equal(0L, await ScalarAsync(target, "SELECT COUNT(*) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1"));
        Assert.Equal(0L, await ScalarAsync(target, "SELECT COUNT(*) FROM sys.triggers WHERE is_disabled = 1"));
        Assert.Equal(0L, await ScalarAsync(target, "SELECT COUNT(*) FROM sys.indexes WHERE is_disabled = 1"));

        // New rows continue after the copied identity values.
        Assert.Equal(502L, await ScalarAsync(target, "INSERT INTO dbo.Customer (FirstName, LastName, Email) VALUES (N'New', N'Row', N'new@example.com'); SELECT SCOPE_IDENTITY();"));
    }

    [Fact]
    public async Task A_failing_table_is_rolled_back_and_the_others_still_load()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var source = await CreateAsync("XferSource2", SampleSchemas.Source, SourceRows);
        var target = await CreateAsync("XferTarget2", SampleSchemas.Target, SyncScriptTests.TargetRows); // Email is NVARCHAR(100) here

        var plan = await _service.PlanAsync(source, target, ct);
        Assert.False(plan.Tables.Single(t => t.Name.Name == "LoyaltyTier").CanCopy);
        Assert.Contains(plan.Tables.Single(t => t.Name.Name == "Customer").Notes, n => n.StartsWith("LoyaltyTier is not in the target", StringComparison.Ordinal));

        var log = new List<TransferLogEntry>();
        var result = await _service.RunAsync(source, target, plan.Tables, TransferOptions.Default, log: new ImmediateProgress<TransferLogEntry>(log.Add), cancellationToken: ct);

        var states = result.Tables.ToDictionary(t => t.Table.Name, t => t.State);
        var summary = string.Join("; ", result.Tables.Select(t => $"{t.Table} {t.State} {t.Error}"));
        Assert.True(states["Orders"] == TableState.Done && states["Supplier"] == TableState.Done, summary);
        Assert.Equal(TableState.Failed, states["Customer"]);
        Assert.Equal(TableState.Skipped, states["LoyaltyTier"]);
        Assert.Equal(TableState.Done, states["Orders"]);
        Assert.Equal(TableState.Done, states["Supplier"]);
        Assert.False(result.Succeeded);

        Assert.Equal(2L, await ScalarAsync(target, "SELECT COUNT(*) FROM dbo.Customer"));   // rolled back to how it was
        Assert.Equal(20000L, await ScalarAsync(target, "SELECT COUNT(*) FROM dbo.Orders"));

        // Orders now point at customers the target lacks: the key is on again, but not trusted, and the log says so.
        Assert.Equal(1L, await ScalarAsync(target, "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_Orders_Customer' AND is_disabled = 0 AND is_not_trusted = 1"));
        Assert.Contains(log, l => l.Level == LogLevel.Warning && l.Text.Contains("FK_Orders_Customer", StringComparison.Ordinal));
    }

    private async Task<string> CreateAsync(string name, string schema, string rows)
    {
        await sql.CreateDatabaseAsync(name);
        var connectionString = sql.ConnectionString(name);
        await SqlServerFixture.ExecuteAsync(connectionString, schema);
        await SqlServerFixture.ExecuteAsync(connectionString, rows);
        return connectionString;
    }

    private static async Task<long> ScalarAsync(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value)
        {
            lock (this)
            {
                report(value);
            }
        }
    }
}
