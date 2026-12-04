using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Sync;
using Microsoft.Win32;

namespace DeltaBridge.App.ViewModels;

/// <summary>What the script page needs: the connections, the comparison and the objects the user picked.</summary>
public sealed record SyncRequest(CompareRequest Connections, SchemaComparison Comparison, IReadOnlyList<ObjectDiff> Selection);

public enum SyncPhase
{
    Review,
    Deploying,
    Deployed,
    Failed,
}

/// <summary>
/// Step 2 and 3 of a sync: review the generated script and its pre-flight checks, then deploy.
/// Deploying needs every data-loss warning acknowledged, no blockers, and for a PROD target the
/// database name typed out.
/// </summary>
public sealed partial class SyncScriptViewModel(PreflightChecker preflight, SyncDeployer deployer, CompareService compareService, AppSettings settings) : ObservableObject
{
    private SyncRequest? _request;
    private SyncScript? _script;
    private CancellationTokenSource? _cancellation;

    /// <summary>Raised to go back to the compare page; the argument says whether to compare again first.</summary>
    public event EventHandler<bool>? BackRequested;

    public ObservableCollection<WarningItem> Warnings { get; } = [];

    public ObservableCollection<DeployStepItem> DeploySteps { get; } = [];

    [ObservableProperty]
    private string _scriptText = string.Empty;

    [ObservableProperty]
    private string _fileName = string.Empty;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _targetLabel = string.Empty;

    [ObservableProperty]
    private string _targetDatabase = string.Empty;

    [ObservableProperty]
    private EnvironmentTag _targetEnvironment;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReviewing), nameof(ShowProgress))]
    private SyncPhase _phase;

    [ObservableProperty]
    private bool _isCountingRows;

    [ObservableProperty]
    private string _confirmText = string.Empty;

    [ObservableProperty]
    private string _resultText = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    public bool IsProd => TargetEnvironment == EnvironmentTag.Prod;

    /// <summary>True when the target's name must be typed before a deploy (Settings › Safety).</summary>
    public bool NeedsConfirmation => settings.NeedsConfirmation(TargetEnvironment);

    public string TargetTag => TargetEnvironment.ToString().ToUpperInvariant();

    public bool IsReviewing => Phase == SyncPhase.Review;

    public bool ShowProgress => Phase != SyncPhase.Review;

    public bool HasBlockers => Warnings.Any(w => w.Level == WarningLevel.Blocker);

    public bool HasNoWarnings => Warnings.Count == 0 && !IsEmpty;

    /// <summary>Why the deploy button is disabled, or what it is about to do.</summary>
    public string DeployHint
    {
        get
        {
            if (IsEmpty) return "Nothing to deploy.";
            if (HasBlockers) return "Resolve the blockers above: change the selection on the compare page.";
            var open = Warnings.Count(w => w.NeedsAcknowledgement && !w.IsAcknowledged);
            if (open > 0) return open == 1 ? "Acknowledge the data loss above." : $"Acknowledge the {open} data-loss warnings above.";
            if (NeedsConfirmation && !ConfirmMatches) return $"Type {TargetDatabase} to confirm.";
            return "Runs in one transaction. The first error rolls everything back.";
        }
    }

    private bool ConfirmMatches => string.Equals(ConfirmText.Trim(), TargetDatabase, StringComparison.Ordinal);

    public async Task LoadAsync(SyncRequest request)
    {
        _cancellation?.Cancel();
        _cancellation = new CancellationTokenSource();
        _request = request;

        var target = request.Connections.Target;
        TargetEnvironment = target.Environment;
        TargetDatabase = request.Comparison.Target.DatabaseName;
        TargetLabel = $"{target.Server} · {TargetDatabase}";
        ConfirmText = string.Empty;
        ResultText = string.Empty;
        DeploySteps.Clear();
        Phase = SyncPhase.Review;

        _script = new SyncScriptGenerator().Generate(request.Comparison, request.Selection);
        ScriptText = _script.ToSql();
        FileName = _script.SuggestedFileName;
        IsEmpty = _script.IsEmpty;
        var lines = ScriptText.Count(c => c == '\n');
        Summary = string.Create(CultureInfo.CurrentCulture,
            $"{lines:N0} lines · {request.Selection.Count} objects · {_script.Steps.Count} steps");
        StatusText = "Review the script and the pre-flight checks.";
        ShowWarnings(_script.Warnings);

        if (_script.Warnings.Any(w => w.CountQuery is not null))
        {
            IsCountingRows = true;
            try
            {
                var counted = await preflight.CountAsync(TargetConnectionString, _script.Warnings, _cancellation.Token);
                if (_request == request)
                {
                    _script = _script.WithWarnings(counted);
                    ScriptText = _script.ToSql();
                    for (var i = 0; i < counted.Count && i < Warnings.Count; i++)
                    {
                        Warnings[i].Update(counted[i]);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // A newer script replaced this one.
            }
            catch (Exception ex)
            {
                StatusText = $"Could not count affected rows: {ex.Message}";
            }
            finally
            {
                IsCountingRows = false;
            }
        }
    }

    private string TargetConnectionString => _request!.Connections.Target.BuildConnectionString(_request.Connections.TargetPassword);

    private void ShowWarnings(IReadOnlyList<SyncWarning> warnings)
    {
        foreach (var item in Warnings)
        {
            item.PropertyChanged -= OnWarningChanged;
        }

        Warnings.Clear();
        foreach (var warning in warnings)
        {
            var item = new WarningItem(warning);
            item.PropertyChanged += OnWarningChanged;
            Warnings.Add(item);
        }

        RefreshDeployState();
    }

    private void OnWarningChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WarningItem.IsAcknowledged))
        {
            RefreshDeployState();
        }
    }

    partial void OnConfirmTextChanged(string value) => RefreshDeployState();

    partial void OnTargetEnvironmentChanged(EnvironmentTag value)
    {
        OnPropertyChanged(nameof(IsProd));
        OnPropertyChanged(nameof(NeedsConfirmation));
        OnPropertyChanged(nameof(TargetTag));
        RefreshDeployState();
    }

    partial void OnPhaseChanged(SyncPhase value) => RefreshDeployState();

    private void RefreshDeployState()
    {
        OnPropertyChanged(nameof(HasBlockers));
        OnPropertyChanged(nameof(HasNoWarnings));
        OnPropertyChanged(nameof(DeployHint));
        DeployCommand.NotifyCanExecuteChanged();
    }

    private bool CanDeploy() =>
        _script is { IsEmpty: false, HasBlockers: false }
        && Phase is SyncPhase.Review or SyncPhase.Failed
        && Warnings.All(w => !w.NeedsAcknowledgement || w.IsAcknowledged)
        && (!NeedsConfirmation || ConfirmMatches);

    [RelayCommand(CanExecute = nameof(CanDeploy))]
    private async Task DeployAsync()
    {
        var script = _script!;
        DeploySteps.Clear();
        foreach (var step in script.Steps)
        {
            DeploySteps.Add(new DeployStepItem(step.Title));
        }

        Phase = SyncPhase.Deploying;
        StatusText = $"Deploying to {TargetLabel}…";
        _cancellation = new CancellationTokenSource();

        // Created on the UI thread, so reports arrive here.
        var progress = new Progress<DeployProgress>(p =>
        {
            for (var i = 0; i < DeploySteps.Count; i++)
            {
                DeploySteps[i].State = i < p.StepIndex ? DeployStepState.Done : i == p.StepIndex ? DeployStepState.Running : DeployStepState.Pending;
            }
        });

        DeployResult result;
        try
        {
            result = await deployer.DeployAsync(TargetConnectionString, script, progress, _cancellation.Token);
        }
        catch (Exception ex)
        {
            result = new DeployResult(false, TimeSpan.Zero, Error: ex.Message);
        }

        if (!result.Succeeded)
        {
            if (result.FailedStep is { } failed && failed < DeploySteps.Count)
            {
                DeploySteps[failed].State = DeployStepState.Failed;
                for (var i = failed + 1; i < DeploySteps.Count; i++) DeploySteps[i].State = DeployStepState.Pending;
            }

            Phase = SyncPhase.Failed;
            ResultText = $"Deploy failed: {result.Error} Nothing was changed; the transaction was rolled back.";
            StatusText = "Deploy failed and was rolled back.";
            return;
        }

        foreach (var step in DeploySteps)
        {
            step.State = DeployStepState.Done;
        }

        Phase = SyncPhase.Deployed;
        ResultText = string.Create(CultureInfo.CurrentCulture, $"Deployed in {result.Elapsed.TotalSeconds:0.0} s. Checking the result…");
        StatusText = "Deployed.";
        await VerifyAsync(result.Elapsed);
    }

    /// <summary>Compares again, so the user sees that the selected objects now match.</summary>
    private async Task VerifyAsync(TimeSpan elapsed)
    {
        var request = _request!;
        try
        {
            var after = await compareService.CompareAsync(
                request.Connections.Source.BuildConnectionString(request.Connections.SourcePassword),
                TargetConnectionString,
                request.Comparison.Options);
            var stillDifferent = after.Differences.Count(d => request.Selection.Any(s => s.Type == d.Type && ObjectName.IgnoreCase.Equals(s.Name, d.Name)));
            var remaining = after.Differences.Count();
            ResultText = string.Create(CultureInfo.CurrentCulture, $"Deployed in {elapsed.TotalSeconds:0.0} s. ") + (stillDifferent == 0
                ? $"Every deployed object now matches the source{(remaining > 0 ? $"; {remaining} other differences were not selected." : ".")}"
                : $"{stillDifferent} deployed objects still differ. Compare again to see why.");
        }
        catch (Exception ex)
        {
            ResultText = string.Create(CultureInfo.CurrentCulture, $"Deployed in {elapsed.TotalSeconds:0.0} s. The check afterwards failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void Cancel() => _cancellation?.Cancel();

    [RelayCommand]
    private void Copy()
    {
        Clipboard.SetText(ScriptText);
        StatusText = "Script copied to the clipboard.";
    }

    [RelayCommand]
    private void Save()
    {
        var dialog = new SaveFileDialog
        {
            FileName = FileName,
            DefaultExt = ".sql",
            Filter = "SQL script (*.sql)|*.sql|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, ScriptText);
            StatusText = $"Saved {dialog.FileName}";
        }
    }

    [RelayCommand]
    private void Back()
    {
        _cancellation?.Cancel();
        BackRequested?.Invoke(this, Phase == SyncPhase.Deployed);
    }
}

/// <summary>A pre-flight check on the script page.</summary>
public sealed partial class WarningItem(SyncWarning warning) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowsText))]
    private SyncWarning _warning = warning;

    public WarningLevel Level => Warning.Level;

    public string Title => Warning.Title;

    public string Detail => Warning.Detail;

    public string? RowsText => Warning.AffectedRowsText;

    /// <summary>Data loss is never deployed by accident: each one is ticked off.</summary>
    public bool NeedsAcknowledgement => Level == WarningLevel.DataLoss;

    [ObservableProperty]
    private bool _isAcknowledged;

    public void Update(SyncWarning counted) => Warning = counted;
}

public enum DeployStepState
{
    Pending,
    Running,
    Done,
    Failed,
}

public sealed partial class DeployStepItem(string title) : ObservableObject
{
    public string Title { get; } = title;

    [ObservableProperty]
    private DeployStepState _state;
}
