using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using DeltaBridge.App.ViewModels;

namespace DeltaBridge.App.Views;

public partial class ConnectionManagerWindow : Window
{
    private readonly ConnectionManagerViewModel _viewModel;

    public ConnectionManagerWindow(ConnectionManagerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        viewModel.CloseRequested += (_, saved) => DialogResult = saved;
        viewModel.PasswordReloaded += (_, _) => PasswordBox.Password = viewModel.Password ?? string.Empty;
        PasswordBox.Password = viewModel.Password ?? string.Empty;
        Loaded += (_, _) => (string.IsNullOrEmpty(viewModel.Server) ? ServerBox : (IInputElement)ConnectionList).Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.Close();
        base.OnClosing(e);
    }

    // WPF cannot bind PasswordBox.Password, so it is copied into the view model here.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Password != PasswordBox.Password)
        {
            _viewModel.Password = PasswordBox.Password;
        }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnDatabasesOpened(object sender, EventArgs e) => _viewModel.LoadDatabasesCommand.Execute(null);

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && _viewModel.DeleteCommand.CanExecute(null))
        {
            _viewModel.DeleteCommand.Execute(null);
            e.Handled = true;
        }
    }
}
