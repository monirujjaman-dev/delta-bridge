using System.Windows;
using System.Windows.Controls;
using DeltaBridge.App.ViewModels;

namespace DeltaBridge.App;

public partial class MainWindow : Window
{
    public MainWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnSettingsSelected(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: not null } list && DataContext is ShellViewModel shell)
        {
            shell.SelectedNav = null;
            shell.Current = shell.SettingsItem.Page;
            list.SelectedItem = null;
        }
    }
}
