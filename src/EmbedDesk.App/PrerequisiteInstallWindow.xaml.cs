using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using EmbedDesk.Infrastructure.Diagnostics;
using Microsoft.Win32;

namespace EmbedDesk.App;

public partial class PrerequisiteInstallWindow : Window
{
    private readonly PrerequisiteInstallerService _service;
    private readonly PrerequisiteKind _kind;
    private readonly bool _autoStart;
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _completed;
    private Uri? _manualUrl;

    public PrerequisiteInstallResult? InstallResult { get; private set; }

    internal PrerequisiteInstallWindow(PrerequisiteInstallerService service, PrerequisiteKind kind, bool startImmediately = false)
    {
        InitializeComponent();
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _kind = kind;
        _autoStart = startImmediately;
        _manualUrl = PrerequisiteInstallerService.GetManualUrl(kind);

        ConfigureCopy();
        Loaded += async (_, _) =>
        {
            if (_autoStart && !_running && !_completed)
                await StartInstallAsync();
        };
        Closing += (_, e) =>
        {
            if (_running)
            {
                _cts?.Cancel();
                e.Cancel = true;
            }
        };
    }

    public static PrerequisiteInstallResult? ShowAndInstall(
        Window? owner,
        PrerequisiteInstallerService service,
        PrerequisiteKind kind,
        bool startImmediately = false)
    {
        var dialog = new PrerequisiteInstallWindow(service, kind, startImmediately);
        if (owner is not null && owner.IsLoaded)
            dialog.Owner = owner;
        dialog.ShowDialog();
        return dialog.InstallResult;
    }

    private void ConfigureCopy()
    {
        var name = PrerequisiteInstallerService.DisplayName(_kind);
        var hasMirror = _service.HasConfiguredMirror;
        Title = $"安装 {name}";
        TitleText.Text = $"自动下载并安装 {name}";

        SourceText.Text = _kind switch
        {
            PrerequisiteKind.UsbIpWin2Driver => hasMirror
                ? "来源：预设镜像优先 · 自动回退 GitHub (vadimgrn/usbip-win2 · 微软数字签名校验)"
                : "官方来源：GitHub (vadimgrn/usbip-win2 · BSD-2-Clause · 微软数字签名校验)",
            PrerequisiteKind.WebView2Runtime => hasMirror
                ? "来源：预设镜像优先 · 自动回退 Microsoft Edge WebView2 官方源（微软数字签名校验）"
                : "官方来源：Microsoft Edge WebView2 官方下载源（微软数字签名校验）",
            PrerequisiteKind.DotNetDesktop8 => hasMirror
                ? "来源：预设镜像优先 · 自动回退 Microsoft .NET 8 官方源（微软数字签名校验）"
                : "官方来源：Microsoft .NET 8 Desktop Runtime (x64)（微软数字签名校验）",
            _ => "官方安装包自动下载与数字签名校验"
        };

        var fileHint = PrerequisiteInstallerService.ExpectedInstallerFileHint(_kind);
        SelectLocalButton.ToolTip = $"若当前网络无法下载，可选择本地已准备好的官方安装包（{fileHint}）";

        if (_kind == PrerequisiteKind.UsbIpWin2Driver)
        {
            NoticeBanner.Visibility = Visibility.Visible;
            NoticeText.Text = "提示：首次安装或更新 usbip-win2 (usbip2_filter) 驱动时，Windows 会短暂重启本地 USB 集线器（约 1–2 秒），期间物理 USB 键鼠或烧录器会重连一次；程序将在后台完成安装并自动激活。";
        }
        else if (_kind == PrerequisiteKind.WebView2Runtime)
        {
            NoticeBanner.Visibility = Visibility.Visible;
            NoticeText.Text = "说明：内嵌终端（xTerm）、拓扑交互画布与路由地图依赖 Microsoft Edge WebView2 Runtime。安装过程无需重启软件，完成后将自动重载视图。";
        }

        StageText.Text = _autoStart
            ? "准备自动下载并安装…"
            : "点击「开始下载并安装」将自动获取官方签名安装包并完成配置。";
    }

    private async void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_completed)
        {
            DialogResult = InstallResult?.Succeeded == true;
            Close();
            return;
        }

        if (!_running)
            await StartInstallAsync();
    }

    private void CancelOrClose_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            CancelOrCloseButton.IsEnabled = false;
            StageText.Text = "正在取消…";
            _cts?.Cancel();
            return;
        }

        DialogResult = InstallResult?.Succeeded == true;
        Close();
    }

    private void ManualLink_Click(object sender, RoutedEventArgs e)
    {
        var url = _manualUrl?.ToString() ?? PrerequisiteInstallerService.GetManualUrl(_kind).ToString();
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorDetailsBox.Text = $"无法打开浏览器：{ex.Message}\n请手动访问：{url}";
        }
    }

    private async void SelectLocal_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        var hint = PrerequisiteInstallerService.ExpectedInstallerFileHint(_kind);
        var dialog = new OpenFileDialog
        {
            Title = $"选择 {PrerequisiteInstallerService.DisplayName(_kind)} 官方安装包（{hint}）",
            Filter = "官方安装程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunOperationAsync((progress, ct) => _service.InstallFromLocalFileAsync(_kind, dialog.FileName, progress, ct));
    }

    private Task StartInstallAsync() =>
        RunOperationAsync((progress, ct) => _service.InstallAsync(_kind, progress, ct));

    private async Task RunOperationAsync(Func<IProgress<PrerequisiteProgress>, CancellationToken, Task<PrerequisiteInstallResult>> operation)
    {
        if (_running) return;
        _running = true;
        _completed = false;
        InstallResult = null;

        ErrorBanner.Visibility = Visibility.Collapsed;
        ErrorDetailsBox.Text = string.Empty;
        ManualLinkButton.Visibility = Visibility.Collapsed;
        SelectLocalButton.IsEnabled = false;
        PrimaryActionButton.IsEnabled = false;
        PrimaryActionButton.Content = "安装中…";
        CancelOrCloseButton.IsEnabled = true;
        CancelOrCloseButton.Content = "取消安装";
        InstallProgressBar.IsIndeterminate = true;
        InstallProgressBar.Value = 0;
        InstallProgressBar.Foreground = (Brush)FindResource("AccentBrush");

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var progress = new Progress<PrerequisiteProgress>(UpdateProgress);

        PrerequisiteInstallResult result;
        try
        {
            result = await operation(progress, _cts.Token);
        }
        catch (Exception ex)
        {
            result = new PrerequisiteInstallResult(false, false, null, $"安装出现异常：{ex.Message}", ex.ToString(), _manualUrl);
        }

        _running = false;
        InstallResult = result;
        _manualUrl = result.ManualDownloadUrl ?? _manualUrl;
        InstallProgressBar.IsIndeterminate = false;

        if (result.Succeeded && !result.NeedsRestart)
        {
            _completed = true;
            InstallProgressBar.Value = 100;
            StageText.Text = result.Message;
            DialogResult = true;
            Close();
            return;
        }

        if (result.Succeeded && result.NeedsRestart)
        {
            _completed = true;
            InstallProgressBar.Value = 100;
            StageText.Text = result.Message;
            if (!string.IsNullOrWhiteSpace(result.ErrorDetail))
            {
                ErrorBanner.Visibility = Visibility.Visible;
                ErrorDetailsBox.Text = result.ErrorDetail;
            }
            PrimaryActionButton.Content = "知道了";
            PrimaryActionButton.IsEnabled = true;
            CancelOrCloseButton.Content = "关闭";
            CancelOrCloseButton.IsEnabled = true;
            return;
        }

        // Failed or cancelled
        InstallProgressBar.Value = 0;
        InstallProgressBar.Foreground = new SolidColorBrush(Color.FromRgb(0xDF, 0x6B, 0x6B));
        StageText.Text = $"{result.Message} 可点击「选择本地安装包…」导入已准备好的 {PrerequisiteInstallerService.ExpectedInstallerFileHint(_kind)}。";
        if (!string.IsNullOrWhiteSpace(result.ErrorDetail) && !string.Equals(result.ErrorDetail, result.Message, StringComparison.Ordinal))
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorDetailsBox.Text = result.ErrorDetail;
        }
        ManualLinkButton.Visibility = Visibility.Visible;
        SelectLocalButton.IsEnabled = true;
        PrimaryActionButton.Content = "重试下载";
        PrimaryActionButton.IsEnabled = true;
        CancelOrCloseButton.Content = "关闭";
        CancelOrCloseButton.IsEnabled = true;
    }

    private void UpdateProgress(PrerequisiteProgress p)
    {
        StageText.Text = p.Message;
        switch (p.Stage)
        {
            case PrerequisiteInstallStage.Downloading when p.Percent.HasValue:
                InstallProgressBar.IsIndeterminate = false;
                InstallProgressBar.Value = p.Percent.Value;
                break;
            case PrerequisiteInstallStage.Verifying:
                InstallProgressBar.IsIndeterminate = false;
                InstallProgressBar.Value = 100;
                break;
            default:
                InstallProgressBar.IsIndeterminate = true;
                break;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        base.OnClosed(e);
    }
}
