using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Sync;

/// <summary>Progress of a deploy: the step about to run, counted from 0.</summary>
public sealed record DeployProgress(int StepIndex, int StepCount, SyncStep Step, TimeSpan Elapsed);

/// <param name="FailedStep">The step that failed, counted from 0; <c>null</c> when the deploy succeeded or failed before the first step.</param>
public sealed record DeployResult(bool Succeeded, TimeSpan Elapsed, int? FailedStep = null, string? Error = null);

/// <summary>
/// Runs a sync script against the target: all steps in one transaction, stopping and rolling
/// back at the first error. Runs the steps' batches directly, so it never has to split text on GO.
/// </summary>
public sealed class SyncDeployer
{
    public async Task<DeployResult> DeployAsync(
        string connectionString,
        SyncScript script,
        IProgress<DeployProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (script.HasBlockers)
        {
            throw new InvalidOperationException("The script has blockers and cannot be deployed.");
        }

        var stopwatch = Stopwatch.StartNew();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (!string.Equals(connection.Database, script.Target.DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            return new DeployResult(false, stopwatch.Elapsed, Error:
                $"The connection opens database {connection.Database}, but the script was generated for {script.Target.DatabaseName}.");
        }

        await using (var settings = new SqlCommand(SyncScript.SessionSettings, connection))
        {
            await settings.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = 0;
        try
        {
            for (; current < script.Steps.Count; current++)
            {
                var step = script.Steps[current];
                progress?.Report(new DeployProgress(current, script.Steps.Count, step, stopwatch.Elapsed));
                foreach (var batch in step.Batches)
                {
                    // No timeout: a rebuild copies every row of the table.
                    await using var command = new SqlCommand(batch, connection, transaction) { CommandTimeout = 0 };
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new DeployResult(true, stopwatch.Elapsed);
        }
        catch (Exception ex) when (ex is SqlException or OperationCanceledException or InvalidOperationException)
        {
            await RollBackAsync(transaction).ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                return new DeployResult(false, stopwatch.Elapsed, current, "Cancelled. All changes were rolled back.");
            }

            return new DeployResult(false, stopwatch.Elapsed, current, ex.Message);
        }
    }

    private static async Task RollBackAsync(SqlTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException)
        {
            // XACT_ABORT already rolled the transaction back on the server.
        }
    }
}
