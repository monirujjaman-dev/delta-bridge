using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

/// <summary>What the connection manager hands back after "Save &amp; use".</summary>
public sealed record ConnectionChoice(ConnectionProfile Profile, string? Password, string? Product);

public enum ConnectionTestState
{
    None,
    Testing,
    Succeeded,
    Failed,
}

/// <summary>
/// The connection manager dialog: saved connections on the left, the selected one's settings on the right.
/// Saving writes the connection to <see cref="ConnectionStore"/> and its password (if remembered) to Windows DPAPI.
/// </summary>
public sealed partial class ConnectionManagerViewModel : ObservableObject
{
    private readonly ConnectionStore _store;
    private readonly ConnectionPasswords _passwords;
    private readonly ProjectStore _projects;
    private readonly AppSettings _settings;
    private readonly CancellationTokenSource _closing = new();
    private bool _loading;
    private string? _databasesFor;
    private string? _testedFor;
    private ConnectionTestResult? _lastTest;

    public ConnectionManagerViewModel(ConnectionStore store, ConnectionPasswords passwords, ProjectStore projects, AppSettings settings)
    {
        _store = store;
        _passwords = passwords;
        _projects = projects;
        _settings = settings;
        ConnectionsView = CollectionViewSource.GetDefaultView(Connections);
        ConnectionsView.Filter = o => o is SavedConnectionItem item && item.Matches(Filter);
        Reload();
    }

    public ObservableCollection<SavedConnectionItem> Connections { get; } = [];

    public ICollectionView ConnectionsView { get; }

    public bool HasConnections => Connections.Count > 0;

    public ObservableCollection<string> Databases { get; } = [];

    /// <summary>Raised with true after saving, false on cancel; the window closes.</summary>
    public event EventHandler<bool>? CloseRequested;

    /// <summary>Set after "Save &amp; use".</summary>
    public ConnectionChoice? Result { get; private set; }

    /// <summary>"Save &amp; use" when opened from a source or target card, "Save" from the connections list.</summary>
    [ObservableProperty]
    private string _saveLabel = "Save & use";

    [ObservableProperty]
    private string? _filter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    private SavedConnectionItem? _selected;

    public string Heading => Selected is null ? "New connection" : "Edit connection";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _server = string.Empty;

    [ObservableProperty]
    private string? _displayName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSqlLogin), nameof(IsEntra), nameof(CanSave), nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private AuthenticationKind _authentication = AuthenticationKind.Windows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string? _userName;

    /// <summary>Kept in step with the PasswordBox in code-behind; WPF does not bind passwords.</summary>
    [ObservableProperty]
    private string? _password;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _database = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction))]
    private EnvironmentTag _environment = EnvironmentTag.Dev;

    [ObservableProperty]
    private bool _encrypt = true;

    [ObservableProperty]
    private bool _trustServerCertificate;

    [ObservableProperty]
    private bool _rememberPassword = true;

    [ObservableProperty]
    private bool _isLoadingDatabases;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTesting))]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private ConnectionTestState _testState;

    [ObservableProperty]
    private string _testHeadline = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<string> _testDetails = [];

    public bool IsSqlLogin => Authentication == AuthenticationKind.SqlLogin;

    public bool IsEntra => Authentication == AuthenticationKind.EntraInteractive;

    public bool IsProduction => Environment == EnvironmentTag.Prod;

    public bool IsTesting => TestState == ConnectionTestState.Testing;

    /// <summary>Why the connection cannot be saved yet, or null.</summary>
    public string? Problem =>
        string.IsNullOrWhiteSpace(Server) ? "Enter a server."
        : IsSqlLogin && string.IsNullOrWhiteSpace(UserName) ? "Enter a login."
        : string.IsNullOrWhiteSpace(Database) ? "Choose a database."
        : null;

    public bool CanSave => Problem is null;

    /// <summary>Opens the dialog on <paramref name="selectId"/>, or on a new connection when it is null or no longer saved.</summary>
    public void Initialize(Guid? selectId, string? password, bool useOnSave)
    {
        SaveLabel = useOnSave ? "Save & use" : "Save";
        var item = Connections.FirstOrDefault(c => c.Id == selectId);
        if (item is null)
        {
            NewConnection();
        }
        else
        {
            Selected = item;
            if (password is not null && IsSqlLogin)
            {
                Password = password;
            }
        }
    }

    /// <summary>Stops a test or database list that is still running; called when the window closes.</summary>
    public void Close() => _closing.Cancel();

    partial void OnFilterChanged(string? value) => ConnectionsView.Refresh();

    partial void OnSelectedChanged(SavedConnectionItem? value)
    {
        if (value is not null)
        {
            Load(value.Profile);
        }
    }

    partial void OnServerChanged(string value) => ConnectionChanged();

    partial void OnAuthenticationChanged(AuthenticationKind value) => ConnectionChanged();

    partial void OnUserNameChanged(string? value) => ConnectionChanged();

    partial void OnPasswordChanged(string? value) => ConnectionChanged();

    partial void OnEncryptChanged(bool value) => ConnectionChanged();

    partial void OnTrustServerCertificateChanged(bool value) => ConnectionChanged();

    partial void OnDatabaseChanged(string value)
    {
        // The server is still reachable; only the database-level details are stale.
        if (!_loading && TestState is ConnectionTestState.Succeeded or ConnectionTestState.Failed && _testedFor != TestKey())
        {
            ClearTest();
        }
    }

    [RelayCommand]
    private void NewConnection()
    {
        Selected = null;
        // A new connection starts from the Settings page's connection defaults.
        var defaults = _settings.Connections;
        Load(new ConnectionProfile
        {
            Server = string.Empty,
            Database = string.Empty,
            Id = Guid.Empty,
            Encrypt = defaults.Encrypt,
            TrustServerCertificate = defaults.TrustServerCertificate,
            ConnectTimeoutSeconds = Math.Max(1, defaults.ConnectTimeoutSeconds),
        });
    }

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        if (string.IsNullOrWhiteSpace(Server))
        {
            ShowTest(ConnectionTestState.Failed, "Enter a server first.", []);
            return;
        }

        ShowTest(ConnectionTestState.Testing, "Connecting…", []);
        var key = TestKey();
        var connectionString = BuildProfile(Guid.Empty).BuildConnectionString(Password);
        ConnectionTestResult result;
        try
        {
            result = await ConnectionTester.TestAsync(connectionString, _closing.Token);
        }
        catch (OperationCanceledException)
        {
            return; // The dialog was closed.
        }

        if (_closing.IsCancellationRequested || key != TestKey())
        {
            return; // Closed, or the fields changed while connecting.
        }

        _lastTest = result;
        _testedFor = key;
        if (!result.Success)
        {
            ShowTest(ConnectionTestState.Failed, "Could not connect", [result.Error ?? "Unknown error."]);
            return;
        }

        if (result.IsUnsupportedVersion)
        {
            ShowTest(ConnectionTestState.Failed, "Not supported", [$"SQL Server {result.ServerVersion} is older than 2016, which DeltaBridge needs."]);
            return;
        }

        ShowTest(ConnectionTestState.Succeeded, "Connected",
        [
            result.ProductName ?? string.Empty,
            string.Create(CultureInfo.CurrentCulture, $"Compatibility level {result.CompatibilityLevel}"),
            string.Create(CultureInfo.CurrentCulture, $"Round-trip {result.RoundTrip.TotalMilliseconds:0} ms"),
        ]);
        await LoadDatabasesAsync();
    }

    private bool CanTest() => !IsTesting;

    /// <summary>Fills the database list; runs after a successful test and when the list is opened.</summary>
    [RelayCommand]
    private async Task LoadDatabasesAsync()
    {
        var key = ServerKey();
        if (string.IsNullOrWhiteSpace(Server) || IsLoadingDatabases || _databasesFor == key)
        {
            return;
        }

        IsLoadingDatabases = true;
        try
        {
            var names = await ConnectionTester.ListDatabasesAsync(BuildProfile(Guid.Empty, database: string.Empty).BuildConnectionString(Password), _closing.Token);
            if (key != ServerKey())
            {
                return;
            }

            var typed = Database;
            Databases.Clear();
            foreach (var name in names)
            {
                Databases.Add(name);
            }

            Database = typed; // Clearing the list must not clear what was typed.
            _databasesFor = key;
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException or OperationCanceledException)
        {
            // The list is a convenience: the database can still be typed in.
        }
        finally
        {
            IsLoadingDatabases = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        if (!CanSave)
        {
            return;
        }

        var id = Selected?.Id ?? Guid.NewGuid();
        var profile = BuildProfile(id);
        _store.Save(profile);
        _passwords.Set(id, IsSqlLogin ? Password : null, RememberPassword);
        if (_lastTest is { } test && _testedFor == TestKey())
        {
            _store.SetStatus(id, test.Success && !test.IsUnsupportedVersion ? ConnectionStatus.Ok : ConnectionStatus.Failed, test.ProductFamily);
        }

        _projects.UpdateConnection(profile);
        Result = new ConnectionChoice(profile, IsSqlLogin ? Password : null, _store.Find(id)?.Product);
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete()
    {
        if (Selected is not { } item)
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Delete the connection \"{item.Name}\" ({item.Server})?\n\nIts saved password is deleted too. Projects that use it keep a copy of its settings.",
            "Delete connection", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        _store.Delete(item.Id);
        Reload();
        NewConnection();
    }

    private bool CanDelete() => Selected is not null;

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);

    private void Reload()
    {
        Connections.Clear();
        foreach (var saved in _store.All)
        {
            Connections.Add(new SavedConnectionItem(saved));
        }

        OnPropertyChanged(nameof(HasConnections));
    }

    private void Load(ConnectionProfile profile)
    {
        _loading = true;
        try
        {
            Server = profile.Server;
            DisplayName = profile.DisplayName;
            Authentication = profile.Authentication;
            UserName = profile.UserName;
            Database = profile.Database;
            Environment = profile.Environment;
            Encrypt = profile.Encrypt;
            TrustServerCertificate = profile.TrustServerCertificate;
            Password = profile.Id == Guid.Empty ? null : _passwords.Get(profile.Id);
            RememberPassword = profile.Id == Guid.Empty ? _settings.Connections.RememberPassword : !IsSqlLogin || _passwords.IsRemembered(profile.Id) || Password is null;
            Databases.Clear();
            if (!string.IsNullOrEmpty(profile.Database))
            {
                Databases.Add(profile.Database);
            }

            _databasesFor = null;
            ClearTest();
        }
        finally
        {
            _loading = false;
        }

        PasswordReloaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when a different connection is loaded, so the view refills its PasswordBox.</summary>
    public event EventHandler? PasswordReloaded;

    private void ConnectionChanged()
    {
        if (_loading)
        {
            return;
        }

        ClearTest();
        if (_databasesFor is not null && _databasesFor != ServerKey())
        {
            _databasesFor = null;
        }
    }

    private void ClearTest()
    {
        _lastTest = null;
        _testedFor = null;
        ShowTest(ConnectionTestState.None, string.Empty, []);
    }

    private void ShowTest(ConnectionTestState state, string headline, IReadOnlyList<string> details)
    {
        TestState = state;
        TestHeadline = headline;
        TestDetails = details;
    }

    private ConnectionProfile BuildProfile(Guid id, string? database = null) => new()
    {
        Id = id,
        Server = Server.Trim(),
        Database = (database ?? Database).Trim(),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
        Authentication = Authentication,
        UserName = Authentication == AuthenticationKind.Windows || string.IsNullOrWhiteSpace(UserName) ? null : UserName.Trim(),
        Environment = Environment,
        Encrypt = Encrypt,
        TrustServerCertificate = TrustServerCertificate,
        ConnectTimeoutSeconds = Selected?.Profile.ConnectTimeoutSeconds ?? Math.Max(1, _settings.Connections.ConnectTimeoutSeconds),
    };

    /// <summary>Identifies where and how the server is reached; the database list depends only on this.</summary>
    private string ServerKey() => string.Join('\u001f', Server.Trim(), Authentication, UserName?.Trim(), Password, Encrypt, TrustServerCertificate);

    private string TestKey() => ServerKey() + '\u001f' + Database.Trim();
}
