using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.Core.Connections;

namespace DeltaBridge.App.ViewModels;

/// <summary>The editable fields for one side (source or target) of a comparison.</summary>
public sealed partial class ConnectionInputViewModel : ObservableObject
{
    public static IReadOnlyList<AuthenticationKind> AuthenticationKinds { get; } = Enum.GetValues<AuthenticationKind>();

    public static IReadOnlyList<EnvironmentTag> EnvironmentTags { get; } = Enum.GetValues<EnvironmentTag>();

    [ObservableProperty]
    private string _role;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComplete))]
    private string _server = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComplete))]
    private string _database = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSqlLogin), nameof(IsComplete))]
    private AuthenticationKind _authentication = AuthenticationKind.Windows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComplete))]
    private string? _userName;

    /// <summary>Kept in step with the PasswordBox in code-behind; WPF does not bind passwords.</summary>
    [ObservableProperty]
    private string? _password;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction))]
    private EnvironmentTag _environment;

    [ObservableProperty]
    private bool _trustServerCertificate;

    [ObservableProperty]
    private string? _testResult;

    [ObservableProperty]
    private bool? _testSucceeded;

    public ConnectionInputViewModel(string role, EnvironmentTag environment)
    {
        _role = role;
        _environment = environment;
    }

    public bool IsSqlLogin => Authentication == AuthenticationKind.SqlLogin;

    public bool IsProduction => Environment == EnvironmentTag.Prod;

    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Server) && !string.IsNullOrWhiteSpace(Database)
        && (!IsSqlLogin || !string.IsNullOrWhiteSpace(UserName));

    public ConnectionProfile ToProfile() => new()
    {
        Server = Server.Trim(),
        Database = Database.Trim(),
        Authentication = Authentication,
        UserName = UserName,
        Environment = Environment,
        TrustServerCertificate = TrustServerCertificate,
    };

    /// <summary>Copies every field from another editor; used by Swap.</summary>
    public void CopyFrom(ConnectionInputViewModel other)
    {
        Server = other.Server;
        Database = other.Database;
        Authentication = other.Authentication;
        UserName = other.UserName;
        Password = other.Password;
        Environment = other.Environment;
        TrustServerCertificate = other.TrustServerCertificate;
        TestResult = other.TestResult;
        TestSucceeded = other.TestSucceeded;
    }

    [RelayCommand]
    private async Task TestAsync(CancellationToken cancellationToken)
    {
        if (!IsComplete)
        {
            TestSucceeded = false;
            TestResult = "Enter a server and a database first.";
            return;
        }

        TestSucceeded = null;
        TestResult = "Connecting…";
        var result = await ConnectionTester.TestAsync(ToProfile().BuildConnectionString(Password), cancellationToken);
        TestSucceeded = result.Success && !result.IsUnsupportedVersion;
        TestResult = !result.Success
            ? result.Error
            : result.IsUnsupportedVersion
                ? $"SQL Server {result.ServerVersion} is older than 2016 and is not supported."
                : $"Connected · {result.Edition} {result.ServerVersion} · compatibility {result.CompatibilityLevel} · {result.RoundTrip.TotalMilliseconds:0} ms";
    }
}
