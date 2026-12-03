using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DeltaBridge.App.ViewModels;

/// <summary>An entry in the left navigation rail.</summary>
public sealed record NavItem(string Label, Geometry Icon, object Page);

/// <summary>Owns the navigation rail and the page shown next to it.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public ShellViewModel(HomeViewModel home, SchemaCompareViewModel schemaCompare, SyncScriptViewModel syncScript)
    {
        var schemaItem = new NavItem("Schema", Icon("Icon.Schema"), schemaCompare);
        NavItems =
        [
            new NavItem("Home", Icon("Icon.Home"), home),
            schemaItem,
            new NavItem("Data", Icon("Icon.Data"), new PlaceholderViewModel("Data compare", "Row-level compare matched by primary key, with chunked checksums. Planned for milestone 5.")),
            new NavItem("Transfer", Icon("Icon.Transfer"), new PlaceholderViewModel("Data transfer", "Parallel bulk copy between servers with live progress. Planned for milestone 4.")),
            new NavItem("History", Icon("Icon.History"), new PlaceholderViewModel("History", "Saved comparison projects and past deployments.")),
        ];
        SettingsItem = new NavItem("Settings", Icon("Icon.Settings"), new PlaceholderViewModel("Settings", "Comparison defaults, themes and keyboard shortcuts."));

        home.CompareRequested += async (_, request) =>
        {
            SelectedNav = schemaItem;
            await schemaCompare.RunAsync(request);
        };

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

        _selectedNav = NavItems[0];
        _current = home;
    }

    public IReadOnlyList<NavItem> NavItems { get; }

    public NavItem SettingsItem { get; }

    [ObservableProperty]
    private NavItem? _selectedNav;

    [ObservableProperty]
    private object _current;

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is not null)
        {
            Current = value.Page;
        }
    }

    private static Geometry Icon(string key) => (Geometry)System.Windows.Application.Current.Resources[key];
}

/// <summary>Stand-in page for features that are not built yet.</summary>
public sealed record PlaceholderViewModel(string Title, string Description);
