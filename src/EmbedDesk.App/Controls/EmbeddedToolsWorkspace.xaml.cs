using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.ViewModels;

namespace EmbedDesk.App.Controls;

public partial class EmbeddedToolsWorkspace : UserControl
{
    public EmbeddedToolsWorkspace() => InitializeComponent();

    private void OpenTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tool }) return;
        var owner = Window.GetWindow(this);
        var mainWindowHost = owner as MainWindow;
        var viewModel = DataContext as MainWindowViewModel;
        if (tool == "SerialRouter")
        {
            var existing = mainWindowHost?.FindAuxiliaryWindow<SerialRouterWindow>()
                ?? owner?.OwnedWindows.OfType<SerialRouterWindow>().FirstOrDefault()
                ?? Application.Current?.Windows.OfType<SerialRouterWindow>().FirstOrDefault();
            if (existing is not null)
            {
                if (mainWindowHost is not null) mainWindowHost.RestoreAuxiliaryWindow(existing);
                else existing.RestoreFromBackground();
                return;
            }
        }
        Window? window = tool switch
        {
            "Firmware" => new FirmwareToolWindow(viewModel?.SerialPortService ?? throw new InvalidOperationException("串口服务不可用。"), viewModel),
            "EspConnect" => new EspConnectToolWindow(viewModel?.SerialPortService ?? throw new InvalidOperationException("串口服务不可用。"), viewModel),
            "Image" => new ImageWriterWindow(),
            "Checksum" => new ByteToolWindow(checksum: true),
            "Codec" => new ByteToolWindow(),
            "Camera" => new CameraDebugWindow(viewModel?.SerialPortService ?? throw new InvalidOperationException("串口服务不可用。")),
            "Pid" => new PidDebugWindow(viewModel?.SerialPortService ?? throw new InvalidOperationException("串口服务不可用。")),
            "BinaryEditor" => new BinaryEditorWindow(),
            "C51" => new StcIspToolWindow(viewModel?.SerialPortService ?? throw new InvalidOperationException("串口服务不可用。"), viewModel),
            "Ch347" => new Ch347ToolWindow(),
            "Logs" => new TrafficRecordingWindow((DataContext as MainWindowViewModel) ?? throw new InvalidOperationException("会话服务不可用。")),
            "SerialRouter" => new SerialRouterWindow(
                viewModel?.SerialRouter ?? throw new InvalidOperationException("串口路由服务不可用。"),
                ownsEngine: false,
                openBridgeMonitor: routeId => mainWindowHost?.ShowBridgeMonitor(routeId)),
            _ => null
        };
        if (window is null) return;
        if (owner is MainWindow mainWindow) mainWindow.ShowAuxiliaryWindow(window);
        else { window.Owner = owner; window.Show(); }
    }
}
