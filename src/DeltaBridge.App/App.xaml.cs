using System.Windows;
using System.Windows.Threading;
using DeltaBridge.App.Services;
using DeltaBridge.App.ViewModels;
using DeltaBridge.Core.Catalog;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Sync;
using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Projects;
using DeltaBridge.Core.Transfer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DeltaBridge.App;

public partial class App : Application
{
    private readonly IHost _host;

    public App()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ICatalogReader, SqlCatalogReader>();
        builder.Services.AddSingleton<CompareService>();
        builder.Services.AddSingleton<ICredentialStore, DpapiCredentialStore>();
        builder.Services.AddSingleton<ConnectionPasswords>();
        builder.Services.AddSingleton(sp => new ConnectionStore(AppPaths.Root, sp.GetRequiredService<ICredentialStore>()));
        builder.Services.AddSingleton(_ => new ProjectStore(AppPaths.Root));
        builder.Services.AddSingleton(_ => AppSettings.Load());
        builder.Services.AddSingleton<ConnectionDialog>();
        builder.Services.AddTransient<ConnectionManagerViewModel>();
        builder.Services.AddSingleton<HomeViewModel>();
        builder.Services.AddSingleton<ProjectsViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<SchemaCompareViewModel>();
        builder.Services.AddSingleton<PreflightChecker>();
        builder.Services.AddSingleton<SyncDeployer>();
        builder.Services.AddSingleton<SyncScriptViewModel>();
        builder.Services.AddSingleton<DataTransferService>();
        builder.Services.AddSingleton<DataCompareService>();
        builder.Services.AddSingleton<DataSyncService>();
        builder.Services.AddSingleton<DataCompareViewModel>();
        builder.Services.AddSingleton<TransferViewModel>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<MainWindow>();
        _host = builder.Build();

        DispatcherUnhandledException += OnUnhandledException;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        await _host.StartAsync();
        _host.Services.GetRequiredService<MainWindow>().Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        await _host.StopAsync(TimeSpan.FromSeconds(5));
        _host.Dispose();
        base.OnExit(e);
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "DeltaBridge – unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
