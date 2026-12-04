using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Projects;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Model;

namespace DeltaBridge.App.ViewModels;

public sealed partial class SchemaCompareViewModel : ObservableObject
{
    private readonly CompareService _compareService;
    private readonly AppSettings _settings;
    private CompareRequest? _lastRequest;
    private SchemaComparison? _lastResult;
    private CancellationTokenSource? _cancellation;

    public SchemaCompareViewModel(CompareService compareService, AppSettings settings)
    {
        _compareService = compareService;
        _settings = settings;

        TypeFilters =
        [
            new(SchemaObjectType.Table, "Tables"),
            new(SchemaObjectType.View, "Views"),
            new(SchemaObjectType.StoredProcedure, "Procedures"),
            new(SchemaObjectType.Function, "Functions"),
            new(SchemaObjectType.Trigger, "Triggers"),
        ];
        foreach (var filter in TypeFilters)
        {
            filter.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TypeFilterItem.IsChecked)) Refresh();
            };
        }

        StatusFilters =
        [
            new(StatusFilter.AllChanges, "All changes") { IsSelected = true },
            new(StatusFilter.Different, "≠  Different"),
            new(StatusFilter.OnlyInSource, "+  Source only"),
            new(StatusFilter.OnlyInTarget, "−  Target only"),
            new(StatusFilter.Equal, "=  Equal"),
        ];
        foreach (var filter in StatusFilters)
        {
            filter.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(StatusFilterItem.IsSelected) && filter.IsSelected) Refresh();
            };
        }

        View = CollectionViewSource.GetDefaultView(Items);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ObjectDiffItem.GroupLabel)));
        View.Filter = o => o is ObjectDiffItem item && IsVisible(item);
    }

    /// <summary>Raised with the selected objects when the user asks for a sync script.</summary>
    public event EventHandler<SyncRequest>? ScriptRequested;

    public ObservableCollection<ObjectDiffItem> Items { get; } = [];

    /// <summary>The filtered, grouped list shown on screen.</summary>
    public ICollectionView View { get; }

    public IReadOnlyList<TypeFilterItem> TypeFilters { get; }

    public IReadOnlyList<StatusFilterItem> StatusFilters { get; }

    public ObservableCollection<DiffLine> DiffLines { get; } = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private ObjectDiffItem? _selected;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RecompareCommand), nameof(GenerateScriptCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private string _statusText = "Choose a source and a target on the Home page, then compare.";

    [ObservableProperty]
    private string _sourceLabel = string.Empty;

    [ObservableProperty]
    private string _targetLabel = string.Empty;

    [ObservableProperty]
    private EnvironmentTag _sourceEnvironment;

    [ObservableProperty]
    private EnvironmentTag _targetEnvironment;

    [ObservableProperty]
    private int _differentCount;

    [ObservableProperty]
    private int _sourceOnlyCount;

    [ObservableProperty]
    private int _targetOnlyCount;

    [ObservableProperty]
    private int _equalCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateScriptCommand))]
    private int _includedCount;

    [ObservableProperty]
    private int _selectableCount;

    public bool HasSelection => Selected is not null;

    /// <summary>Raised when a comparison ends, so a saved project can record how it went.</summary>
    public event EventHandler<ProjectRun>? RunFinished;

    public async Task RunAsync(CompareRequest request)
    {
        _lastRequest = request;
        _cancellation?.Cancel();
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;

        IsBusy = true;
        SourceEnvironment = request.Source.Environment;
        TargetEnvironment = request.Target.Environment;
        SourceLabel = $"{request.Source.Server} · {request.Source.Database}";
        TargetLabel = $"{request.Target.Server} · {request.Target.Database}";
        StatusText = "Reading both schemas…";

        try
        {
            // Everything is read once; the type toggles then filter instantly without another round trip.
            var result = await _compareService.CompareAsync(
                request.Source.BuildConnectionString(request.SourcePassword),
                request.Target.BuildConnectionString(request.TargetPassword),
                _settings.Schema.ToOptions(),
                token);

            Load(result);
            var differences = DifferentCount + SourceOnlyCount + TargetOnlyCount;
            RunFinished?.Invoke(this, differences == 0
                ? RunReport.Now(RunOutcome.Identical, "Identical")
                : RunReport.Now(RunOutcome.Different, RunReport.Count(differences, "difference")));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            StatusText = "Comparison cancelled.";
            RunFinished?.Invoke(this, RunReport.Now(RunOutcome.Cancelled, "Cancelled"));
        }
        catch (Exception ex)
        {
            StatusText = $"Comparison failed: {ex.Message}";
            RunFinished?.Invoke(this, RunReport.Now(RunOutcome.Failed, "Failed"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRecompare))]
    private Task RecompareAsync() => _lastRequest is null ? Task.CompletedTask : RunAsync(_lastRequest);

    private bool CanRecompare() => _lastRequest is not null && !IsBusy;

    [RelayCommand]
    private void Cancel() => _cancellation?.Cancel();

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in View.Cast<ObjectDiffItem>().Where(i => i.CanSelect))
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGenerateScript))]
    private void GenerateScript()
    {
        // Only what is on screen counts: objects of a type that is switched off stay out, even if ticked.
        var selection = Items.Where(i => i.IsSelected && IsTypeIncluded(i)).Select(i => i.Diff).ToList();
        ScriptRequested?.Invoke(this, new SyncRequest(_lastRequest!, _lastResult!, selection));
    }

    private bool CanGenerateScript() => IncludedCount > 0 && _lastResult is not null && !IsBusy;

    partial void OnSearchTextChanged(string value) => Refresh();

    partial void OnSelectedChanged(ObjectDiffItem? value)
    {
        DiffLines.Clear();
        if (value is null)
        {
            return;
        }

        foreach (var line in SideBySideDiff.Build(value.SourceScript, value.TargetScript))
        {
            DiffLines.Add(line);
        }
    }

    private void Load(SchemaComparison result)
    {
        _lastResult = result;
        foreach (var item in Items)
        {
            item.PropertyChanged -= OnItemChanged;
        }

        Items.Clear();
        foreach (var diff in result.Objects)
        {
            var item = new ObjectDiffItem(diff, result.Source.Collation, result.Target.Collation);
            item.PropertyChanged += OnItemChanged;
            Items.Add(item);
        }

        foreach (var filter in TypeFilters)
        {
            filter.Count = Items.Count(i => i.Type == filter.Type && i.Status != DiffStatus.Equal);
        }

        HasResult = true;
        Refresh();
        Selected = View.Cast<ObjectDiffItem>().FirstOrDefault();
        StatusText = string.Create(CultureInfo.CurrentCulture,
            $"Compared {result.Objects.Count:N0} objects in {result.Elapsed.TotalSeconds:0.0} s · ignoring whitespace, comments and column order");
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ObjectDiffItem.IsSelected))
        {
            UpdateCounts();
        }
    }

    private void Refresh()
    {
        View.Refresh();
        UpdateCounts();
    }

    /// <summary>Header counts and the selection count only cover the object types switched on.</summary>
    private void UpdateCounts()
    {
        var inScope = Items.Where(IsTypeIncluded).ToList();
        DifferentCount = inScope.Count(i => i.Status == DiffStatus.Different);
        SourceOnlyCount = inScope.Count(i => i.Status == DiffStatus.OnlyInSource);
        TargetOnlyCount = inScope.Count(i => i.Status == DiffStatus.OnlyInTarget);
        EqualCount = inScope.Count(i => i.Status == DiffStatus.Equal);
        SelectableCount = inScope.Count(i => i.CanSelect);
        IncludedCount = inScope.Count(i => i.IsSelected);
    }

    private bool IsTypeIncluded(ObjectDiffItem item) => TypeFilters.Any(f => f.Type == item.Type && f.IsChecked);

    private bool IsVisible(ObjectDiffItem item)
    {
        var status = StatusFilters.FirstOrDefault(f => f.IsSelected)?.Filter ?? StatusFilter.AllChanges;
        var statusMatches = status switch
        {
            StatusFilter.AllChanges => item.Status != DiffStatus.Equal,
            StatusFilter.Different => item.Status == DiffStatus.Different,
            StatusFilter.OnlyInSource => item.Status == DiffStatus.OnlyInSource,
            StatusFilter.OnlyInTarget => item.Status == DiffStatus.OnlyInTarget,
            _ => item.Status == DiffStatus.Equal,
        };

        return statusMatches
            && IsTypeIncluded(item)
            && (string.IsNullOrWhiteSpace(SearchText) || item.Name.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
