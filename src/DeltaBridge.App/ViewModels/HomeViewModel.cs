using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.Core.Connections;

namespace DeltaBridge.App.ViewModels;

/// <summary>What the schema compare page needs to start a comparison.</summary>
public sealed record CompareRequest(ConnectionProfile Source, string? SourcePassword, ConnectionProfile Target, string? TargetPassword);

public sealed partial class HomeViewModel : ObservableObject
{
    public HomeViewModel()
    {
        Source.PropertyChanged += OnConnectionChanged;
        Target.PropertyChanged += OnConnectionChanged;
    }

    public ConnectionInputViewModel Source { get; } = new("SOURCE", EnvironmentTag.Dev);

    public ConnectionInputViewModel Target { get; } = new("TARGET", EnvironmentTag.Prod);

    /// <summary>Raised when the user starts a comparison; the shell navigates and runs it.</summary>
    public event EventHandler<CompareRequest>? CompareRequested;

    [RelayCommand]
    private void Swap()
    {
        var copy = new ConnectionInputViewModel(string.Empty, EnvironmentTag.Dev);
        copy.CopyFrom(Source);
        Source.CopyFrom(Target);
        Target.CopyFrom(copy);
    }

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private void Compare() =>
        CompareRequested?.Invoke(this, new CompareRequest(Source.ToProfile(), Source.Password, Target.ToProfile(), Target.Password));

    private bool CanCompare() => Source.IsComplete && Target.IsComplete;

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionInputViewModel.IsComplete))
        {
            CompareCommand.NotifyCanExecuteChanged();
        }
    }
}
