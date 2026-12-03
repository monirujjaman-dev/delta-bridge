using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace DeltaBridge.App.Services;

public enum DiffLineKind
{
    Same,
    Changed,
    SourceOnly,
    TargetOnly,
    Filler,
}

/// <summary>One aligned row of the side-by-side DDL view. Left is the source, right is the target.</summary>
public sealed record DiffLine(int? LeftNumber, string LeftText, DiffLineKind LeftKind, int? RightNumber, string RightText, DiffLineKind RightKind);

public static class SideBySideDiff
{
    public static IReadOnlyList<DiffLine> Build(string source, string target)
    {
        var model = SideBySideDiffBuilder.Diff(source, target, ignoreWhiteSpace: false);
        var lines = new List<DiffLine>(Math.Max(model.OldText.Lines.Count, model.NewText.Lines.Count));
        for (var i = 0; i < Math.Max(model.OldText.Lines.Count, model.NewText.Lines.Count); i++)
        {
            var left = i < model.OldText.Lines.Count ? model.OldText.Lines[i] : null;
            var right = i < model.NewText.Lines.Count ? model.NewText.Lines[i] : null;
            lines.Add(new DiffLine(
                left?.Position, left?.Text ?? string.Empty, Kind(left, isSource: true),
                right?.Position, right?.Text ?? string.Empty, Kind(right, isSource: false)));
        }

        return lines;
    }

    private static DiffLineKind Kind(DiffPiece? piece, bool isSource) => piece?.Type switch
    {
        null or ChangeType.Imaginary => DiffLineKind.Filler,
        ChangeType.Unchanged => DiffLineKind.Same,
        ChangeType.Modified => DiffLineKind.Changed,
        ChangeType.Deleted or ChangeType.Inserted => isSource ? DiffLineKind.SourceOnly : DiffLineKind.TargetOnly,
        _ => DiffLineKind.Same,
    };
}
