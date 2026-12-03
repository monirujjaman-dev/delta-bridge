using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(DeltaBridge.IntegrationTests.SqlServerFixture))]

namespace DeltaBridge.IntegrationTests;

/// <summary>
/// Starts one SQL Server container for the whole test run and creates the sample
/// Source and Target databases in it. When Docker is not available the tests are
/// skipped, unless DELTABRIDGE_REQUIRE_DOCKER=1 (set in CI) makes that a failure.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string Image = "mcr.microsoft.com/mssql/server:2022-latest";

    private MsSqlContainer? _container;
    private string? _unavailableReason;

    public string SourceConnectionString => ConnectionString("Source");

    public string TargetConnectionString => ConnectionString("Target");

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new MsSqlBuilder(Image).Build();
            await _container.StartAsync();
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("DELTABRIDGE_REQUIRE_DOCKER") != "1")
        {
            _unavailableReason = $"SQL Server container could not start ({ex.GetType().Name}: {ex.Message})";
            return;
        }

        await ExecuteAsync(_container.GetConnectionString(), "CREATE DATABASE Source; CREATE DATABASE Target;");
        await ExecuteAsync(SourceConnectionString, SampleSchemas.Source);
        await ExecuteAsync(TargetConnectionString, SampleSchemas.Target);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Skips the calling test when no SQL Server is available.</summary>
    public void RequireSqlServer() => Assert.SkipWhen(_unavailableReason is not null, _unavailableReason ?? string.Empty);

    public string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(_container!.GetConnectionString()) { InitialCatalog = database, TrustServerCertificate = true }.ConnectionString;

    public async Task CreateDatabaseAsync(string name) =>
        await ExecuteAsync(_container!.GetConnectionString(), $"CREATE DATABASE [{name}];");

    /// <summary>Runs a script that may contain several batches separated by GO lines.</summary>
    public static async Task ExecuteAsync(string connectionString, string script)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in SplitBatches(script))
        {
            await using var command = new SqlCommand(batch, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static IEnumerable<string> SplitBatches(string script)
    {
        var current = new List<string>();
        foreach (var line in script.Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                if (current.Count > 0) yield return string.Join('\n', current);
                current.Clear();
            }
            else
            {
                current.Add(line);
            }
        }

        if (current.Any(l => !string.IsNullOrWhiteSpace(l)))
        {
            yield return string.Join('\n', current);
        }
    }
}
