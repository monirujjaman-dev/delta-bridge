using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Cli;

internal static class CompareCommand
{
    /// <summary>Exit codes, so CI pipelines can fail a build on schema drift.</summary>
    public const int Identical = 0;
    public const int Different = 1;
    public const int Error = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static async Task<int> RunAsync(
        string source, string target, string[] types, bool json, bool showEqual, TextWriter output, CancellationToken cancellationToken)
    {
        SchemaCompareOptions options;
        try
        {
            options = SchemaCompareOptions.Default with { Types = ObjectTypeFilterExtensions.Parse(types) };
        }
        catch (FormatException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return Error;
        }

        SchemaComparison result;
        try
        {
            result = await new CompareService(new SqlCatalogReader()).CompareAsync(source, target, options, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Exit code 2, never 1: pipelines must be able to tell "drift found" from "could not compare".
            await Console.Error.WriteLineAsync($"Compare failed: {ex.Message}");
            return Error;
        }

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(ToJson(result, showEqual), JsonOptions));
        }
        else
        {
            await WriteTableAsync(result, showEqual, output);
        }

        return result.AreIdentical ? Identical : Different;
    }

    private static async Task WriteTableAsync(SchemaComparison result, bool showEqual, TextWriter output)
    {
        await output.WriteLineAsync($"Source  {Describe(result.Source)}");
        await output.WriteLineAsync($"Target  {Describe(result.Target)}");
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Compared {result.Objects.Count:N0} objects in {result.Elapsed.TotalSeconds:0.0} s"));
        await output.WriteLineAsync();

        var rows = result.Objects.Where(o => showEqual || o.Status != DiffStatus.Equal).ToList();
        var nameWidth = rows.Count == 0 ? 10 : Math.Min(60, rows.Max(r => r.Name.ToString().Length));
        foreach (var row in rows)
        {
            var risk = row.Risk switch
            {
                ChangeRisk.DataLoss => "  [data loss]",
                ChangeRisk.MayFail => "  [may fail]",
                ChangeRisk.Rebuild => "  [rebuild]",
                _ => string.Empty,
            };
            await output.WriteLineAsync(
                $"  {Glyph(row.Status)} {row.Type.ToDisplayName(),-17} {row.Name.ToString().PadRight(nameWidth)}  {Summary(row)}{risk}");
        }

        if (rows.Count > 0)
        {
            await output.WriteLineAsync();
        }

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Different: {result.Count(DiffStatus.Different):N0}   Only in source: {result.Count(DiffStatus.OnlyInSource):N0}   " +
            $"Only in target: {result.Count(DiffStatus.OnlyInTarget):N0}   Equal: {result.Count(DiffStatus.Equal):N0}"));
    }

    private static string Describe(DatabaseInfo info) =>
        $"{info.ServerName} · {info.DatabaseName} ({info.ProductName}, compatibility {info.CompatibilityLevel})";

    private static string Glyph(DiffStatus status) => status switch
    {
        DiffStatus.Different => "≠",
        DiffStatus.OnlyInSource => "+",
        DiffStatus.OnlyInTarget => "−",
        _ => "=",
    };

    private static string Summary(ObjectDiff diff) => diff.Status switch
    {
        DiffStatus.Different when diff.Changes.Count == 1 => diff.Changes[0].Description,
        DiffStatus.Different => $"{diff.Changes.Count} changes",
        DiffStatus.OnlyInSource => "create",
        DiffStatus.OnlyInTarget => "drop",
        _ => string.Empty,
    };

    private static object ToJson(SchemaComparison result, bool showEqual) => new
    {
        source = result.Source,
        target = result.Target,
        elapsedSeconds = Math.Round(result.Elapsed.TotalSeconds, 2),
        identical = result.AreIdentical,
        counts = new
        {
            different = result.Count(DiffStatus.Different),
            onlyInSource = result.Count(DiffStatus.OnlyInSource),
            onlyInTarget = result.Count(DiffStatus.OnlyInTarget),
            equal = result.Count(DiffStatus.Equal),
        },
        objects = result.Objects
            .Where(o => showEqual || o.Status != DiffStatus.Equal)
            .Select(o => new
            {
                name = o.Name.ToString(),
                type = o.Type,
                status = o.Status,
                risk = o.Risk,
                changes = o.Changes.Select(c => new { kind = c.Kind, element = c.Element, description = c.Description, risk = c.Risk }),
            }),
    };
}
