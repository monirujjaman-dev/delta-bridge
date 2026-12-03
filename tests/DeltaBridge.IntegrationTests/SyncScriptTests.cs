using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Sync;

namespace DeltaBridge.IntegrationTests;

/// <summary>
/// End-to-end: compare Source with a fresh copy of Target that holds rows, generate the sync
/// script, run it, and compare again. The copy must then match Source exactly.
/// </summary>
public class SyncScriptTests(SqlServerFixture sql)
{
    internal const string TargetRows = """
        INSERT INTO dbo.Customer (FirstName, LastName, Email, Discount) VALUES (N'Ada', N'Lovelace', N'ada@example.com', 10.50), (N'Alan', N'Turing', N'alan@example.com', NULL);
        INSERT INTO dbo.Orders (CustomerId, OrderDate, Status, Total, LegacyCode) VALUES (1, '2026-01-05', '1', 120.00, 'A-000001'), (2, '2026-02-11', '2', 75.50, NULL);
        INSERT INTO dbo.Supplier (SupplierId, Name) VALUES (10, N'Northwind'), (20, N'Contoso');
        INSERT INTO dbo.SupplierContact (SupplierContactId, SupplierId, Email) VALUES (1, 10, N'sales@northwind.example'), (2, 20, N'hello@contoso.example');
        INSERT INTO dbo.OrderAudit_old (OrderId, ChangedAt) VALUES (1, '2026-01-05');
        """;

    private readonly SqlCatalogReader _reader = new();

    [Fact]
    public async Task Deploying_every_difference_makes_the_target_match_the_source()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var target = await CreateTargetCopyAsync("SyncDeploy");

        var before = await CompareAsync(target, ct);
        var script = new SyncScriptGenerator().Generate(before, before.Differences);

        Assert.False(script.HasBlockers, string.Join(Environment.NewLine, script.Warnings.Select(w => $"{w.Title}: {w.Detail}")));
        Assert.Contains(script.Steps, s => s.Title == "Rebuild table dbo.Supplier");
        Assert.Contains(script.Steps, s => s.Title == "Create schema sales");

        var result = await new SyncDeployer().DeployAsync(target, script, cancellationToken: ct);
        Assert.True(result.Succeeded, $"Step {result.FailedStep}: {result.Error}{Environment.NewLine}{script.ToSql()}");

        await AssertMatchesSourceAsync(target, ct);
        Assert.Equal(2L, await ScalarAsync(target, "SELECT COUNT(*) FROM dbo.Orders WHERE Status IN (1, 2)"));
        Assert.Equal(20L, await ScalarAsync(target, "SELECT MAX(SupplierId) FROM dbo.Supplier"));
        Assert.Equal(1050L, await ScalarAsync(target, "SELECT CAST(Discount * 100 AS bigint) FROM dbo.Customer WHERE CustomerId = 1"));
    }

    [Fact]
    public async Task The_rendered_script_runs_as_a_file()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var target = await CreateTargetCopyAsync("SyncFile");

        var before = await CompareAsync(target, ct);
        var script = new SyncScriptGenerator().Generate(before, before.Differences);

        // The same path a user takes in SSMS: one file, split on GO.
        await SqlServerFixture.ExecuteAsync(target, script.ToSql());

        await AssertMatchesSourceAsync(target, ct);
    }

    [Fact]
    public async Task A_failing_step_rolls_everything_back()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var target = await CreateTargetCopyAsync("SyncRollback");
        await SqlServerFixture.ExecuteAsync(target, "INSERT INTO dbo.Orders (CustomerId, OrderDate, Status, Total) VALUES (1, '2026-03-01', 'Shipped', 10);");

        var before = await CompareAsync(target, ct);
        var script = new SyncScriptGenerator().Generate(before, before.Differences);

        var preflight = await new PreflightChecker().CountAsync(target, script.Warnings, ct);
        var status = Assert.Single(preflight, w => w.Title.StartsWith("Convert dbo.Orders.Status", StringComparison.Ordinal));
        Assert.Equal(1L, status.AffectedRows); // 'Shipped' does not convert to TINYINT

        var result = await new SyncDeployer().DeployAsync(target, script, cancellationToken: ct);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        var after = await CompareAsync(target, ct);
        Assert.Equal(
            before.Differences.Select(d => $"{d.Name} {d.Status}").Order(),
            after.Differences.Select(d => $"{d.Name} {d.Status}").Order());
        Assert.Equal(0L, await ScalarAsync(target, "SELECT COUNT(*) FROM sys.schemas WHERE name = 'sales'"));
    }

    [Fact]
    public async Task Preflight_counts_the_rows_a_change_affects()
    {
        sql.RequireSqlServer();
        var ct = TestContext.Current.CancellationToken;
        var target = await CreateTargetCopyAsync("SyncPreflight");

        var before = await CompareAsync(target, ct);
        var script = new SyncScriptGenerator().Generate(before, before.Differences);
        var warnings = await new PreflightChecker().CountAsync(target, script.Warnings, ct);

        Assert.Equal(1L, Assert.Single(warnings, w => w.Title == "Drop column dbo.Orders.LegacyCode").AffectedRows);
        Assert.Equal(1L, Assert.Single(warnings, w => w.Title == "Drop table dbo.OrderAudit_old").AffectedRows);
        Assert.Equal(2L, Assert.Single(warnings, w => w.Title == "Table rebuild · dbo.Supplier").AffectedRows);
    }

    private async Task<string> CreateTargetCopyAsync(string name)
    {
        await sql.CreateDatabaseAsync(name);
        var connectionString = sql.ConnectionString(name);
        await SqlServerFixture.ExecuteAsync(connectionString, SampleSchemas.Target);
        await SqlServerFixture.ExecuteAsync(connectionString, TargetRows);
        return connectionString;
    }

    private Task<SchemaComparison> CompareAsync(string target, CancellationToken ct) =>
        new CompareService(_reader).CompareAsync(sql.SourceConnectionString, target, SchemaCompareOptions.Default, ct);

    private async Task AssertMatchesSourceAsync(string target, CancellationToken ct)
    {
        var after = await CompareAsync(target, ct);
        Assert.True(after.AreIdentical, string.Join(Environment.NewLine,
            after.Differences.SelectMany(d => d.Changes.Select(c => $"{d.Name}: {c.Description}"))));
    }

    private static async Task<long> ScalarAsync(string connectionString, string query)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(query, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
