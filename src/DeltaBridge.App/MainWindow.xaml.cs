using System.Windows;
using DeltaBridge.App.ViewModels;

namespace DeltaBridge.App;

public partial class MainWindow : Window
{
    public MainWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
