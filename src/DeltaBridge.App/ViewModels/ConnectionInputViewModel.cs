using CommunityToolkit.Mvvm.ComponentModel;
using DeltaBridge.Core.Connections;

namespace DeltaBridge.App.ViewModels;

/// <summary>
/// One side (source or target) of a comparison: a saved connection picked in the connection manager,
/// plus its password for this session. The compare, data and transfer pages all read these two.
/// </summary>
public sealed partial class ConnectionInputViewModel(string role) : ObservableObject
{
    [ObservableProperty]
    private string _role = role;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Server), nameof(Database), nameof(Environment), nameof(IsProduction), nameof(IsComplete), nameof(Details), nameof(Authentication))]
    private ConnectionProfile? _profile;

    [ObservableProperty]
    private string? _password;

    /// <summary>The server's product from the last successful test, e.g. "SQL Server 2022".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Details))]
    private string? _product;

    public string Server => Profile?.Server ?? string.Empty;

    public string Database => Profile?.Database ?? string.Empty;

    public EnvironmentTag Environment => Profile?.Environment ?? EnvironmentTag.Dev;

    public AuthenticationKind Authentication => Profile?.Authentication ?? AuthenticationKind.Windows;

    public bool IsProduction => Profile?.Environment == EnvironmentTag.Prod;

    public bool IsComplete => Profile is not null;

    /// <summary>The line under the database name, e.g. "SQL Server 2022 · SQL login · read-only until deploy".</summary>
    public string Details => Profile is null
        ? "Choose a saved connection or add a new one."
        : string.Join(" · ", new[] { Product, AuthText(Profile), IsProduction ? "read-only until deploy" : null }.OfType<string>());

    public ConnectionProfile ToProfile() => Profile ?? throw new InvalidOperationException($"No {Role.ToLowerInvariant()} connection is chosen.");

    public void Use(ConnectionProfile? profile, string? password, string? product)
    {
        Profile = profile;
        Password = password;
        Product = product;
    }

    public void Clear() => Use(null, null, null);

    /// <summary>Copies the connection from the other side; used by Swap.</summary>
    public void CopyFrom(ConnectionInputViewModel other) => Use(other.Profile, other.Password, other.Product);

    public static string AuthText(ConnectionProfile profile) => profile.Authentication switch
    {
        AuthenticationKind.SqlLogin => string.IsNullOrWhiteSpace(profile.UserName) ? "SQL login" : $"SQL login {profile.UserName}",
        AuthenticationKind.EntraInteractive => "Microsoft Entra",
        _ => "Windows auth",
    };
}
