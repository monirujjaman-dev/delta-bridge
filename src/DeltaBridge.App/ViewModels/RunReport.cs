using System.Globalization;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

/// <summary>Builds the one-line result a saved project shows for its last run.</summary>
internal static class RunReport
{
    public static ProjectRun Now(RunOutcome outcome, string summary) => new(DateTimeOffset.Now, outcome, summary);

    /// <summary>"1 table", "3 tables".</summary>
    public static string Count(long count, string noun) =>
        string.Create(CultureInfo.CurrentCulture, $"{count:N0} {noun}{(count == 1 ? string.Empty : "s")}");
}
