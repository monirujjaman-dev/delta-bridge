using System.Windows.Controls;
using System.Windows.Input;
using DeltaBridge.App.ViewModels;

namespace DeltaBridge.App.Views;

public partial class ProjectsView
{
    public ProjectsView() => InitializeComponent();

    private ProjectsViewModel? ViewModel => DataContext as ProjectsViewModel;

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ProjectItem item })
        {
            ViewModel?.OpenCommand.Execute(item);
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: ProjectItem item } || ViewModel is not { } vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.OpenCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            vm.DeleteCommand.Execute(item);
            e.Handled = true;
        }
    }
}
