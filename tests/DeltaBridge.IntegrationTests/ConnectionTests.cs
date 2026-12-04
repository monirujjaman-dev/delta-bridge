using DeltaBridge.Core.Connections;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.IntegrationTests;

public class ConnectionTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Test_reports_the_server_and_lists_databases_user_ones_first()
    {
        sql.RequireSqlServer();
        var token = TestContext.Current.CancellationToken;

        var result = await ConnectionTester.TestAsync(sql.SourceConnectionString, token);

        Assert.True(result.Success, result.Error);
        Assert.False(result.IsUnsupportedVersion);
        Assert.StartsWith("SQL Server 2022 (16.0.", result.ProductName, StringComparison.Ordinal);
        Assert.Equal("SQL Server 2022", result.ProductFamily);
        Assert.Equal("Source", result.DatabaseName);
        Assert.True(result.CompatibilityLevel >= 130);

        var server = new SqlConnectionStringBuilder(sql.SourceConnectionString) { InitialCatalog = string.Empty }.ConnectionString;
        var databases = await ConnectionTester.ListDatabasesAsync(server, token);

        Assert.Contains("Source", databases);
        Assert.Contains("Target", databases);
        Assert.DoesNotContain("tempdb", databases);
        var names = databases.ToList();
        Assert.True(names.IndexOf("Target") < names.IndexOf("master"), "User databases come before system ones.");
    }

    [Fact]
    public async Task A_wrong_password_is_reported_not_thrown()
    {
        sql.RequireSqlServer();

        var wrong = new SqlConnectionStringBuilder(sql.SourceConnectionString) { Password = "not-the-password" }.ConnectionString;
        var result = await ConnectionTester.TestAsync(wrong, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Login failed", result.Error, StringComparison.OrdinalIgnoreCase);
    }
}
