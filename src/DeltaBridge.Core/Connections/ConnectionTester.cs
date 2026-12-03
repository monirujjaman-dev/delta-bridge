using System.Diagnostics;
using DeltaBridge.Core.Model;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Connections;

public sealed record ConnectionTestResult(bool Success, string? ServerVersion, string? Edition, int? CompatibilityLevel, TimeSpan RoundTrip, string? Error)
{
    /// <summary>True when the server is older than SQL Server 2016, which DeltaBridge does not support.</summary>
    public bool IsUnsupportedVersion =>
        ServerVersion is not null && new DatabaseInfo(string.Empty, string.Empty, ServerVersion, 0, null) is { IsSupported: false };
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
                       (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID());
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new ConnectionTestResult(true, reader.GetString(0), reader.GetString(1), reader.GetByte(2), stopwatch.Elapsed, null);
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
}
