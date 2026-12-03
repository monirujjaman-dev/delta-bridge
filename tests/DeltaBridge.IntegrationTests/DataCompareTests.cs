using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Sync;
using DeltaBridge.Core.Transfer;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.IntegrationTests;

public class DataCompareTests(SqlServerFixture sql)
{
    /// <summary>Changes made to a copy of the source, and what the compare must find.</summary>
    private const string Changes = """
        UPDATE dbo.Orders SET Total = Total + 1 WHERE OrderId IN (5, 6, 7);
        UPDATE dbo.Customer SET Phone = '555-0100' WHERE CustomerId = 10;
        UPDATE dbo.Customer SET FirstName = N'first11' WHERE CustomerId = 11;  -- only the case differs
        DELETE FROM dbo.Orders WHERE OrderId IN (100, 101);
        SET IDENTITY_INSERT dbo.Orders ON;
        INSERT INTO dbo.Orders (OrderId, CustomerId, OrderDate, Status, Total) VALUES (90001, 1, '2026-06-01', 1, 9.99);
        SET IDENTITY_INSERT dbo.Orders OFF;
        DELETE FROM dbo.SupplierContact WHERE SupplierContactId = 2;
        INSERT INTO dbo.Product (Sku, Price) VALUES ('Z-9', 5);
        """;

    private readonly DataCompareService _compare = new(new SqlCatalogReader());
    private readonly DataSyncService _sync = new();

    [Fact]
    public async Task Fast_and_exact_modes_find_the_same_rows_and_a_sync_fixes_them()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var (source, target) = await CreatePairAsync("Dc1", ct);

        var fast = await CompareAsync(source, target, DataCompareOptions.Default with { ChunkSize = 1000 }, ct);
        var exact = await CompareAsync(source, target, DataCompareOptions.Default with { Mode = DataCompareMode.Exact }, ct);

        foreach (var result in new[] { fast, exact })
        {
            var tables = result.Tables.ToDictionary(t => t.Table.Name.Name);
            Assert.Equal(["5", "6", "7"], tables["Orders"].Different.Select(k => k.ToString()));
            Assert.Equal(["100", "101"], tables["Orders"].SourceOnly.Select(k => k.ToString()));
            Assert.Equal(["90001"], tables["Orders"].TargetOnly.Select(k => k.ToString()));
            Assert.Equal(20000 - 5, tables["Orders"].Identical);
            Assert.Equal(["10", "11"], tables["Customer"].Different.Select(k => k.ToString()));
            Assert.Equal(["2"], tables["SupplierContact"].SourceOnly.Select(k => k.ToString()));
            Assert.Equal(["3"], tables["Product"].TargetOnly.Select(k => k.ToString()));
            Assert.Equal(DataTableState.Identical, tables["Supplier"].State);
            Assert.Equal(DataTableState.Identical, tables["LoyaltyTier"].State);
            Assert.Equal(20000, tables["Orders"].SourceRows);
            Assert.Equal(19999, tables["Orders"].TargetRows);
        }

        // Fast mode reads only the chunks whose checksums differ.
        var orders = fast.Tables.Single(t => t.Table.Name.Name == "Orders");
        Assert.Equal(20, orders.Chunks);
        Assert.InRange(orders.ChunksRead, 1, 6);

        var rows = await DataCompareService.LoadRowsAsync(source, target, orders, RowCategory.Different, 100, ct);
        var total = orders.Table.Columns.ToList().FindIndex(c => c.Name == "Total");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.True(r.Differs(total)));
        Assert.All(rows, r => Assert.False(r.Differs(0)));
        Assert.Equal((decimal)rows[0].Source![total]! + 1, (decimal)rows[0].Target![total]!);

        var ignored = await CompareAsync(source, target, DataCompareOptions.Default with { IgnoredColumns = ["phone"] }, ct);
        Assert.Equal(["11"], ignored.Tables.Single(t => t.Table.Name.Name == "Customer").Different.Select(k => k.ToString()));

        var log = new List<TransferLogEntry>();
        var sync = await _sync.SyncAsync(source, target, fast.Tables, DataSyncOptions.Default with { Delete = true }, new Immediate<TransferLogEntry>(log.Add), ct);
        Assert.True(sync.Succeeded, sync.Error);
        Assert.Equal((3, 5, 2), (sync.Inserted, sync.Updated, sync.Deleted));

        var after = await CompareAsync(source, target, DataCompareOptions.Default, ct);
        Assert.True(after.IsIdentical, string.Join("; ", after.Tables.Where(t => t.HasDifferences).Select(t => t.Table.Name)));
    }

    [Fact]
    public async Task The_literal_script_makes_the_target_match_too()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var (source, target) = await CreatePairAsync("Dc2", ct);

        var compare = await CompareAsync(source, target, DataCompareOptions.Default, ct);
        var withoutDeletes = await _sync.ScriptAsync(source, target, compare, compare.Tables, DataSyncOptions.Default, ct);
        Assert.DoesNotContain(withoutDeletes.Steps, s => s.Title.StartsWith("Delete", StringComparison.Ordinal));

        var script = await _sync.ScriptAsync(source, target, compare, compare.Tables, DataSyncOptions.Default with { Delete = true }, ct);
        var text = script.ToSql();
        Assert.StartsWith("/*  DeltaBridge data sync script", text, StringComparison.Ordinal);
        Assert.Contains("SET IDENTITY_INSERT [dbo].[Orders] ON;", text, StringComparison.Ordinal);
        Assert.Contains("UPDATE [dbo].[Customer] SET [FirstName] = N'First11' WHERE [CustomerId] = 11;", text, StringComparison.Ordinal);
        Assert.Contains(script.Warnings, w => w.Level == WarningLevel.DataLoss);
        Assert.Equal("Dc2Target_data_sync_", script.SuggestedFileName[..20]);

        // Deletes come before inserts, child tables before parents.
        var titles = script.Steps.Select(s => s.Title).ToList();
        Assert.True(titles.FindIndex(t => t.StartsWith("Delete", StringComparison.Ordinal)) < titles.FindIndex(t => t.StartsWith("Insert", StringComparison.Ordinal)));

        var deployed = await new SyncDeployer().DeployAsync(target, script, cancellationToken: ct);
        Assert.True(deployed.Succeeded, deployed.Error);
        var after = await CompareAsync(source, target, DataCompareOptions.Default with { Mode = DataCompareMode.Exact }, ct);
        Assert.True(after.IsIdentical, string.Join("; ", after.Tables.Where(t => t.HasDifferences).Select(t => t.Table.Name)));
    }

    [Fact]
    public async Task Equal_values_match_across_type_and_collation_differences()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var source = await CreateAsync("DcTypesSource", """
            CREATE TABLE dbo.T (
                Id INT NOT NULL PRIMARY KEY, Amount DECIMAL(9, 4) NULL, Code TINYINT NULL, Ratio FLOAT NULL, At DATETIME2(3) NULL,
                Name VARCHAR(20) COLLATE Latin1_General_CI_AS NULL, Blob VARBINARY(10) NULL, Note NVARCHAR(MAX) NULL, Price MONEY NULL);
            INSERT INTO dbo.T VALUES
                (1, 1.5, 7, 0.1, '2026-01-02 03:04:05.123', 'Café', 0x00AB, N'', 12.5),
                (2, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
                (3, 2.25, 8, 1e10, '2026-12-31', 'Zoë', 0x, N'x', 0),
                (4, 1, 1, 1, '2026-01-01', 'a', 0x01, N'|', 1);
            """, ct);
        var target = await CreateAsync("DcTypesTarget", """
            CREATE TABLE dbo.T (
                Id INT NOT NULL PRIMARY KEY, Amount DECIMAL(5, 2) NULL, Code VARCHAR(5) NULL, Ratio FLOAT NULL, At DATETIME2(7) NULL,
                Name VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CS_AS NULL, Blob VARBINARY(10) NULL, Note NVARCHAR(MAX) NULL, Price DECIMAL(19, 4) NULL);
            INSERT INTO dbo.T VALUES
                (1, 1.50, '7', 0.1, '2026-01-02 03:04:05.1230000', 'Café', 0x00AB, N'', 12.5),
                (2, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
                (3, 2.25, '8', 1e10, '2026-12-31', 'Zoe', 0x, NULL, 0),
                (4, 1, '1', 1, '2026-01-01', 'a', 0x01, N'', 1);
            """, ct);

        var compare = await CompareAsync(source, target, DataCompareOptions.Default, ct);
        var table = compare.Tables.Single();
        Assert.Equal(["3", "4"], table.Different.Select(k => k.ToString()));   // Zoë/Zoe and '' vs NULL; '|' vs ''
        Assert.Equal(2, table.Identical);

        var sync = await _sync.SyncAsync(source, target, compare.Tables, DataSyncOptions.Default, cancellationToken: ct);
        Assert.True(sync.Succeeded, sync.Error);
        Assert.True((await CompareAsync(source, target, DataCompareOptions.Default, ct)).IsIdentical);
    }

    private async Task<DataCompareResult> CompareAsync(string source, string target, DataCompareOptions options, CancellationToken ct)
    {
        var plan = await _compare.PlanAsync(source, target, options, ct);
        var result = await _compare.CompareAsync(source, target, plan, [.. plan.Tables.Where(t => t.CanCompare)], options, cancellationToken: ct);
        Assert.Equal(0, result.Failed);
        return result;
    }

    /// <summary>A source with rows, and a target that is a copy of it (made with Data transfer) plus <see cref="Changes"/>.</summary>
    private async Task<(string Source, string Target)> CreatePairAsync(string prefix, CancellationToken ct)
    {
        var source = await CreateAsync(prefix + "Source", SampleSchemas.Source, ct);
        await SqlServerFixture.ExecuteAsync(source, DataTransferTests.SourceRows);
        var target = await CreateAsync(prefix + "Target", SampleSchemas.Source, ct);

        var transfer = new DataTransferService(new SqlCatalogReader());
        var plan = await transfer.PlanAsync(source, target, ct);
        var copied = await transfer.RunAsync(source, target, plan.Tables, TransferOptions.Default, cancellationToken: ct);
        Assert.True(copied.Succeeded);
        await SqlServerFixture.ExecuteAsync(target, Changes);
        return (source, target);
    }

    private async Task<string> CreateAsync(string name, string schema, CancellationToken ct)
    {
        _ = ct;
        await sql.CreateDatabaseAsync(name);
        var connectionString = sql.ConnectionString(name);
        await SqlServerFixture.ExecuteAsync(connectionString, schema);
        return connectionString;
    }

    internal static async Task<long> ScalarAsync(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Immediate<T>(Action<T> report) : IProgress<T>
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
