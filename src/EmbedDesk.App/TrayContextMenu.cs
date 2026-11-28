using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using WpfBrush = System.Windows.Media.SolidColorBrush;
using Forms = System.Windows.Forms;
using DrawingColor = System.Drawing.Color;

namespace EmbedDesk.App;

internal enum TrayMenuAction
{
    ShowWindow, ConnectionCenter, DebugAssistant, NewLocalShell, CopyDeviceId, McpServer,
    Downloads, LanFiles, Settings, Logs, Exit
}

internal readonly record struct TrayMenuState(bool IsOnline, int PeerCount, int ApprovalCount, string DeviceId,
    bool McpEnabled, bool McpRunning, bool McpBusy);

// Retain the native tray menu's dismissal, keyboard navigation and screen-edge
// placement, while drawing with the same palette and icons as the WPF windows.
internal sealed class TrayContextMenu : Forms.ContextMenuStrip
{
    private readonly Dictionary<TrayMenuAction, Forms.ToolStripMenuItem> _actions = [];
    private readonly List<Image> _images = [];
    private readonly Font _menuFont = new("Microsoft YaHei UI", 9.75f);
    private readonly Font _titleFont = new("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
    private readonly Forms.ToolStripLabel _status;
    private readonly TrayPalette _palette = TrayPalette.FromApplication();

    internal TrayContextMenu(Icon icon, Action<TrayMenuAction> invoke)
    {
        Font = _menuFont;
        Renderer = new TrayRenderer(_palette);
        BackColor = _palette.Background;
        ForeColor = _palette.Text;
        Padding = new Forms.Padding(6);
        MinimumSize = new Size(254, 0);
        ImageScalingSize = new Size(18, 18);
        ShowCheckMargin = false;
        ShowImageMargin = true;
        ShowItemToolTips = false;
        AutoClose = true;
        var logo = icon.ToBitmap();
        _images.Add(logo);
        Items.Add(new Forms.ToolStripLabel("EmbedDesk", logo)
        {
            Font = _titleFont, AutoSize = false, Size = new Size(236, 30),
            TextAlign = ContentAlignment.MiddleLeft, ImageAlign = ContentAlignment.MiddleLeft,
            Padding = new Forms.Padding(8, 0, 0, 0), ImageScaling = Forms.ToolStripItemImageScaling.SizeToFit
        });
        _status = new Forms.ToolStripLabel
        {
            AutoSize = false, Size = new Size(236, 25), ForeColor = _palette.Muted,
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Forms.Padding(9, 0, 0, 3)
        };
        Items.Add(_status);
        Items.Add(new Forms.ToolStripSeparator());
        Add(TrayMenuAction.ShowWindow, "显示主窗口", "\uE737");
        Add(TrayMenuAction.ConnectionCenter, "连接中心", "\uE774");
        Add(TrayMenuAction.DebugAssistant, "调试助手", "\uE958");
        Add(TrayMenuAction.NewLocalShell, "新建本地 Shell", "\uE756");
        Add(TrayMenuAction.CopyDeviceId, "复制设备 ID", "\uE8C8");
        Add(TrayMenuAction.McpServer, "启用 MCP 服务", "\uE71B");
        Items.Add(new Forms.ToolStripSeparator());
        Add(TrayMenuAction.Downloads, "下载管理器", "\uE896");
        Add(TrayMenuAction.LanFiles, "局域网文件", "\uE8B7");
        Items.Add(new Forms.ToolStripSeparator());
        Add(TrayMenuAction.Settings, "设置", "\uE713");
        Add(TrayMenuAction.Logs, "运行日志", "\uE9D9");
        Items.Add(new Forms.ToolStripSeparator());
        Add(TrayMenuAction.Exit, "退出 EmbedDesk", "\uE7E8");

        void Add(TrayMenuAction action, string text, string glyph)
        {
            var image = DrawGlyph(glyph, action == TrayMenuAction.Exit ? _palette.Danger : _palette.Muted);
            _images.Add(image);
            var item = new Forms.ToolStripMenuItem(text, image, (_, _) => invoke(action))
            {
                Name = action.ToString(), Padding = new Forms.Padding(5, 5, 10, 5),
                AccessibleName = text
            };
            _actions.Add(action, item);
            Items.Add(item);
        }
    }

    internal Forms.ToolStripMenuItem ActionItem(TrayMenuAction action) => _actions[action];

    internal void UpdateState(TrayMenuState state)
    {
        var online = state.IsOnline ? "已上线" : "未上线";
        _status.Text = $"{online} · {state.PeerCount} 个设备连接";
        _status.ForeColor = state.IsOnline ? _palette.Accent : _palette.Muted;
        _actions[TrayMenuAction.ConnectionCenter].Text = state.ApprovalCount > 0
            ? $"连接中心（{state.ApprovalCount} 项待授权）" : "连接中心";
        _actions[TrayMenuAction.CopyDeviceId].Enabled = !string.IsNullOrWhiteSpace(state.DeviceId);
        var mcp = _actions[TrayMenuAction.McpServer];
        mcp.Text = state.McpBusy ? "正在切换 MCP…" : state.McpRunning ? "停止 MCP 服务" : state.McpEnabled ? "启动 MCP 服务" : "启用 MCP 服务";
        mcp.AccessibleName = mcp.Text;
        mcp.Enabled = !state.McpBusy;
        mcp.Checked = state.McpRunning;
        Invalidate();
    }

    private static Bitmap DrawGlyph(string glyph, DrawingColor color)
    {
        var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        using var font = new Font("Segoe MDL2 Assets", 25, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        graphics.DrawString(glyph, font, brush, new RectangleF(0, 0, 32, 32), format);
        return bitmap;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        foreach (var image in _images) image.Dispose();
        _images.Clear();
        _menuFont.Dispose();
        _titleFont.Dispose();
    }

    private sealed record TrayPalette(DrawingColor Background, DrawingColor Text, DrawingColor Muted,
        DrawingColor Line, DrawingColor Selected, DrawingColor Accent, DrawingColor Danger)
    {
        internal static TrayPalette FromApplication()
        {
            static DrawingColor Read(string key)
            {
                var color = ((WpfBrush)System.Windows.Application.Current.FindResource(key)).Color;
                return DrawingColor.FromArgb(color.A, color.R, color.G, color.B);
            }
            return new(Read("SurfaceBrush"), Read("TextBrush"), Read("MutedBrush"),
                Read("LineBrush"), Read("SelectedBrush"), Read("AccentBrush"), DrawingColor.FromArgb(255, 133, 133));
        }
    }

    private sealed class TrayRenderer(TrayPalette palette) : Forms.ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(palette.Background);
        }

        protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e) { }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(palette.Line);
            using var path = Rounded(new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1), 6);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, path);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            using var brush = new SolidBrush(palette.Selected);
            using var path = Rounded(new Rectangle(2, 0, e.Item.Width - 4, e.Item.Height), 4);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(brush, path);
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item is Forms.ToolStripLabel ? e.Item.ForeColor
                : !e.Item.Enabled ? DrawingColor.FromArgb(104, 115, 124)
                : e.Item.Selected ? palette.Accent : palette.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(palette.Line);
            var y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        private static GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            var size = radius * 2;
            path.AddArc(bounds.Left, bounds.Top, size, size, 180, 90);
            path.AddArc(bounds.Right - size, bounds.Top, size, size, 270, 90);
            path.AddArc(bounds.Right - size, bounds.Bottom - size, size, size, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - size, size, size, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
