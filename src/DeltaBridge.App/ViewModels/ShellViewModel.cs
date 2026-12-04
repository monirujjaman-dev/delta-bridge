using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.ViewModels;

/// <summary>An entry in the left navigation rail.</summary>
public sealed record NavItem(string Label, Geometry Icon, object Page);

/// <summary>Owns the navigation rail and the page shown next to it.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public ShellViewModel(
        HomeViewModel home,
        SchemaCompareViewModel schemaCompare,
        SyncScriptViewModel syncScript,
        DataCompareViewModel dataCompare,
        TransferViewModel transfer,
        ProjectsViewModel projects,
        SettingsViewModel settings)
    {
        var homeItem = new NavItem("Home", Icon("Icon.Home"), home);
        var schemaItem = new NavItem("Schema", Icon("Icon.Schema"), schemaCompare);
        var dataItem = new NavItem("Data", Icon("Icon.Data"), dataCompare);
        var transferItem = new NavItem("Transfer", Icon("Icon.Transfer"), transfer);
        var projectsItem = new NavItem("History", Icon("Icon.History"), projects);
        NavItems = [homeItem, schemaItem, dataItem, transferItem, projectsItem];
        SettingsItem = new NavItem("Settings", Icon("Icon.Settings"), settings);
        FooterItems = [SettingsItem];

        home.RunRequested += async (_, request) =>
        {
            switch (request.Kind)
            {
                case ProjectKind.SchemaCompare:
                    SelectedNav = schemaItem;
                    await schemaCompare.RunAsync(request.Connections);
                    break;
                case ProjectKind.DataCompare:
                    SelectedNav = dataItem;
                    await dataCompare.RunAsync(null);
                    break;
                default:
                    SelectedNav = transferItem;
                    await transfer.LoadTablesCommand.ExecuteAsync(null);
                    break;
            }
        };
        home.AllProjectsRequested += (_, _) => SelectedNav = projectsItem;

        // Saved projects remember how their last run went.
        schemaCompare.RunFinished += (_, run) => home.RecordRun(ProjectKind.SchemaCompare, run);
        dataCompare.RunFinished += (_, run) => home.RecordRun(ProjectKind.DataCompare, run);
        transfer.RunFinished += (_, run) => home.RecordRun(ProjectKind.DataTransfer, run);

        // The script page belongs to the Schema item: it opens from the compare page and goes back to it.
        schemaCompare.ScriptRequested += async (_, request) =>
        {
            Current = syncScript;
            await syncScript.LoadAsync(request);
        };

        syncScript.BackRequested += async (_, compareAgain) =>
        {
            Current = schemaCompare;
            if (compareAgain)
            {
                await schemaCompare.RecompareCommand.ExecuteAsync(null);
            }
        };

        // After a transfer, compare the copied tables.
        transfer.VerifyRequested += async (_, tables) =>
        {
            SelectedNav = dataItem;
            await dataCompare.RunAsync(tables);
        };

        _selectedNav = NavItems[0];
        _current = home;
    }

    public IReadOnlyList<NavItem> NavItems { get; }

    public NavItem SettingsItem { get; }

    /// <summary>Items at the bottom of the rail; one of these or a <see cref="NavItems"/> entry is selected.</summary>
    public IReadOnlyList<NavItem> FooterItems { get; }

    [ObservableProperty]
    private NavItem? _selectedFooter;

    [ObservableProperty]
    private NavItem? _selectedNav;

    [ObservableProperty]
    private object _current;

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is null)
        {
            return;
        }

        SelectedFooter = null;
        Current = value.Page;
        Refresh(value.Page);
    }

    partial void OnSelectedFooterChanged(NavItem? value)
    {
        if (value is null)
        {
            return;
        }

        SelectedNav = null;
        Current = value.Page;
        Refresh(value.Page);
    }

    private static void Refresh(object page)
    {
        switch (page)
        {
            case HomeViewModel home:
                home.Refresh();
                break;
            case ProjectsViewModel projects:
                projects.Refresh();
                break;
            case SettingsViewModel settings:
                settings.Refresh();
                break;
        }
    }

    private static Geometry Icon(string key) => (Geometry)System.Windows.Application.Current.Resources[key];
}
