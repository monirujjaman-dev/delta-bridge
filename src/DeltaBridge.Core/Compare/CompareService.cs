using System.Diagnostics;
using DeltaBridge.Core.Catalog;

namespace DeltaBridge.Core.Compare;

/// <summary>Reads both databases in parallel, then compares them.</summary>
public sealed class CompareService(ICatalogReader reader)
{
    public async Task<SchemaComparison> CompareAsync(
        string sourceConnectionString,
        string targetConnectionString,
        SchemaCompareOptions options,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        var sourceTask = reader.ReadAsync(sourceConnectionString, options.Types, cancellationToken);
        var targetTask = reader.ReadAsync(targetConnectionString, options.Types, cancellationToken);
        await Task.WhenAll(sourceTask, targetTask).ConfigureAwait(false);

        var comparison = new SchemaComparer(options).Compare(await sourceTask.ConfigureAwait(false), await targetTask.ConfigureAwait(false));
        return comparison with { Elapsed = stopwatch.Elapsed };
    }
}
