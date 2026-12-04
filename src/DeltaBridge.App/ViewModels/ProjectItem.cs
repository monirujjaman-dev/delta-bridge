using System.Globalization;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

/// <summary>A saved project as a row of the Recent projects table and the Projects page.</summary>
public sealed class ProjectItem(ComparisonProject project, DateTimeOffset now)
{
    public ComparisonProject Project { get; } = project;

    public Guid Id => Project.Id;

    public string Name => Project.Name;

    public EnvironmentTag SourceEnvironment => Project.Source.Environment;

    public EnvironmentTag TargetEnvironment => Project.Target.Environment;

    public string Pair => $"{Project.Source.Database} → {Project.Target.Database}";

    public string Servers => $"{Project.Source.Server} · {Project.Source.Database}  →  {Project.Target.Server} · {Project.Target.Database}";

    public string KindText => Project.Kind switch
    {
        ProjectKind.SchemaCompare => "Schema compare",
        ProjectKind.DataCompare => "Data compare",
        _ => "Data transfer",
    };

    public string LastRunText => Project.LastRun is { } run ? Ago(run.At, now) : "Never run";

    public string CreatedText => Project.CreatedAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);

    public RunOutcome? Outcome => Project.LastRun?.Outcome;

    public string ResultText => Project.LastRun?.Summary ?? "—";

    public bool Matches(string? filter) =>
        string.IsNullOrWhiteSpace(filter)
        || Name.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || Servers.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || KindText.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase);

    /// <summary>"just now", "12 min ago", "Yesterday", "Last week"…</summary>
    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var age = now - when;
        var days = (now.LocalDateTime.Date - when.LocalDateTime.Date).Days;
        return age switch
        {
            { TotalMinutes: < 1 } => "Just now",
            { TotalMinutes: < 60 } => $"{(int)age.TotalMinutes} min ago",
            _ when days == 0 => $"{(int)age.TotalHours} h ago",
            _ when days == 1 => "Yesterday",
            _ when days < 7 => $"{days} days ago",
            _ when days < 14 => "Last week",
            _ when days < 60 => $"{days / 7} weeks ago",
            _ => when.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
        };
    }
}
