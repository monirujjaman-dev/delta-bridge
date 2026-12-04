using System.Windows;
using DeltaBridge.App.ViewModels;
using DeltaBridge.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace DeltaBridge.App.Services;

/// <summary>Opens the connection manager as a dialog over the main window.</summary>
public sealed class ConnectionDialog(IServiceProvider services)
{
    /// <param name="selectId">The connection to show first; null opens a new one.</param>
    /// <param name="password">The password in use for it this session, if any.</param>
    /// <param name="useOnSave">True when picking a source or target: the button reads "Save &amp; use".</param>
    /// <returns>The saved connection, or null if the dialog was cancelled.</returns>
    public ConnectionChoice? Show(Guid? selectId, string? password, bool useOnSave)
    {
        var viewModel = services.GetRequiredService<ConnectionManagerViewModel>();
        viewModel.Initialize(selectId, password, useOnSave);
        var window = new ConnectionManagerWindow(viewModel) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true ? viewModel.Result : null;
    }
}
