using System.IO;
using System.Windows;

namespace EmbedDesk.App;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        try
        {
            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
        catch (Exception exception)
        {
            ReportFailure(exception);
            return 1;
        }
    }

    internal static string LogFailure(Exception exception)
    {
        var detail = exception.Message;
        try
        {
            var directory = AppDataPaths.RootDirectory;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "startup-error.log");
            File.AppendAllText(path, $"{DateTimeOffset.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}");
            detail += $"{Environment.NewLine}{Environment.NewLine}日志: {path}";
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
        {
        }
        return detail;
    }

    internal static void ReportFailure(Exception exception)
    {
        var detail = LogFailure(exception);
        if (App.IsShuttingDown || Application.Current?.Dispatcher is { HasShutdownStarted: true } or { HasShutdownFinished: true })
            return;
        MessageBox.Show(detail, "EmbedDesk 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
