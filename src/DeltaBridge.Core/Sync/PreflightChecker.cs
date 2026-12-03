using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Sync;

/// <summary>
/// Runs each warning's count query against the target, so the user sees how many rows a
/// change affects ("12,408 rows hold values") before deciding to deploy. Read-only.
/// </summary>
public sealed class PreflightChecker
{
    /// <summary>Returns the warnings with <see cref="SyncWarning.AffectedRows"/> filled in where a count could be made.</summary>
    public async Task<IReadOnlyList<SyncWarning>> CountAsync(string connectionString, IReadOnlyList<SyncWarning> warnings, CancellationToken cancellationToken = default)
    {
        if (!warnings.Any(w => w.CountQuery is not null))
        {
            return warnings;
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var result = new List<SyncWarning>(warnings.Count);
        foreach (var warning in warnings)
        {
            if (warning.CountQuery is null)
            {
                result.Add(warning);
                continue;
            }

            try
            {
                // READ UNCOMMITTED: an estimate is enough, and the check must not wait on or block other sessions.
                await using var command = new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; " + warning.CountQuery, connection) { CommandTimeout = 60 };
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                result.Add(warning with { AffectedRows = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) });
            }
            catch (SqlException ex)
            {
                // E.g. the rule uses a column the script has not added yet. The warning still stands without a number.
                result.Add(warning with { CountError = ex.Message });
            }
        }

        return result;
    }
}
