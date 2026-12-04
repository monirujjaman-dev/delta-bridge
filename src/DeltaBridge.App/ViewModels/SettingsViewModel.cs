using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

public enum SettingsPage
{
    Schema,
    Data,
    Transfer,
    Safety,
    Connections,
    Storage,
    Shortcuts,
    About,
}

public sealed record SettingsNavItem(SettingsPage Page, string Label);

public sealed record ShortcutItem(string What, string Where, string Key);

/// <summary>
/// The Settings page: defaults for new comparisons, syncs, transfers and connections, the safety check
/// before changing a database, and the data DeltaBridge keeps. Every change is saved straight away.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    public const string ReleasesUrl = "https://github.com/monirujjaman-dev/delta-bridge/releases";
    public const string IssuesUrl = "https://github.com/monirujjaman-dev/delta-bridge/issues";

    private static readonly int[] ParallelChoices = [1, 2, 4, 8];

    // Which section each editable property belongs to.
    private static readonly Dictionary<string, SettingsSection> Sections = new()
    {
        [nameof(Tables)] = SettingsSection.Schema,
        [nameof(Views)] = SettingsSection.Schema,
        [nameof(Procedures)] = SettingsSection.Schema,
        [nameof(Functions)] = SettingsSection.Schema,
        [nameof(Triggers)] = SettingsSection.Schema,
        [nameof(IgnoreWhitespace)] = SettingsSection.Schema,
        [nameof(IgnoreComments)] = SettingsSection.Schema,
        [nameof(IgnoreColumnOrder)] = SettingsSection.Schema,
        [nameof(CaseSensitiveIdentifiers)] = SettingsSection.Schema,
        [nameof(DataMode)] = SettingsSection.Data,
        [nameof(ChunkSize)] = SettingsSection.Data,
        [nameof(DataParallel)] = SettingsSection.Data,
        [nameof(IgnoredColumns)] = SettingsSection.Data,
        [nameof(Insert)] = SettingsSection.Data,
        [nameof(Update)] = SettingsSection.Data,
        [nameof(Delete)] = SettingsSection.Data,
        [nameof(ReplaceExisting)] = SettingsSection.Transfer,
        [nameof(TransferParallel)] = SettingsSection.Transfer,
        [nameof(BatchSize)] = SettingsSection.Transfer,
        [nameof(KeepIdentity)] = SettingsSection.Transfer,
        [nameof(Confirm)] = SettingsSection.Safety,
        [nameof(Encrypt)] = SettingsSection.Connections,
        [nameof(TrustServerCertificate)] = SettingsSection.Connections,
        [nameof(RememberPassword)] = SettingsSection.Connections,
        [nameof(ConnectTimeoutSeconds)] = SettingsSection.Connections,
    };

    private readonly AppSettings _settings;
    private readonly ConnectionStore _connections;
    private readonly ProjectStore _projects;
    private readonly ConnectionPasswords _passwords;
    private readonly HomeViewModel _home;
    private bool _loading;

    public SettingsViewModel(AppSettings settings, ConnectionStore connections, ProjectStore projects, ConnectionPasswords passwords, HomeViewModel home)
    {
        _settings = settings;
        _connections = connections;
        _projects = projects;
        _passwords = passwords;
        _home = home;

        NavItems =
        [
            new(SettingsPage.Schema, "Schema compare"),
            new(SettingsPage.Data, "Data compare"),
            new(SettingsPage.Transfer, "Data transfer"),
            new(SettingsPage.Safety, "Safety"),
            new(SettingsPage.Connections, "Connections"),
            new(SettingsPage.Storage, "Data & privacy"),
            new(SettingsPage.Shortcuts, "Keyboard shortcuts"),
            new(SettingsPage.About, "About"),
        ];
        _selectedNav = NavItems[0];

        Load(SettingsSection.Schema);
        Load(SettingsSection.Data);
        Load(SettingsSection.Transfer);
        Load(SettingsSection.Safety);
        Load(SettingsSection.Connections);
    }

    public IReadOnlyList<SettingsNavItem> NavItems { get; }

    public IReadOnlyList<int> Parallels => ParallelChoices;

    public IReadOnlyList<ShortcutItem> Shortcuts { get; } =
    [
        new("Run comparison", "Home, Schema, Data", "F5"),
        new("Load tables", "Transfer", "F5"),
        new("Generate sync script", "Schema", "Ctrl Enter"),
        new("Save sync script", "Sync script", "Ctrl S"),
        new("Back to the comparison", "Sync script", "Esc"),
        new("Test connection", "Connection manager", "Ctrl T"),
        new("New connection", "Connection manager", "Ctrl N"),
        new("Save & use", "Connection manager", "Ctrl Enter"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Page))]
    private SettingsNavItem _selectedNav;

    public SettingsPage Page => SelectedNav.Page;

    // ===== Schema compare =====
    [ObservableProperty]
    private bool _tables;

    [ObservableProperty]
    private bool _views;

    [ObservableProperty]
    private bool _procedures;

    [ObservableProperty]
    private bool _functions;

    [ObservableProperty]
    private bool _triggers;

    [ObservableProperty]
    private bool _ignoreWhitespace;

    [ObservableProperty]
    private bool _ignoreComments;

    [ObservableProperty]
    private bool _ignoreColumnOrder;

    [ObservableProperty]
    private bool _caseSensitiveIdentifiers;

    public bool NoTypes => !(Tables || Views || Procedures || Functions || Triggers);

    // ===== Data compare =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeDescription))]
    private DataCompareMode _dataMode;

    [ObservableProperty]
    private int _chunkSize;

    [ObservableProperty]
    private int _dataParallel;

    [ObservableProperty]
    private string _ignoredColumns = string.Empty;

    [ObservableProperty]
    private bool _insert;

    [ObservableProperty]
    private bool _update;

    [ObservableProperty]
    private bool _delete;

    public string ModeDescription => DataMode == DataCompareMode.Exact
        ? "Hashes and compares every row. Slower, but lists every difference straight away."
        : "Checksums chunks of rows first, then reads only the chunks that differ.";

    // ===== Data transfer =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppendExisting), nameof(ExistingRowsDescription))]
    private bool _replaceExisting;

    [ObservableProperty]
    private int _transferParallel;

    [ObservableProperty]
    private int _batchSize;

    [ObservableProperty]
    private bool _keepIdentity;

    /// <summary>The other radio button of <see cref="ReplaceExisting"/>.</summary>
    public bool AppendExisting
    {
        get => !ReplaceExisting;
        set => ReplaceExisting = !value;
    }

    public string ExistingRowsDescription => ReplaceExisting
        ? "The target table is emptied first, then loaded."
        : "New rows are added to those already there.";

    // ===== Safety =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmDescription))]
    private ConfirmScope _confirm;

    public string ConfirmDescription => Confirm switch
    {
        ConfirmScope.TestAndProd => "TEST and PROD databases need their name typed out before a deploy, sync or transfer.",
        ConfirmScope.Every => "Every target needs its name typed out before a deploy, sync or transfer, DEV included.",
        _ => "Deploying a sync script, syncing data or transferring into a PROD database needs its name typed out.",
    };

    // ===== Connections =====
    [ObservableProperty]
    private bool _encrypt;

    [ObservableProperty]
    private bool _trustServerCertificate;

    [ObservableProperty]
    private bool _rememberPassword;

    [ObservableProperty]
    private int _connectTimeoutSeconds;

    // ===== Data & privacy =====
    public string DataFolder => AppPaths.Root;

    [ObservableProperty]
    private string _storageSummary = string.Empty;

    // ===== About =====
    public string VersionText { get; } = $"Version {AppVersion()} · .NET {Environment.Version.Major} · Windows x64";

    /// <summary>Called when the page is shown: counts can change on other pages.</summary>
    public void Refresh()
    {
        var connections = _connections.All;
        var remembered = connections.Count(c => _passwords.IsRemembered(c.Profile.Id));
        StorageSummary = $"{Count(connections.Count, "saved connection")} · {Count(_projects.All.Count, "project")} · {Count(remembered, "remembered password")}";
        ForgetPasswordsCommand.NotifyCanExecuteChanged();
        ClearHistoryCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ResetSection()
    {
        var section = Page switch
        {
            SettingsPage.Schema => SettingsSection.Schema,
            SettingsPage.Data => SettingsSection.Data,
            SettingsPage.Transfer => SettingsSection.Transfer,
            SettingsPage.Safety => SettingsSection.Safety,
            SettingsPage.Connections => SettingsSection.Connections,
            _ => (SettingsSection?)null,
        };
        if (section is not { } reset)
        {
            return;
        }

        switch (reset)
        {
            case SettingsSection.Schema: _settings.Schema = new(); break;
            case SettingsSection.Data: _settings.Data = new(); break;
            case SettingsSection.Transfer: _settings.Transfer = new(); break;
            case SettingsSection.Safety: _settings.Confirm = ConfirmScope.Prod; break;
            case SettingsSection.Connections: _settings.Connections = new(); break;
        }

        _settings.SaveChanged(reset);
        Load(reset);
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        Directory.CreateDirectory(AppPaths.Root);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Root}\"") { UseShellExecute = true });
    }

    private bool CanForgetPasswords() => _connections.All.Any(c => _passwords.IsRemembered(c.Profile.Id));

    [RelayCommand(CanExecute = nameof(CanForgetPasswords))]
    private void ForgetPasswords()
    {
        var answer = MessageBox.Show(
            "Delete every remembered password? Saved connections are kept; you are asked for their passwords again when you use them.",
            "Forget passwords", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        _passwords.ForgetAll(_connections.All.Select(c => c.Profile.Id));
        _home.ForgetPasswords();
        Refresh();
    }

    private bool CanClearHistory() => _projects.All.Count > 0;

    [RelayCommand(CanExecute = nameof(CanClearHistory))]
    private void ClearHistory()
    {
        var count = _projects.All.Count;
        var answer = MessageBox.Show(
            $"Delete {Count(count, "saved project")}? Saved connections are kept. This cannot be undone.",
            "Clear project history", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        _projects.Clear();
        Refresh();
    }

    [RelayCommand]
    private static void OpenLink(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Tables) or nameof(Views) or nameof(Procedures) or nameof(Functions) or nameof(Triggers))
        {
            OnPropertyChanged(nameof(NoTypes));
        }

        if (e.PropertyName == nameof(SelectedNav) && Page == SettingsPage.Storage)
        {
            Refresh();
        }

        if (!_loading && e.PropertyName is { } name && Sections.TryGetValue(name, out var section))
        {
            Write(section);
        }
    }

    /// <summary>Copies one section from the page into the settings, saves, and shows the values that were kept.</summary>
    private void Write(SettingsSection section)
    {
        switch (section)
        {
            case SettingsSection.Schema:
                var types = ObjectTypeFilter.None;
                if (Tables) types |= ObjectTypeFilter.Tables;
                if (Views) types |= ObjectTypeFilter.Views;
                if (Procedures) types |= ObjectTypeFilter.StoredProcedures;
                if (Functions) types |= ObjectTypeFilter.Functions;
                if (Triggers) types |= ObjectTypeFilter.Triggers;
                _settings.Schema = new SchemaDefaults
                {
                    Types = types,
                    IgnoreWhitespace = IgnoreWhitespace,
                    IgnoreComments = IgnoreComments,
                    IgnoreColumnOrder = IgnoreColumnOrder,
                    CaseSensitiveIdentifiers = CaseSensitiveIdentifiers,
                };
                break;
            case SettingsSection.Data:
                _settings.Data = new DataDefaults
                {
                    Mode = DataMode,
                    ChunkSize = Math.Clamp(ChunkSize, 100, 1_000_000),
                    MaxParallelTables = ParallelChoices.Contains(DataParallel) ? DataParallel : 4,
                    IgnoredColumns = IgnoredColumns.Trim(),
                    Insert = Insert,
                    Update = Update,
                    Delete = Delete,
                };
                break;
            case SettingsSection.Transfer:
                _settings.Transfer = new TransferDefaults
                {
                    ReplaceExisting = ReplaceExisting,
                    MaxParallelTables = ParallelChoices.Contains(TransferParallel) ? TransferParallel : 4,
                    BatchSize = Math.Clamp(BatchSize, 100, 1_000_000),
                    KeepIdentity = KeepIdentity,
                };
                break;
            case SettingsSection.Safety:
                _settings.Confirm = Confirm;
                break;
            case SettingsSection.Connections:
                _settings.Connections = new ConnectionDefaults
                {
                    Encrypt = Encrypt,
                    TrustServerCertificate = TrustServerCertificate,
                    RememberPassword = RememberPassword,
                    ConnectTimeoutSeconds = Math.Clamp(ConnectTimeoutSeconds, 1, 300),
                };
                break;
        }

        _settings.SaveChanged(section);
        Load(section);
    }

    /// <summary>Shows one section's saved values.</summary>
    private void Load(SettingsSection section)
    {
        _loading = true;
        try
        {
            switch (section)
            {
                case SettingsSection.Schema:
                    var schema = _settings.Schema;
                    Tables = schema.Types.HasFlag(ObjectTypeFilter.Tables);
                    Views = schema.Types.HasFlag(ObjectTypeFilter.Views);
                    Procedures = schema.Types.HasFlag(ObjectTypeFilter.StoredProcedures);
                    Functions = schema.Types.HasFlag(ObjectTypeFilter.Functions);
                    Triggers = schema.Types.HasFlag(ObjectTypeFilter.Triggers);
                    IgnoreWhitespace = schema.IgnoreWhitespace;
                    IgnoreComments = schema.IgnoreComments;
                    IgnoreColumnOrder = schema.IgnoreColumnOrder;
                    CaseSensitiveIdentifiers = schema.CaseSensitiveIdentifiers;
                    break;
                case SettingsSection.Data:
                    var data = _settings.Data;
                    DataMode = data.Mode;
                    ChunkSize = data.ChunkSize;
                    DataParallel = data.MaxParallelTables;
                    IgnoredColumns = data.IgnoredColumns;
                    Insert = data.Insert;
                    Update = data.Update;
                    Delete = data.Delete;
                    break;
                case SettingsSection.Transfer:
                    var transfer = _settings.Transfer;
                    ReplaceExisting = transfer.ReplaceExisting;
                    TransferParallel = transfer.MaxParallelTables;
                    BatchSize = transfer.BatchSize;
                    KeepIdentity = transfer.KeepIdentity;
                    break;
                case SettingsSection.Safety:
                    Confirm = _settings.Confirm;
                    break;
                case SettingsSection.Connections:
                    var connections = _settings.Connections;
                    Encrypt = connections.Encrypt;
                    TrustServerCertificate = connections.TrustServerCertificate;
                    RememberPassword = connections.RememberPassword;
                    ConnectTimeoutSeconds = connections.ConnectTimeoutSeconds;
                    break;
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

    private static string AppVersion()
    {
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }
}
