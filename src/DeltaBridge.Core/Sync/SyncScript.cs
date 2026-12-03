using System.Globalization;
using System.Text;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;

namespace DeltaBridge.Core.Sync;

/// <summary>How much attention a pre-flight finding needs. Ordered from least to most serious.</summary>
public enum WarningLevel
{
    /// <summary>Worth knowing; nothing to decide.</summary>
    Info,

    /// <summary>The deploy can fail on existing data, or locks a table while it is rebuilt.</summary>
    Caution,

    /// <summary>Data in the target is lost. The user must acknowledge it before deploying.</summary>
    DataLoss,

    /// <summary>The script cannot work as selected. Deploying is not allowed until the selection changes.</summary>
    Blocker,
}

/// <summary>A pre-flight finding about a sync script.</summary>
/// <param name="Object">The object it is about, if any.</param>
public sealed record SyncWarning(WarningLevel Level, ObjectName? Object, string Title, string Detail)
{
    /// <summary>
    /// A query against the target that returns one number: how many rows are affected.
    /// Filled in by <see cref="PreflightChecker"/> into <see cref="AffectedRows"/>.
    /// </summary>
    public string? CountQuery { get; init; }

    /// <summary>What the count means, e.g. "rows hold values".</summary>
    public string? CountLabel { get; init; }

    public long? AffectedRows { get; init; }

    /// <summary>Set when the count query itself failed.</summary>
    public string? CountError { get; init; }

    public string? AffectedRowsText => AffectedRows is { } rows && CountLabel is not null
        ? string.Create(CultureInfo.CurrentCulture, $"{rows:N0} {(rows == 1 ? Singular(CountLabel) : CountLabel)}")
        : null;

    /// <summary>"rows hold values" → "row holds values", "rows are NULL" → "row is NULL".</summary>
    private static string Singular(string label)
    {
        var words = label.Split(' ');
        if (words[0] == "rows") words[0] = "row";
        if (words.Length > 1)
        {
            words[1] = words[1] switch
            {
                "are" => "is",
                "do" => "does",
                "have" => "has",
                "hold" => "holds",
                "break" => "breaks",
                _ => words[1],
            };
        }

        return string.Join(' ', words);
    }
}

/// <summary>One numbered section of the script, e.g. "Alter dbo.Customer".</summary>
/// <param name="Batches">T-SQL batches, run one after another on the same connection.</param>
public sealed record SyncStep(string Title, ObjectName? Object, SchemaObjectType? Type, IReadOnlyList<string> Batches)
{
    public ChangeRisk Risk { get; init; }
}

/// <summary>
/// A generated sync script: what to run against the target to make it match the source.
/// The steps run in one transaction; <see cref="ToSql"/> renders it for SSMS or sqlcmd with
/// guards that stop and roll back on the first error.
/// </summary>
public sealed class SyncScript(DatabaseInfo source, DatabaseInfo target, IReadOnlyList<SyncStep> steps, IReadOnlyList<SyncWarning> warnings)
{
    /// <summary>Session settings the steps expect. Filtered indexes and indexed views require them.</summary>
    public const string SessionSettings = """
        SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON;
        SET NUMERIC_ROUNDABORT OFF;
        SET XACT_ABORT ON;
        """;

    public DatabaseInfo Source { get; } = source;

    public DatabaseInfo Target { get; } = target;

    public IReadOnlyList<SyncStep> Steps { get; } = steps;

    public IReadOnlyList<SyncWarning> Warnings { get; } = warnings;

    public DateTimeOffset GeneratedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>First line of the file header.</summary>
    public string Title { get; init; } = "DeltaBridge sync script";

    /// <summary>The middle of <see cref="SuggestedFileName"/>, e.g. <c>sync</c> or <c>data_sync</c>.</summary>
    public string FileKind { get; init; } = "sync";

    public bool IsEmpty => Steps.Count == 0;

    public bool HasBlockers => Warnings.Any(w => w.Level == WarningLevel.Blocker);

    public int BatchCount => Steps.Sum(s => s.Batches.Count);

    /// <summary>A file name such as <c>SalesDB_sync_2026-12-03.sql</c>.</summary>
    public string SuggestedFileName =>
        string.Concat(Target.DatabaseName.Split(Path.GetInvalidFileNameChars())) + "_" + FileKind + "_" + GeneratedAt.ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture) + ".sql";

    public SyncScript WithWarnings(IReadOnlyList<SyncWarning> warnings) => new(Source, Target, Steps, warnings) { GeneratedAt = GeneratedAt, Title = Title, FileKind = FileKind };

    /// <summary>The whole script as one file, with <c>GO</c> separators.</summary>
    public string ToSql()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"/*  {Title}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    Source:    {Source.ServerName} · {Source.DatabaseName} ({Source.ProductName})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    Target:    {Target.ServerName} · {Target.DatabaseName} ({Target.ProductName})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    Generated: {GeneratedAt:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    {Steps.Count} steps in one transaction. The first error rolls everything back.");
        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            foreach (var warning in Warnings.OrderByDescending(w => w.Level))
            {
                var rows = warning.AffectedRowsText is { } text ? $" ({text})" : string.Empty;
                var line = $"    [{Label(warning.Level)}] {warning.Title}: {warning.Detail}{rows}";
                sb.AppendLine(line.Replace("*/", "* /", StringComparison.Ordinal));
            }
        }

        sb.AppendLine("*/");
        sb.AppendLine(SessionSettings);
        sb.AppendLine("GO");
        sb.AppendLine(CultureInfo.InvariantCulture, $"IF DB_NAME() <> {SqlText.Literal(Target.DatabaseName)}");
        sb.AppendLine("BEGIN");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    RAISERROR (N'This script was generated for database %s. Connect to it and run the script again.', 16, 1, {SqlText.Literal(Target.DatabaseName)});");
        sb.AppendLine("    SET NOEXEC ON;");
        sb.AppendLine("END");
        sb.AppendLine("GO");
        sb.AppendLine("BEGIN TRANSACTION;");
        sb.AppendLine("GO");

        for (var i = 0; i < Steps.Count; i++)
        {
            var step = Steps[i];
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"-- {i + 1}. {step.Title}");
            foreach (var batch in step.Batches)
            {
                sb.AppendLine(batch.TrimEnd());
                sb.AppendLine("GO");
                sb.AppendLine("IF @@ERROR <> 0 AND @@TRANCOUNT > 0 ROLLBACK TRANSACTION; IF @@TRANCOUNT = 0 SET NOEXEC ON;");
                sb.AppendLine("GO");
            }
        }

        sb.AppendLine();
        sb.AppendLine("SET NOEXEC OFF;");
        sb.AppendLine("IF @@TRANCOUNT > 0 BEGIN COMMIT TRANSACTION; PRINT N'Sync completed.'; END");
        sb.AppendLine("ELSE RAISERROR (N'Sync failed. All changes were rolled back.', 16, 1);");
        sb.AppendLine("GO");
        return sb.ToString();
    }

    public static string Label(WarningLevel level) => level switch
    {
        WarningLevel.Blocker => "BLOCKER",
        WarningLevel.DataLoss => "DATA LOSS",
        WarningLevel.Caution => "CAUTION",
        _ => "INFO",
    };
}
