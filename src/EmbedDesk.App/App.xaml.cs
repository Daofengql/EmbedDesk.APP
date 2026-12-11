using System.Windows;
using EmbedDesk.App.Services;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EmbedDesk.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    internal static bool IsShuttingDown { get; private set; }
    internal static void BeginShutdown() => IsShuttingDown = true;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private static void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        if (!IsShuttingDown && !e.Dispatcher.HasShutdownStarted && !e.Dispatcher.HasShutdownFinished) return;
        if (e.Exception is OperationCanceledException or ObjectDisposedException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Program.LogFailure(e.Exception);
            e.Handled = true;
        }
    }

    public static ServiceProvider CreateServices(LocalShellStartupOptions? startup = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(startup ?? new LocalShellStartupOptions([]));
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddEmbedDeskInfrastructure();
        services.AddSingleton<IBluetoothService, WindowsBluetoothService>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<McpServerCoordinator>();
        services.AddSingleton<MainWindow>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            LocalShellStartupOptions startup;
            string? argumentError = null;
            try { startup = new LocalShellStartupOptions(e.Args); }
            catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                startup = new LocalShellStartupOptions([]);
                argumentError = ex.Message;
            }
            _services = CreateServices(startup);
            MainWindow = _services.GetRequiredService<MainWindow>();
            if (startup.Directories.Count > 0) ((MainWindow)MainWindow).ShowLocalShellWorkspace();
            MainWindow.Show();
            if (argumentError is not null)
                MessageBox.Show(MainWindow, argumentError, "打开本地 Shell", MessageBoxButton.OK, MessageBoxImage.Information);
            await _services.GetRequiredService<MainWindowViewModel>().InitializeAsync();
            await _services.GetRequiredService<McpServerCoordinator>().StartFromSettingsAsync();
        }
        catch (Exception exception)
        {
            Program.ReportFailure(exception);
            await StopAsync();
            Shutdown(1);
        }
    }

    public async Task StopAsync()
    {
        BeginShutdown();
        var services = _services;
        _services = null;
        if (services is not null) await services.DisposeAsync();
    }
}
