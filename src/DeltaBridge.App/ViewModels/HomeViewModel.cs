using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.App.Services;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

/// <summary>What the schema compare page needs to start a comparison.</summary>
public sealed record CompareRequest(ConnectionProfile Source, string? SourcePassword, ConnectionProfile Target, string? TargetPassword);

/// <summary>Raised by Home to start a schema compare, a data compare or a transfer.</summary>
public sealed record RunRequest(ProjectKind Kind, CompareRequest Connections);

/// <summary>One of the three things Home can start.</summary>
public sealed record ModeOption(ProjectKind Kind, string Title, string Description);

/// <summary>
/// The Home page: pick a source and a target from the saved connections, choose what to do, and go.
/// Runs can be kept as projects, listed under Recent projects and on the Projects page.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private const int RecentCount = 5;

    private readonly ConnectionStore _connections;
    private readonly ProjectStore _projects;
    private readonly ConnectionPasswords _passwords;
    private readonly ConnectionDialog _dialog;
    private readonly AppSettings _settings;

    public HomeViewModel(ConnectionStore connections, ProjectStore projects, ConnectionPasswords passwords, ConnectionDialog dialog, AppSettings settings)
    {
        _connections = connections;
        _projects = projects;
        _passwords = passwords;
        _dialog = dialog;
        _settings = settings;

        _mode = settings.LastKind;
        _saveAsProject = settings.SaveAsProject;
        Restore(Source, settings.LastSourceId);
        Restore(Target, settings.LastTargetId);
        RefreshConnections();
        RefreshProjects();

        Source.PropertyChanged += OnSlotChanged;
        Target.PropertyChanged += OnSlotChanged;
        connections.Changed += (_, _) => RefreshConnections();
        projects.Changed += (_, _) => RefreshProjects();
    }

    public ConnectionInputViewModel Source { get; } = new("SOURCE");

    public ConnectionInputViewModel Target { get; } = new("TARGET");

    public IReadOnlyList<ModeOption> Modes { get; } =
    [
        new(ProjectKind.SchemaCompare, "Schema compare", "Tables, columns, keys, indexes, views, procedures, functions, triggers"),
        new(ProjectKind.DataCompare, "Data compare", "Row-level differences matched by primary key"),
        new(ProjectKind.DataTransfer, "Data transfer", "Bulk-copy tables between servers in parallel"),
    ];

    public ObservableCollection<SavedConnectionItem> SavedConnections { get; } = [];

    public ObservableCollection<ProjectItem> RecentProjects { get; } = [];

    public bool HasSavedConnections => SavedConnections.Count > 0;

    public bool HasRecentProjects => RecentProjects.Count > 0;

    /// <summary>The saved project the source, target and mode belong to; its runs are recorded.</summary>
    public Guid? ActiveProjectId { get; private set; }

    /// <summary>Raised to start a run; the shell navigates to the page and runs it.</summary>
    public event EventHandler<RunRequest>? RunRequested;

    /// <summary>Raised by "View all" under Recent projects.</summary>
    public event EventHandler? AllProjectsRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GoLabel), nameof(SuggestedName))]
    private ProjectKind _mode;

    [ObservableProperty]
    private bool _saveAsProject;

    [ObservableProperty]
    private string? _projectName;

    public string GoLabel => Mode switch
    {
        ProjectKind.SchemaCompare => "Compare schemas",
        ProjectKind.DataCompare => "Compare data",
        _ => "Start transfer",
    };

    /// <summary>Shown in the empty project name box, and used when nothing is typed.</summary>
    public string SuggestedName => Source.Profile is { } s && Target.Profile is { } t ? ComparisonProject.SuggestName(s, t, Mode) : "Project name";

    [RelayCommand]
    private void EditSource() => Edit(Source);

    [RelayCommand]
    private void EditTarget() => Edit(Target);

    [RelayCommand]
    private void AddConnection() => _dialog.Show(null, null, useOnSave: false);

    [RelayCommand]
    private void EditConnection(SavedConnectionItem? item)
    {
        if (item is not null)
        {
            _dialog.Show(item.Id, null, useOnSave: false);
        }
    }

    [RelayCommand]
    private void UseAsSource(SavedConnectionItem? item) => Use(Source, item);

    [RelayCommand]
    private void UseAsTarget(SavedConnectionItem? item) => Use(Target, item);

    [RelayCommand]
    private void Swap()
    {
        var copy = new ConnectionInputViewModel(string.Empty);
        copy.CopyFrom(Source);
        Source.CopyFrom(Target);
        Target.CopyFrom(copy);
    }

    [RelayCommand(CanExecute = nameof(CanGo))]
    private void Go()
    {
        if (!EnsurePassword(Source) || !EnsurePassword(Target))
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (SaveAsProject)
        {
            var name = string.IsNullOrWhiteSpace(ProjectName) ? SuggestedName : ProjectName.Trim();
            var project = ActiveProjectId is { } id && _projects.Find(id) is { } existing
                ? existing with { Name = name, Source = Source.ToProfile(), Target = Target.ToProfile() }
                : new ComparisonProject { Name = name, Kind = Mode, Source = Source.ToProfile(), Target = Target.ToProfile(), CreatedAt = now };
            _projects.Save(project);
            ActiveProjectId = project.Id;
            ProjectName = name;
        }
        else
        {
            ActiveProjectId = null;
        }

        _connections.MarkUsed(Source.ToProfile().Id, now);
        _connections.MarkUsed(Target.ToProfile().Id, now);
        _settings.LastSourceId = Source.ToProfile().Id;
        _settings.LastTargetId = Target.ToProfile().Id;
        _settings.LastKind = Mode;
        _settings.SaveAsProject = SaveAsProject;
        _settings.Save();

        RunRequested?.Invoke(this, new RunRequest(Mode, new CompareRequest(Source.ToProfile(), Source.Password, Target.ToProfile(), Target.Password)));
    }

    private bool CanGo() => Source.IsComplete && Target.IsComplete;

    [RelayCommand]
    private void OpenProject(ProjectItem? item)
    {
        if (item is not null)
        {
            Open(item.Project);
        }
    }

    [RelayCommand]
    private void ViewAllProjects() => AllProjectsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Loads a project's connections and mode, then runs it.</summary>
    public void Open(ComparisonProject project)
    {
        // A saved connection with the same id is fresher than the copy in the project.
        UseProfile(Source, _connections.Find(project.Source.Id)?.Profile ?? project.Source);
        UseProfile(Target, _connections.Find(project.Target.Id)?.Profile ?? project.Target);
        Mode = project.Kind;
        SaveAsProject = true;
        ProjectName = project.Name;
        ActiveProjectId = project.Id;
        Go();
    }

    /// <summary>Records how a run of the active project ended; <paramref name="kind"/> is the page that ran it.</summary>
    public void RecordRun(ProjectKind kind, ProjectRun run)
    {
        if (ActiveProjectId is { } id && _projects.Find(id) is { } project && project.Kind == kind
            && project.Source.Id == Source.Profile?.Id && project.Target.Id == Target.Profile?.Id)
        {
            _projects.RecordRun(id, run);
        }
    }

    private void Edit(ConnectionInputViewModel slot)
    {
        if (_dialog.Show(slot.Profile?.Id, slot.Password, useOnSave: true) is { } choice)
        {
            slot.Use(choice.Profile, choice.Password, choice.Product);
        }
    }

    private void Use(ConnectionInputViewModel slot, SavedConnectionItem? item)
    {
        if (item is not null)
        {
            UseProfile(slot, item.Profile);
        }
    }

    private void UseProfile(ConnectionInputViewModel slot, ConnectionProfile profile) =>
        slot.Use(profile, _passwords.Get(profile.Id), _connections.Find(profile.Id)?.Product);

    private void Restore(ConnectionInputViewModel slot, Guid? id)
    {
        if (id is { } value && _connections.Find(value) is { } saved)
        {
            slot.Use(saved.Profile, _passwords.Get(value), saved.Product);
        }
    }

    /// <summary>After Settings forgets every password: the next run asks for them again.</summary>
    public void ForgetPasswords()
    {
        Source.Password = null;
        Target.Password = null;
    }

    /// <summary>A SQL login without a password this session opens the connection manager to ask for it.</summary>
    private bool EnsurePassword(ConnectionInputViewModel slot)
    {
        if (slot.Profile is not { Authentication: AuthenticationKind.SqlLogin } profile || !string.IsNullOrEmpty(slot.Password))
        {
            return true;
        }

        slot.Password = _passwords.Get(profile.Id);
        if (!string.IsNullOrEmpty(slot.Password))
        {
            return true;
        }

        Edit(slot);
        return !string.IsNullOrEmpty(slot.Password);
    }

    private void RefreshConnections()
    {
        SavedConnections.Clear();
        foreach (var saved in _connections.All)
        {
            SavedConnections.Add(new SavedConnectionItem(saved));

            // Keep the cards in step when their connection is edited.
            foreach (var slot in new[] { Source, Target })
            {
                if (slot.Profile?.Id == saved.Id && (slot.Profile != saved.Profile || slot.Product != saved.Product))
                {
                    slot.Use(saved.Profile, slot.Password ?? _passwords.Get(saved.Id), saved.Product);
                }
            }
        }

        OnPropertyChanged(nameof(HasSavedConnections));
    }

    private void RefreshProjects()
    {
        var now = DateTimeOffset.Now;
        RecentProjects.Clear();
        foreach (var project in _projects.All.Take(RecentCount))
        {
            RecentProjects.Add(new ProjectItem(project, now));
        }

        OnPropertyChanged(nameof(HasRecentProjects));
    }

    /// <summary>Refreshes "12 min ago" and similar when the page is shown again.</summary>
    public void Refresh() => RefreshProjects();

    partial void OnModeChanged(ProjectKind value) => LeaveProjectIfChanged();

    private void OnSlotChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionInputViewModel.Profile))
        {
            return;
        }

        GoCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SuggestedName));
        LeaveProjectIfChanged();
    }

    /// <summary>Picking another connection or mode starts a new project rather than changing the open one.</summary>
    private void LeaveProjectIfChanged()
    {
        if (ActiveProjectId is { } id && _projects.Find(id) is { } project
            && project.Kind == Mode && project.Source.Id == Source.Profile?.Id && project.Target.Id == Target.Profile?.Id)
        {
            return;
        }

        if (ActiveProjectId is not null)
        {
            ActiveProjectId = null;
            ProjectName = null;
        }
    }
}
