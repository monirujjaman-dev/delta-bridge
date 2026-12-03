using CommunityToolkit.Mvvm.ComponentModel;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;

namespace DeltaBridge.App.ViewModels;

/// <summary>One row in the object list. Not selected by default: users opt in to every change.</summary>
public sealed partial class ObjectDiffItem(ObjectDiff diff, string? sourceCollation, string? targetCollation) : ObservableObject
{
    private string? _sourceScript;
    private string? _targetScript;

    public ObjectDiff Diff { get; } = diff;

    public string Name => Diff.Name.ToString();

    public SchemaObjectType Type => Diff.Type;

    /// <summary>Group header in the object list, e.g. "STORED PROCEDURES".</summary>
    public string GroupLabel => Type switch
    {
        SchemaObjectType.Table => "TABLES",
        SchemaObjectType.View => "VIEWS",
        SchemaObjectType.StoredProcedure => "STORED PROCEDURES",
        SchemaObjectType.Function => "FUNCTIONS",
        SchemaObjectType.Trigger => "TRIGGERS",
        _ => Type.ToString().ToUpperInvariant(),
    };

    public DiffStatus Status => Diff.Status;

    public bool CanSelect => Status != DiffStatus.Equal;

    public bool HasDataLossRisk => Diff.Risk is ChangeRisk.DataLoss;

    public string Action => Status switch
    {
        DiffStatus.Different => "ALTER",
        DiffStatus.OnlyInSource => "CREATE",
        DiffStatus.OnlyInTarget => "DROP",
        _ => "NO CHANGE",
    };

    public string? RiskSummary => Diff.Risk switch
    {
        ChangeRisk.DataLoss => "Possible data loss: " + string.Join(" · ", Diff.Changes.Where(c => c.Risk == ChangeRisk.DataLoss).Select(c => c.Description)),
        ChangeRisk.MayFail => "May fail on existing data: " + string.Join(" · ", Diff.Changes.Where(c => c.Risk == ChangeRisk.MayFail).Select(c => c.Description)),
        ChangeRisk.Rebuild => "Needs a table rebuild: " + string.Join(" · ", Diff.Changes.Where(c => c.Risk == ChangeRisk.Rebuild).Select(c => c.Description)),
        _ => null,
    };

    [ObservableProperty]
    private bool _isSelected;

    public string SourceScript => _sourceScript ??= Diff.Source is null ? string.Empty : ObjectScripter.Script(Diff.Source, sourceCollation);

    public string TargetScript => _targetScript ??= Diff.Target is null ? string.Empty : ObjectScripter.Script(Diff.Target, targetCollation);
}

/// <summary>An "object types to compare" toggle.</summary>
public sealed partial class TypeFilterItem(SchemaObjectType type, string label) : ObservableObject
{
    public SchemaObjectType Type { get; } = type;

    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isChecked = true;

    [ObservableProperty]
    private int _count;
}

public enum StatusFilter
{
    AllChanges,
    Different,
    OnlyInSource,
    OnlyInTarget,
    Equal,
}

/// <summary>A status chip; exactly one is selected at a time.</summary>
public sealed partial class StatusFilterItem(StatusFilter filter, string label) : ObservableObject
{
    public StatusFilter Filter { get; } = filter;

    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isSelected;
}
