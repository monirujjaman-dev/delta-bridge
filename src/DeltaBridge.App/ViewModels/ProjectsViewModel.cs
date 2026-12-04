using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

/// <summary>Every saved project, most recently used first: open one to run it again, or delete it.</summary>
public sealed partial class ProjectsViewModel : ObservableObject
{
    private readonly ProjectStore _projects;
    private readonly HomeViewModel _home;

    public ProjectsViewModel(ProjectStore projects, HomeViewModel home)
    {
        _projects = projects;
        _home = home;
        View = CollectionViewSource.GetDefaultView(Projects);
        View.Filter = o => o is ProjectItem item && item.Matches(Filter);
        projects.Changed += (_, _) => Refresh();
        Refresh();
    }

    public ObservableCollection<ProjectItem> Projects { get; } = [];

    public ICollectionView View { get; }

    public bool HasProjects => Projects.Count > 0;

    [ObservableProperty]
    private string? _filter;

    partial void OnFilterChanged(string? value) => View.Refresh();

    [RelayCommand]
    private void Open(ProjectItem? item)
    {
        if (item is not null)
        {
            _home.Open(item.Project);
        }
    }

    [RelayCommand]
    private void Delete(ProjectItem? item)
    {
        if (item is null)
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Delete the project \"{item.Name}\"?\n\nIts saved connections are kept.",
            "Delete project", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK)
        {
            _projects.Delete(item.Id);
        }
    }

    /// <summary>Reloads the list; also refreshes "12 min ago" when the page is shown again.</summary>
    public void Refresh()
    {
        var now = DateTimeOffset.Now;
        Projects.Clear();
        foreach (var project in _projects.All)
        {
            Projects.Add(new ProjectItem(project, now));
        }

        OnPropertyChanged(nameof(HasProjects));
    }
}
