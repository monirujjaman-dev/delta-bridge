using System.Diagnostics;
using DeltaBridge.Core.Model;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Connections;

public sealed record ConnectionTestResult(
    bool Success,
    string? ServerVersion,
    string? Edition,
    int? CompatibilityLevel,
    TimeSpan RoundTrip,
    string? Error,
    int? EngineEdition = null,
    string? DatabaseName = null)
{
    /// <summary>Azure SQL Database (5) and Managed Instance (8) report their own version numbers and are always current.</summary>
    public bool IsAzure => EngineEdition is 5 or 8;

    /// <summary>True when the server is older than SQL Server 2016, which DeltaBridge does not support.</summary>
    public bool IsUnsupportedVersion => ServerVersion is not null && !IsAzure && !Info.IsSupported;

    /// <summary>For example "SQL Server 2022 (16.0.4135)" or "Azure SQL Database".</summary>
    public string? ProductName => ServerVersion is null
        ? null
        : EngineEdition switch
        {
            5 => "Azure SQL Database",
            8 => "Azure SQL Managed Instance",
            _ => Info.MajorVersion is >= 13 and <= 17 ? $"{Info.ProductName} ({ShortVersion(ServerVersion)})" : $"SQL Server {ServerVersion}",
        };

    /// <summary>For example "SQL Server 2022" or "Azure SQL Database", without the build number.</summary>
    public string? ProductFamily => ProductName is { } name && name.IndexOf(" (", StringComparison.Ordinal) is > 0 and var cut ? name[..cut] : ProductName;

    private DatabaseInfo Info => new(string.Empty, string.Empty, ServerVersion ?? string.Empty, 0, null);

    /// <summary>16.0.4135.4 → 16.0.4135.</summary>
    private static string ShortVersion(string version) =>
        version.Split('.') is { Length: >= 3 } parts ? string.Join('.', parts[..3]) : version;
}

public static class ConnectionTester
{
    public static async Task<ConnectionTestResult> TestAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new SqlCommand("""
                SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)),
                       CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
                       (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()),
                       CAST(SERVERPROPERTY('EngineEdition') AS int),
                       DB_NAME();
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new ConnectionTestResult(
                true, reader.GetString(0), reader.GetString(1), reader.GetByte(2), stopwatch.Elapsed, null, reader.GetInt32(3), reader.GetString(4));
        }
        catch (SqlException ex)
        {
            return new ConnectionTestResult(false, null, null, null, stopwatch.Elapsed, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new ConnectionTestResult(false, null, null, null, stopwatch.Elapsed, ex.Message);
        }
    }

    /// <summary>
    /// The online databases the login can open, user databases first. On Azure SQL Database this is only
    /// the connected database and master, as there a login sees no others.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ListDatabasesAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand("""
            SELECT name FROM sys.databases
            WHERE state = 0 AND HAS_DBACCESS(name) = 1 AND name <> N'tempdb'
            ORDER BY CASE WHEN database_id <= 4 THEN 1 ELSE 0 END, name;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var names = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
