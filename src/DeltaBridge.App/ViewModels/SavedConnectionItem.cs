using CommunityToolkit.Mvvm.ComponentModel;
using DeltaBridge.Core.Connections;

namespace DeltaBridge.App.ViewModels;

/// <summary>A saved connection as listed in the connection manager and on the Home page.</summary>
public sealed partial class SavedConnectionItem(SavedConnection saved) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Server), nameof(Environment), nameof(Status), nameof(StatusText), nameof(Profile))]
    private SavedConnection _saved = saved;

    public Guid Id => Saved.Id;

    public ConnectionProfile Profile => Saved.Profile;

    /// <summary>The display name, or the database when there is none.</summary>
    public string Name => string.IsNullOrWhiteSpace(Profile.DisplayName) ? Profile.Database : Profile.DisplayName;

    public string Server => Profile.Server;

    public EnvironmentTag Environment => Profile.Environment;

    public ConnectionStatus Status => Saved.Status;

    public string StatusText => Status switch
    {
        ConnectionStatus.Ok => $"Last test succeeded{(Saved.Product is null ? string.Empty : $" · {Saved.Product}")}",
        ConnectionStatus.Failed => "Last test failed",
        _ => "Not tested yet",
    };

    public bool Matches(string? filter) =>
        string.IsNullOrWhiteSpace(filter)
        || Name.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || Server.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || Profile.Database.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || Environment.ToString().Equals(filter.Trim(), StringComparison.OrdinalIgnoreCase);
}
