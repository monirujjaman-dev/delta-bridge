using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Projects;
using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Transfer;
using Microsoft.Win32;

namespace DeltaBridge.App.ViewModels;

public enum DataComparePhase
{
    /// <summary>Nothing compared yet.</summary>
    Setup,
    Comparing,
    Ready,
    Syncing,
}

/// <summary>A tab in the row panel.</summary>
public sealed record RowTab(RowCategory Category, string Label);

/// <summary>
/// Compares rows of the Home page's source and target, shows the differences of one table at a time,
/// and syncs the selected tables. Tables with differences are selected after a compare; deleting rows
/// that are only in the target is off until the user turns it on.
/// </summary>
public sealed partial class DataCompareViewModel : ObservableObject
{
    /// <summary>Rows shown per tab; the sync uses every row.</summary>
    public const int RowsShown = 200;

    private readonly DataCompareService _compare;
    private readonly DataSyncService _sync;
    private readonly AppSettings _settings;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _rowsCancellation;
    private DataCompareResult? _result;

    public DataCompareViewModel(HomeViewModel home, DataCompareService compare, DataSyncService sync, AppSettings settings)
    {
        Home = home;
        _compare = compare;
        _sync = sync;
        _settings = settings;
        home.Source.PropertyChanged += OnConnectionChanged;
        home.Target.PropertyChanged += OnConnectionChanged;
        settings.DefaultsChanged += OnDefaultsChanged;
        ApplyDefaults();
    }

    public HomeViewModel Home { get; }

    public ObservableCollection<DataTableItem> Tables { get; } = [];

    public ObservableCollection<string> Columns { get; } = [];

    public ObservableCollection<DataRowItem> Rows { get; } = [];

    public ObservableCollection<RowTab> Tabs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(HasResult), nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(CancelCommand), nameof(SyncCommand), nameof(GenerateScriptCommand))]
    private DataComparePhase _phase;

    [ObservableProperty]
    private bool _isExact;

    [ObservableProperty]
    private string _ignoredColumns = string.Empty;

    [ObservableProperty]
    private DataTableItem? _selectedTable;

    [ObservableProperty]
    private RowTab? _selectedTab;

    [ObservableProperty]
    private bool _isLoadingRows;

    [ObservableProperty]
    private string _rowsText = string.Empty;

    [ObservableProperty]
    private string _keyText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncHint))]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand), nameof(GenerateScriptCommand))]
    private bool _insert = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncHint))]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand), nameof(GenerateScriptCommand))]
    private bool _update = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncHint))]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand), nameof(GenerateScriptCommand))]
    private bool _delete;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncHint))]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    private string _confirmText = string.Empty;

    [ObservableProperty]
    private string _statusText = "Choose a source and a target on the Home page, then compare.";

    // Totals for the selected tables, shown on the sync bar.
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand), nameof(GenerateScriptCommand))]
    private int _selectedCount;

    [ObservableProperty]
    private long _insertCount;

    [ObservableProperty]
    private long _updateCount;

    [ObservableProperty]
    private long _deleteCount;

    public bool IsBusy => Phase is DataComparePhase.Comparing or DataComparePhase.Syncing;

    public bool HasResult => Phase != DataComparePhase.Setup;

    public bool CanEdit => Phase == DataComparePhase.Ready;

    public bool IsProd => Home.Target.IsProduction;

    /// <summary>True when the target's name must be typed before a sync (Settings › Safety).</summary>
    public bool NeedsConfirmation => _settings.NeedsConfirmation(Home.Target.Environment);

    public string TargetDatabase => Home.Target.Database.Trim();

    public string SyncTitle => $"Sync {Home.Source.Environment.ToString().ToUpperInvariant()} → {Home.Target.Environment.ToString().ToUpperInvariant()}";

    private bool ConfirmMatches => string.Equals(ConfirmText.Trim(), TargetDatabase, StringComparison.Ordinal);

    private long Changes => (Insert ? InsertCount : 0) + (Update ? UpdateCount : 0) + (Delete ? DeleteCount : 0);

    public string SyncHint
    {
        get
        {
            if (SelectedCount == 0) return "Select tables with differences to sync.";
            if (Changes == 0) return "Nothing to change with these options.";
            if (NeedsConfirmation && !ConfirmMatches) return $"Type {TargetDatabase} to confirm.";
            return string.Create(CultureInfo.CurrentCulture, $"{Changes:N0} rows change in one transaction; any error rolls all of it back.");
        }
    }

    private string SourceConnectionString => Home.Source.ToProfile().BuildConnectionString(Home.Source.Password);

    private string TargetConnectionString => Home.Target.ToProfile().BuildConnectionString(Home.Target.Password);

    private DataCompareOptions Options => DataCompareOptions.Default with
    {
        Mode = IsExact ? DataCompareMode.Exact : DataCompareMode.Fast,
        ChunkSize = Math.Max(1, _settings.Data.ChunkSize),
        MaxParallelTables = Math.Max(1, _settings.Data.MaxParallelTables),
        IgnoredColumns = [.. IgnoredColumns.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
    };

    private DataSyncOptions SyncOptions => new() { Insert = Insert, Update = Update, Delete = Delete };

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private Task CompareAsync() => RunAsync(null);

    private bool CanCompare() => !IsBusy && Home.Source.IsComplete && Home.Target.IsComplete;

    /// <summary>Compares every table, or only <paramref name="only"/> (e.g. the tables a transfer just copied).</summary>
    public async Task RunAsync(IReadOnlyCollection<ObjectName>? only)
    {
        if (!CanCompare())
        {
            return;
        }

        var previous = SelectedTable?.Name;
        Phase = DataComparePhase.Comparing;
        StatusText = "Reading both schemas…";
        _cancellation = new CancellationTokenSource();
        try
        {
            var options = Options;
            var plan = await _compare.PlanAsync(SourceConnectionString, TargetConnectionString, options, _cancellation.Token);
            var tables = only is null ? plan.Tables : [.. plan.Tables.Where(t => only.Contains(t.Name, ObjectName.IgnoreCase))];

            foreach (var item in Tables)
            {
                item.PropertyChanged -= OnTableChanged;
            }

            Tables.Clear();
            var byName = new Dictionary<ObjectName, DataTableItem>(ObjectName.IgnoreCase);
            foreach (var table in tables)
            {
                var item = new DataTableItem(table);
                item.PropertyChanged += OnTableChanged;
                byName[table.Name] = item;
                Tables.Add(item);
            }

            ClearRows();
            StatusText = $"Comparing {tables.Count(t => t.CanCompare)} tables ({(IsExact ? "every row hashed" : "chunk checksums")})…";
            var progress = new Progress<TableDataResult>(r =>
            {
                if (byName.TryGetValue(r.Table.Name, out var item))
                {
                    item.Update(r);
                }
            });
            var log = new Progress<TransferLogEntry>(e => StatusText = e.Text);
            _result = await _compare.CompareAsync(SourceConnectionString, TargetConnectionString, plan, tables, options, progress, log, _cancellation.Token);

            foreach (var item in Tables)
            {
                item.Update(_result.Tables.First(t => ObjectName.IgnoreCase.Equals(t.Table.Name, item.Name)));
                item.IsSelected = item.CanSync;
            }

            StatusText = Summary(_result);
            RunFinished?.Invoke(this, Report(_result));
            SelectedTable = Tables.FirstOrDefault(t => previous is not null && ObjectName.IgnoreCase.Equals(t.Name, previous.Value))
                ?? Tables.FirstOrDefault(t => t.HasDifferences)
                ?? Tables.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Compare cancelled.";
            RunFinished?.Invoke(this, RunReport.Now(RunOutcome.Cancelled, "Cancelled"));
        }
        catch (Exception ex)
        {
            StatusText = $"Compare failed: {ex.Message}";
            RunFinished?.Invoke(this, RunReport.Now(RunOutcome.Failed, "Failed"));
        }
        finally
        {
            Phase = Tables.Count > 0 ? DataComparePhase.Ready : DataComparePhase.Setup;
            UpdateTotals();
        }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _cancellation?.Cancel();

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync()
    {
        var tables = SelectedResults();
        Phase = DataComparePhase.Syncing;
        StatusText = $"Syncing {tables.Count} tables to {Home.Target.Server} · {TargetDatabase}…";
        _cancellation = new CancellationTokenSource();
        DataSyncResult? result = null;
        try
        {
            var log = new Progress<TransferLogEntry>(e => StatusText = e.Text);
            result = await _sync.SyncAsync(SourceConnectionString, TargetConnectionString, tables, SyncOptions, log, _cancellation.Token);
        }
        catch (Exception ex)
        {
            StatusText = $"Sync failed: {ex.Message}";
        }
        finally
        {
            Phase = DataComparePhase.Ready;
        }

        if (result is null)
        {
            return;
        }

        if (!result.Succeeded)
        {
            StatusText = $"Sync failed{(result.FailedTable is { } t ? $" on {t}" : string.Empty)} and was rolled back: {result.Error}";
            return;
        }

        ConfirmText = string.Empty;
        var done = string.Create(CultureInfo.CurrentCulture,
            $"Synced in {result.Elapsed.TotalSeconds:0.0} s: {result.Inserted:N0} inserted, {result.Updated:N0} updated, {result.Deleted:N0} deleted.");
        await RunAsync([.. Tables.Select(t => t.Name)]);
        StatusText = done + " Compared again: " + StatusText;
    }

    private bool CanSync() => CanEdit && SelectedCount > 0 && Changes > 0 && (!NeedsConfirmation || ConfirmMatches);

    [RelayCommand(CanExecute = nameof(CanScript))]
    private async Task GenerateScriptAsync()
    {
        if (_result is null)
        {
            return;
        }

        Phase = DataComparePhase.Syncing;
        StatusText = "Reading rows for the script…";
        try
        {
            var script = await _sync.ScriptAsync(SourceConnectionString, TargetConnectionString, _result, SelectedResults(), SyncOptions);
            Phase = DataComparePhase.Ready;
            var dialog = new SaveFileDialog
            {
                FileName = script.SuggestedFileName,
                DefaultExt = ".sql",
                Filter = "SQL script (*.sql)|*.sql|All files (*.*)|*.*",
            };
            if (dialog.ShowDialog() == true)
            {
                await File.WriteAllTextAsync(dialog.FileName, script.ToSql());
                StatusText = $"Saved {dialog.FileName} ({script.Steps.Count} steps).";
            }
            else
            {
                StatusText = Summary(_result);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Could not write the script: {ex.Message}";
        }
        finally
        {
            Phase = DataComparePhase.Ready;
        }
    }

    private bool CanScript() => CanEdit && SelectedCount > 0 && Changes > 0;

    private List<TableDataResult> SelectedResults() =>
        [.. Tables.Where(t => t.IsSelected && t.Result is { State: DataTableState.Different }).Select(t => t.Result!)];

    // ------------------------------------------------------------------ row panel

    partial void OnSelectedTableChanged(DataTableItem? value)
    {
        Tabs.Clear();
        if (value?.Result is { } result && value.HasDifferences)
        {
            Tabs.Add(new RowTab(RowCategory.Different, string.Create(CultureInfo.CurrentCulture, $"Different ({result.Different.Count:N0})")));
            Tabs.Add(new RowTab(RowCategory.SourceOnly, string.Create(CultureInfo.CurrentCulture, $"Only in source ({result.SourceOnly.Count:N0})")));
            Tabs.Add(new RowTab(RowCategory.TargetOnly, string.Create(CultureInfo.CurrentCulture, $"Only in target ({result.TargetOnly.Count:N0})")));
            SelectedTab = Tabs.FirstOrDefault(t => result.Keys(t.Category).Count > 0) ?? Tabs[0];
        }
        else
        {
            SelectedTab = null;
            ClearRows();
            RowsText = value is null ? string.Empty
                : value.Table.Problem is { } problem ? problem
                : value.State == DataTableState.Identical ? "Every row is identical."
                : string.Empty;
        }

        KeyText = value?.Table is { CanCompare: true } table
            ? $"Key: {string.Join(", ", table.Key)}" + (table.Notes.Count > 0 ? "  ·  " + string.Join("  ", table.Notes) : string.Empty)
            : string.Empty;
    }

    partial void OnSelectedTabChanged(RowTab? value)
    {
        if (value is not null && SelectedTable?.Result is { } result)
        {
            _ = LoadRowsAsync(result, value.Category);
        }
    }

    private async Task LoadRowsAsync(TableDataResult result, RowCategory category)
    {
        _rowsCancellation?.Cancel();
        _rowsCancellation = new CancellationTokenSource();
        var token = _rowsCancellation.Token;
        ClearRows();
        var total = result.Keys(category).Count;
        if (total == 0)
        {
            RowsText = "No rows in this category.";
            return;
        }

        IsLoadingRows = true;
        try
        {
            var rows = await DataCompareService.LoadRowsAsync(SourceConnectionString, TargetConnectionString, result, category, RowsShown, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            foreach (var column in result.Table.Columns)
            {
                Columns.Add(column.IsKey ? column.Name.ToUpperInvariant() + " (KEY)" : column.Name.ToUpperInvariant());
            }

            foreach (var row in rows)
            {
                Rows.Add(new DataRowItem(row, category));
            }

            RowsText = total > rows.Count
                ? string.Create(CultureInfo.CurrentCulture, $"Showing the first {rows.Count:N0} of {total:N0} rows. A sync uses all of them.")
                : string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RowsText = $"Could not read the rows: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsLoadingRows = false;
            }
        }
    }

    private void ClearRows()
    {
        Columns.Clear();
        Rows.Clear();
        RowsText = string.Empty;
    }

    // ------------------------------------------------------------------ totals and state

    private void OnTableChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DataTableItem.IsSelected))
        {
            UpdateTotals();
        }
    }

    private void UpdateTotals()
    {
        var selected = Tables.Where(t => t.IsSelected && t.Result is not null).ToList();
        SelectedCount = selected.Count;
        InsertCount = selected.Sum(t => (long)t.Result!.SourceOnly.Count);
        UpdateCount = selected.Sum(t => (long)t.Result!.Different.Count);
        DeleteCount = selected.Sum(t => (long)t.Result!.TargetOnly.Count);
        OnPropertyChanged(nameof(SyncHint));
        SyncCommand.NotifyCanExecuteChanged();
        GenerateScriptCommand.NotifyCanExecuteChanged();
    }

    partial void OnInsertChanged(bool value) => UpdateTotals();

    partial void OnUpdateChanged(bool value) => UpdateTotals();

    partial void OnDeleteChanged(bool value) => UpdateTotals();

    /// <summary>Takes the Settings page's data compare defaults; a run that is under way keeps its own.</summary>
    private void ApplyDefaults()
    {
        var data = _settings.Data;
        IsExact = data.Mode == DataCompareMode.Exact;
        IgnoredColumns = data.IgnoredColumns;
        Insert = data.Insert;
        Update = data.Update;
        Delete = data.Delete;
    }

    private void OnDefaultsChanged(object? sender, SettingsSection section)
    {
        if (section == SettingsSection.Data && !IsBusy)
        {
            ApplyDefaults();
        }
        else if (section == SettingsSection.Safety)
        {
            OnPropertyChanged(nameof(NeedsConfirmation));
            OnPropertyChanged(nameof(SyncHint));
            SyncCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        CompareCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsProd));
        OnPropertyChanged(nameof(NeedsConfirmation));
        OnPropertyChanged(nameof(TargetDatabase));
        OnPropertyChanged(nameof(SyncTitle));
        OnPropertyChanged(nameof(SyncHint));
        SyncCommand.NotifyCanExecuteChanged();

        // A result is only good for the databases it was made for.
        if (Phase == DataComparePhase.Ready && e.PropertyName is nameof(ConnectionInputViewModel.Server) or nameof(ConnectionInputViewModel.Database))
        {
            Tables.Clear();
            ClearRows();
            Tabs.Clear();
            _result = null;
            Phase = DataComparePhase.Setup;
            UpdateTotals();
            StatusText = "The connections changed. Compare again.";
        }
    }

    /// <summary>Raised when a compare ends, so a saved project can record how it went.</summary>
    public event EventHandler<ProjectRun>? RunFinished;

    private static ProjectRun Report(DataCompareResult result)
    {
        var differing = result.Tables.Count(t => t.State == DataTableState.Different);
        return result switch
        {
            { Cancelled: true } => RunReport.Now(RunOutcome.Cancelled, "Cancelled"),
            { Failed: > 0 } => RunReport.Now(RunOutcome.Failed, RunReport.Count(result.Failed, "table") + " failed"),
            _ when differing > 0 => RunReport.Now(RunOutcome.Different, RunReport.Count(differing, "table") + (differing == 1 ? " differs" : " differ")),
            _ => RunReport.Now(RunOutcome.Identical, "Identical"),
        };
    }

    private static string Summary(DataCompareResult result)
    {
        if (result.Cancelled)
        {
            return "Compare cancelled.";
        }

        var differing = result.Tables.Count(t => t.State == DataTableState.Different);
        var compared = result.Tables.Count(t => t.State is DataTableState.Identical or DataTableState.Different);
        var chunks = result.Tables.Sum(t => (long)t.Chunks);
        var text = string.Create(CultureInfo.CurrentCulture, $"Compared {compared:N0} tables in {result.Elapsed.TotalSeconds:0.0} s · {differing:N0} with differences");
        if (chunks > 0)
        {
            text += string.Create(CultureInfo.CurrentCulture, $" · {chunks:N0} chunks checksummed, {result.Tables.Sum(t => (long)t.ChunksRead):N0} read row by row");
        }

        return text + (result.Failed > 0 ? $" · {result.Failed} failed" : string.Empty);
    }
}

/// <summary>One row of the table list.</summary>
public sealed partial class DataTableItem(TableCompare table) : ObservableObject
{
    public TableCompare Table { get; } = table;

    public ObjectName Name => Table.Name;

    public string DisplayName => Table.Name.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(State), nameof(SourceRows), nameof(TargetRows), nameof(Identical), nameof(Different), nameof(SourceOnly), nameof(TargetOnly),
        nameof(StatusText), nameof(HasDifferences), nameof(CanSync), nameof(Detail))]
    private TableDataResult? _result;

    [ObservableProperty]
    private bool _isSelected;

    public DataTableState State => Result?.State ?? (Table.CanCompare ? DataTableState.Queued : DataTableState.Skipped);

    private bool Compared => State is DataTableState.Identical or DataTableState.Different;

    public string SourceRows => Count(Compared ? Result!.SourceRows : Table.EstimatedSourceRows);

    public string TargetRows => Table.MissingInTarget ? "—" : Count(Compared ? Result!.TargetRows : Table.EstimatedTargetRows);

    public string Identical => Compared ? Count(Result!.Identical) : "—";

    public string Different => Compared ? Count(Result!.Different.Count) : "—";

    public string SourceOnly => Compared ? Count(Result!.SourceOnly.Count) : "—";

    public string TargetOnly => Compared ? Count(Result!.TargetOnly.Count) : "—";

    public bool HasDifferences => Result?.HasDifferences == true;

    public bool CanSync => State == DataTableState.Different;

    public string StatusText => State switch
    {
        DataTableState.Queued => "Queued",
        DataTableState.Comparing => "Comparing",
        DataTableState.Identical => "Identical",
        DataTableState.Different => "Different",
        DataTableState.Failed => "Failed",
        DataTableState.Cancelled => "Cancelled",
        _ => Table.MissingInTarget ? "Missing in target" : "Cannot compare",
    };

    public string? Detail => Result?.Error ?? Table.Problem;

    public void Update(TableDataResult result) => Result = result;

    private static string Count(long? value) => value is { } v ? v.ToString("N0", CultureInfo.CurrentCulture) : "—";
}

/// <summary>A row in the row panel: one cell per compared column.</summary>
public sealed class DataRowItem
{
    public DataRowItem(RowPair row, RowCategory category)
    {
        Category = category;
        Glyph = category switch
        {
            RowCategory.Different => "≠",
            RowCategory.SourceOnly => "+",
            _ => "−",
        };
        var values = row.Source ?? row.Target ?? [];
        Cells = [.. values.Select((_, i) => new DataCellItem(
            DataValue.Display(row.Source is null ? row.Target![i] : row.Source[i]),
            row.Differs(i) ? DataValue.Display(row.Target![i]) : null))];
    }

    public RowCategory Category { get; }

    public string Glyph { get; }

    public IReadOnlyList<DataCellItem> Cells { get; }
}

/// <summary>A value; <see cref="Target"/> is set when the target holds something else.</summary>
public sealed record DataCellItem(string Value, string? Target)
{
    public bool IsChanged => Target is not null;
}
