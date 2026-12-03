using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using DeltaBridge.App.ViewModels;

namespace DeltaBridge.App.Views;

public partial class ConnectionEditor
{
    private static readonly Brush ProdBorder = new SolidColorBrush(Color.FromRgb(0x6E, 0x1F, 0x23));
    private static readonly Brush NormalBorder = new SolidColorBrush(Color.FromRgb(0x24, 0x30, 0x3D));

    public ConnectionEditor()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private ConnectionInputViewModel? ViewModel => DataContext as ConnectionInputViewModel;

    // WPF cannot bind PasswordBox.Password, so it is copied into the view model here.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.Password = PasswordBox.Password;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ConnectionInputViewModel old)
        {
            old.PropertyChanged -= OnViewModelChanged;
        }

        if (e.NewValue is ConnectionInputViewModel vm)
        {
            vm.PropertyChanged += OnViewModelChanged;
            UpdateFrame(vm);
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ConnectionInputViewModel vm)
        {
            return;
        }

        if (e.PropertyName == nameof(ConnectionInputViewModel.IsProduction))
        {
            UpdateFrame(vm);
        }

        // Keep the PasswordBox in step after Swap copies a password across.
        if (e.PropertyName == nameof(ConnectionInputViewModel.Password) && PasswordBox.Password != (vm.Password ?? string.Empty))
        {
            PasswordBox.Password = vm.Password ?? string.Empty;
        }
    }

    /// <summary>Production connections get a red frame everywhere they appear.</summary>
    private void UpdateFrame(ConnectionInputViewModel vm) => Frame.BorderBrush = vm.IsProduction ? ProdBorder : NormalBorder;
}
