using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Projects;
using DeltaBridge.Core.Transfer;

namespace DeltaBridge.App.ViewModels;

public enum TransferPhase
{
    /// <summary>No tables loaded yet.</summary>
    Setup,

    /// <summary>Tables listed; the user picks which to copy.</summary>
    Ready,
    Running,
    Finished,
}

/// <summary>
/// Copies table data from the Home page's source to its target. Nothing is selected by default.
/// Starting needs at least one table and, for a PROD target, its database name typed out.
/// </summary>
public sealed partial class TransferViewModel : ObservableObject
{
    private static readonly int[] ParallelChoices = [1, 2, 4, 8];

    private readonly DataTransferService _service;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _stopwatch = new();
    private readonly Queue<(TimeSpan At, long Rows)> _rateWindow = new();
    private CancellationTokenSource? _cancellation;
    private string? _plannedFor;

    public TransferViewModel(HomeViewModel home, DataTransferService service, AppSettings settings)
    {
        Home = home;
        _service = service;
        _settings = settings;
        settings.DefaultsChanged += OnDefaultsChanged;
        ApplyDefaults();
        home.Source.PropertyChanged += OnConnectionChanged;
        home.Target.PropertyChanged += OnConnectionChanged;
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clock.Tick += (_, _) => UpdateTotals();
    }

    /// <summary>Source and target come from the Home page, so they are entered once.</summary>
    public HomeViewModel Home { get; }

    public ObservableCollection<TransferTableItem> Tables { get; } = [];

    public ObservableCollection<TransferLogEntry> Log { get; } = [];

    public IReadOnlyList<int> Parallels => ParallelChoices;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(CanEditSelection), nameof(HasTables), nameof(CanVerify))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(LoadTablesCommand), nameof(CancelCommand))]
    private TransferPhase _phase;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadTablesCommand))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppendExisting), nameof(StartHint))]
    private bool _replaceExisting = true;

    [ObservableProperty]
    private int _maxParallel = 4;

    [ObservableProperty]
    private int _batchSize = 50_000;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private string _confirmText = string.Empty;

    [ObservableProperty]
    private string _statusText = "Choose a source and a target on the Home page, then load the tables.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private int _selectedCount;

    [ObservableProperty]
    private long _selectedRows;

    // Totals shown while running.
    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private long _rowsCopied;

    [ObservableProperty]
    private string _rateText = "—";

    [ObservableProperty]
    private string _elapsedText = "00:00";

    [ObservableProperty]
    private string _remainingText = "—";

    [ObservableProperty]
    private string _workersText = string.Empty;

    [ObservableProperty]
    private string _resultText = string.Empty;

    public bool IsRunning => Phase == TransferPhase.Running;

    public bool CanEditSelection => Phase is TransferPhase.Ready or TransferPhase.Finished;

    public bool HasTables => Phase != TransferPhase.Setup;

    public string TargetDatabase => Home.Target.Database.Trim();

    public bool IsProd => Home.Target.IsProduction;

    /// <summary>True when the target's name must be typed before a transfer (Settings › Safety).</summary>
    public bool NeedsConfirmation => _settings.NeedsConfirmation(Home.Target.Environment);

    public string TargetTag => Home.Target.Environment.ToString().ToUpperInvariant();

    /// <summary>The other radio button of <see cref="ReplaceExisting"/>.</summary>
    public bool AppendExisting
    {
        get => !ReplaceExisting;
        set => ReplaceExisting = !value;
    }

    public string StartHint
    {
        get
        {
            if (SelectedCount == 0) return "Select the tables to copy.";
            if (NeedsConfirmation && !ConfirmMatches) return $"Type {TargetDatabase} to confirm.";
            return ReplaceExisting
                ? $"Replaces all rows in {SelectedCount} target tables. Each table loads in its own transaction."
                : $"Adds rows to {SelectedCount} target tables. Each table loads in its own transaction.";
        }
    }

    private bool ConfirmMatches => string.Equals(ConfirmText.Trim(), TargetDatabase, StringComparison.Ordinal);

    private string SourceConnectionString => Home.Source.ToProfile().BuildConnectionString(Home.Source.Password);

    private string TargetConnectionString => Home.Target.ToProfile().BuildConnectionString(Home.Target.Password);

    [RelayCommand(CanExecute = nameof(CanLoadTables))]
    private async Task LoadTablesAsync()
    {
        IsLoading = true;
        StatusText = "Reading both schemas…";
        try
        {
            var plan = await _service.PlanAsync(SourceConnectionString, TargetConnectionString);
            foreach (var item in Tables)
            {
                item.PropertyChanged -= OnTableChanged;
            }

            Tables.Clear();
            foreach (var table in plan.Tables)
            {
                var item = new TransferTableItem(table);
                item.PropertyChanged += OnTableChanged;
                Tables.Add(item);
            }

            Log.Clear();
            ResultText = string.Empty;
            _plannedFor = PlanKey();
            Phase = TransferPhase.Ready;
            UpdateSelection();
            var blocked = plan.Tables.Count(t => !t.CanCopy);
            var summary = string.Create(CultureInfo.CurrentCulture, $"{plan.Tables.Count} tables, about {plan.EstimatedRows:N0} rows");
            StatusText = blocked > 0 ? $"{summary}; {blocked} cannot be copied (see their notes)." : $"{summary}.";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not read the tables: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private bool CanLoadTables() => !IsLoading && !IsRunning && Home.Source.IsComplete && Home.Target.IsComplete;

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Tables.Where(t => t.CanCopy))
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Tables)
        {
            item.IsSelected = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        var selected = Tables.Where(t => t.IsSelected).ToList();
        foreach (var item in Tables)
        {
            item.Reset(queued: item.IsSelected);
        }

        Log.Clear();
        ResultText = string.Empty;
        _rateWindow.Clear();
        Phase = TransferPhase.Running;
        StatusText = $"Copying {selected.Count} tables to {Home.Target.Server} · {TargetDatabase}…";
        _cancellation = new CancellationTokenSource();
        _stopwatch.Restart();
        _clock.Start();

        var options = TransferOptions.Default with
        {
            ExistingRows = ReplaceExisting ? ExistingRows.Replace : ExistingRows.Append,
            MaxParallelTables = MaxParallel,
            BatchSize = Math.Max(1, BatchSize),
            KeepIdentity = _settings.Transfer.KeepIdentity,
        };

        // Both are created on the UI thread, so their reports arrive here.
        var byName = selected.ToDictionary(t => t.Table.Name.ToString(), StringComparer.OrdinalIgnoreCase);
        var progress = new Progress<TableProgress>(p =>
        {
            if (byName.TryGetValue(p.Table.ToString(), out var item))
            {
                item.Update(p);
            }
        });
        var log = new Progress<TransferLogEntry>(entry => Log.Insert(0, entry));

        try
        {
            var result = await _service.RunAsync(SourceConnectionString, TargetConnectionString, [.. selected.Select(t => t.Table)], options, progress, log, _cancellation.Token);
            ResultText = result.Cancelled
                ? "Cancelled. Tables that had finished keep their new rows; the others were rolled back."
                : result.Succeeded
                    ? string.Create(CultureInfo.CurrentCulture, $"Completed: {result.RowsCopied:N0} rows in {result.Elapsed.TotalSeconds:0.0} s.")
                    : $"{result.Failed} of {selected.Count} tables failed and were rolled back. See the log.";
            StatusText = ResultText;
            RunFinished?.Invoke(this, result.Cancelled
                ? RunReport.Now(RunOutcome.Cancelled, "Cancelled")
                : result.Succeeded
                    ? RunReport.Now(RunOutcome.Completed, string.Create(CultureInfo.CurrentCulture, $"Transferred {result.RowsCopied:N0} rows"))
                    : RunReport.Now(RunOutcome.Failed, RunReport.Count(result.Failed, "table") + " failed"));
        }
        catch (Exception ex)
        {
            ResultText = $"Transfer failed: {ex.Message}";
            StatusText = ResultText;
            RunFinished?.Invoke(this, RunReport.Now(RunOutcome.Failed, "Failed"));
        }
        finally
        {
            _clock.Stop();
            UpdateTotals();
            RateText = "—";
            RemainingText = "00:00";
            Phase = TransferPhase.Finished;
        }
    }

    private bool CanStart() => CanEditSelection && SelectedCount > 0 && (!NeedsConfirmation || ConfirmMatches);

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel() => _cancellation?.Cancel();

    /// <summary>Raised when a transfer ends, so a saved project can record how it went.</summary>
    public event EventHandler<ProjectRun>? RunFinished;

    /// <summary>Raised to compare the rows of the tables the last run copied.</summary>
    public event EventHandler<IReadOnlyCollection<Core.Model.ObjectName>>? VerifyRequested;

    public bool CanVerify => Phase == TransferPhase.Finished && Tables.Any(t => t.State == TableState.Done);

    [RelayCommand]
    private void Verify() => VerifyRequested?.Invoke(this, [.. Tables.Where(t => t.State == TableState.Done).Select(t => t.Table.Name)]);

    private void UpdateTotals()
    {
        var selected = Tables.Where(t => t.State is not null).ToList();
        var total = Math.Max(1, selected.Sum(t => t.EstimatedRows));
        var copied = selected.Sum(t => t.RowsCopied);
        RowsCopied = copied;
        Percent = Math.Min(100, 100.0 * copied / total);
        var elapsed = _stopwatch.Elapsed;
        ElapsedText = Clock(elapsed);

        // Rate over the last few seconds, so it follows the current speed rather than the average.
        _rateWindow.Enqueue((elapsed, copied));
        while (_rateWindow.Count > 1 && elapsed - _rateWindow.Peek().At > TimeSpan.FromSeconds(5))
        {
            _rateWindow.Dequeue();
        }

        var (since, rowsThen) = _rateWindow.Peek();
        var seconds = (elapsed - since).TotalSeconds;
        var rate = seconds > 0.2 ? (copied - rowsThen) / seconds : 0;
        RateText = rate > 0 ? Short(rate) : "—";
        RemainingText = rate > 0 ? Clock(TimeSpan.FromSeconds(Math.Max(0, total - copied) / rate)) : "—";

        var active = selected.Count(t => t.State is TableState.Copying or TableState.RebuildingIndexes);
        WorkersText = $"{active} / {MaxParallel}";

        foreach (var table in selected)
        {
            table.Tick();
        }
    }

    private void OnTableChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TransferTableItem.IsSelected))
        {
            UpdateSelection();
        }
    }

    private void UpdateSelection()
    {
        SelectedCount = Tables.Count(t => t.IsSelected);
        SelectedRows = Tables.Where(t => t.IsSelected).Sum(t => t.EstimatedRows);
        OnPropertyChanged(nameof(StartHint));
    }

    partial void OnConfirmTextChanged(string value) => OnPropertyChanged(nameof(StartHint));

    /// <summary>Takes the Settings page's transfer defaults; a transfer that is running keeps its own.</summary>
    private void ApplyDefaults()
    {
        var transfer = _settings.Transfer;
        ReplaceExisting = transfer.ReplaceExisting;
        MaxParallel = ParallelChoices.Contains(transfer.MaxParallelTables) ? transfer.MaxParallelTables : 4;
        BatchSize = Math.Max(1, transfer.BatchSize);
    }

    private void OnDefaultsChanged(object? sender, SettingsSection section)
    {
        if (section == SettingsSection.Transfer && !IsRunning)
        {
            ApplyDefaults();
        }
        else if (section == SettingsSection.Safety)
        {
            OnPropertyChanged(nameof(NeedsConfirmation));
            OnPropertyChanged(nameof(StartHint));
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        LoadTablesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(TargetDatabase));
        OnPropertyChanged(nameof(IsProd));
        OnPropertyChanged(nameof(NeedsConfirmation));
        OnPropertyChanged(nameof(TargetTag));
        OnPropertyChanged(nameof(StartHint));
        StartCommand.NotifyCanExecuteChanged();

        // A plan is only good for the databases it was made for.
        if (Phase is TransferPhase.Ready or TransferPhase.Finished && _plannedFor != PlanKey())
        {
            Tables.Clear();
            Phase = TransferPhase.Setup;
            UpdateSelection();
            StatusText = "The connections changed. Load the tables again.";
        }

        StartCommand.NotifyCanExecuteChanged();
    }

    private string PlanKey() => $"{Home.Source.Server}|{Home.Source.Database}|{Home.Target.Server}|{Home.Target.Database}";

    internal static string Clock(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

    internal static string Short(double value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000).ToString("0.00", CultureInfo.CurrentCulture) + " M",
        >= 1_000 => (value / 1_000).ToString("0.0", CultureInfo.CurrentCulture) + " K",
        _ => Math.Round(value).ToString(CultureInfo.CurrentCulture),
    };
}

/// <summary>One row of the transfer table: the plan before a run, live progress during it.</summary>
public sealed partial class TransferTableItem(TableTransfer table) : ObservableObject
{
    private TimeSpan _elapsed;

    public TableTransfer Table { get; } = table;

    public string Name => Table.Name.ToString();

    public bool CanCopy => Table.CanCopy;

    public long EstimatedRows => Table.EstimatedRows ?? 0;

    /// <summary>The problem, or the notes, for the tooltip and the detail line.</summary>
    public string? Detail => Table.Problem ?? (Table.Notes.Count > 0 ? string.Join(Environment.NewLine, Table.Notes) : null);

    public bool HasDetail => Detail is not null;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary><c>null</c> when the table is not part of the current run.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private TableState? _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Percent), nameof(RowsText))]
    private long _rowsCopied;

    [ObservableProperty]
    private string _rateText = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private string? _error;

    public double Percent => State == TableState.Done ? 100 : EstimatedRows == 0 ? 0 : Math.Min(100, 100.0 * RowsCopied / EstimatedRows);

    public string RowsText => string.Create(CultureInfo.CurrentCulture, $"{RowsCopied:N0} / {TransferViewModel.Short(EstimatedRows)}");

    public string StatusText => State switch
    {
        TableState.Queued => "Queued",
        TableState.Copying => "Copying",
        TableState.RebuildingIndexes => "Rebuilding indexes",
        TableState.Done => "Done",
        TableState.Failed => "Failed",
        TableState.Cancelled => "Cancelled",
        TableState.Skipped => "Skipped",
        _ => CanCopy ? string.Empty : "Cannot copy",
    };

    public void Reset(bool queued)
    {
        State = queued ? TableState.Queued : null;
        RowsCopied = 0;
        RateText = "—";
        Error = null;
        _elapsed = TimeSpan.Zero;
    }

    public void Update(TableProgress progress)
    {
        State = progress.State;
        RowsCopied = progress.RowsCopied;
        Error = progress.Error;
        _elapsed = progress.Elapsed;
        OnPropertyChanged(nameof(Percent));
    }

    /// <summary>Called by the page clock: rows per second while copying.</summary>
    public void Tick() =>
        RateText = State == TableState.Copying && _elapsed.TotalSeconds > 0.5 ? TransferViewModel.Short(RowsCopied / _elapsed.TotalSeconds) : "—";
}
