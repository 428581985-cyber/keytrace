using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace KeyTrace.Ui;

/// <summary>
/// 托盘图标控制器（纯 NotifyIcon + 深色现代圆角菜单，消息循环交给 WPF Application）。
/// 使用内嵌多分辨率 .ico 图标区分状态：翠绿图标 = 录制中，灰阶图标 = 已暂停；左键单击/双击直接打开主窗口。
/// </summary>
internal sealed class TrayApplication : IDisposable
{
    internal const string OpenWebPracticeMenuText = "打开练习页面";
    internal const string OpenSettingsMenuText = "设置";
    internal const string CheckUpdateMenuText = "检查更新与日志";

    private const string AppName = "KeyTrace";

    private static readonly Color MenuBg = Color.FromArgb(0x1D, 0x20, 0x24);
    private static readonly Color MenuBorder = Color.FromArgb(0x34, 0x3A, 0x40);
    private static readonly Color MenuHoverBg = Color.FromArgb(0x2B, 0x30, 0x38);
    private static readonly Color MenuSeparator = Color.FromArgb(0x2E, 0x33, 0x3B);
    private static readonly Color TextPrimary = Color.FromArgb(0xE8, 0xEC, 0xEF);
    private static readonly Color TextDim = Color.FromArgb(0x94, 0x9E, 0xA8);
    private static readonly Color AccentGreen = Color.FromArgb(0x4A, 0xDE, 0x80);
    private static readonly Color AccentMuted = Color.FromArgb(0x6B, 0x72, 0x80);
    private static readonly Color AccentDanger = Color.FromArgb(0xF8, 0x71, 0x71);

    private readonly NotifyIcon _tray;
    private readonly Icon _recordingIcon;
    private readonly Icon _pausedIcon;
    private readonly Font _menuFont;
    private readonly Font _menuBoldFont;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _miniHudItem;
    private readonly ToolStripMenuItem _togglePauseItem;
    private bool _paused;
    private long _eventCount;
    private bool _disposed;

    public TrayApplication(bool miniHudChecked, bool showWebPractice = false)
    {
        _recordingIcon = AppIcons.LoadTrayIcon(paused: false);
        _pausedIcon = AppIcons.LoadTrayIcon(paused: true);
        _menuFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
        _menuBoldFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);

        _statusItem = new ToolStripMenuItem($"{AppName} · 录制中")
        {
            Enabled = false,
            Tag = "status-recording",
        };

        ToolStripMenuItem openMainItem = new("打开主窗口", null, (_, _) => OpenWindowRequested?.Invoke())
        {
            Font = _menuBoldFont,
        };

        _miniHudItem = new ToolStripMenuItem("显示状态条", null, (_, _) => ToggleMiniHudRequested?.Invoke())
        {
            Checked = miniHudChecked,
        };

        _togglePauseItem = new ToolStripMenuItem("暂停录制", null, (_, _) => TogglePauseRequested?.Invoke());

        ContextMenuStrip menu = BuildContextMenu(
            _statusItem,
            openMainItem,
            _miniHudItem,
            _togglePauseItem,
            showWebPractice,
            onOpenWebPractice: () => OpenWebPracticeRequested?.Invoke(),
            onOpenSettings: () => OpenSettingsRequested?.Invoke(),
            onCheckUpdate: () => CheckUpdateRequested?.Invoke(),
            onExit: () => ExitRequested?.Invoke(),
            font: _menuFont);

        _tray = new NotifyIcon
        {
            Icon = _recordingIcon,
            Text = $"{AppName} · 录制中",
            Visible = true,
            ContextMenuStrip = menu,
        };

        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OpenWindowRequested?.Invoke();
            }
        };
        _tray.DoubleClick += (_, _) => OpenWindowRequested?.Invoke();
    }

    internal static ContextMenuStrip BuildContextMenu(
        ToolStripMenuItem statusItem,
        ToolStripMenuItem openMainItem,
        ToolStripMenuItem miniHudItem,
        ToolStripMenuItem togglePauseItem,
        bool showWebPractice,
        Action onOpenWebPractice,
        Action onExit,
        Action? onCheckUpdate = null,
        Action? onOpenSettings = null,
        Font? font = null)
    {
        ContextMenuStrip menu = new()
        {
            ShowImageMargin = false,
            ShowCheckMargin = false,
            AutoSize = true,
            BackColor = MenuBg,
            ForeColor = TextPrimary,
            Padding = new Padding(5, 5, 5, 5),
            Renderer = new DarkTrayMenuRenderer(),
        };
        if (font is not null)
        {
            menu.Font = font;
        }

        menu.HandleCreated += (_, _) => TryApplyRoundedCorners(menu.Handle);
        menu.Opening += (_, _) => TryApplyRoundedCorners(menu.Handle);

        StyleItem(statusItem, isHeader: true);
        StyleItem(openMainItem);
        StyleItem(miniHudItem);
        StyleItem(togglePauseItem);

        menu.Items.Add(statusItem);
        menu.Items.Add(CreateSeparator());
        if (showWebPractice)
        {
            ToolStripMenuItem practiceItem = new(OpenWebPracticeMenuText, null, (_, _) => onOpenWebPractice());
            StyleItem(practiceItem);
            menu.Items.Add(practiceItem);
        }

        menu.Items.Add(openMainItem);
        menu.Items.Add(miniHudItem);
        menu.Items.Add(togglePauseItem);

        if (onOpenSettings is not null)
        {
            ToolStripMenuItem settingsItem = new(OpenSettingsMenuText, null, (_, _) => onOpenSettings());
            StyleItem(settingsItem);
            menu.Items.Add(settingsItem);
        }

        ToolStripMenuItem updateItem = new(CheckUpdateMenuText, null, (_, _) => onCheckUpdate?.Invoke());
        StyleItem(updateItem);
        menu.Items.Add(updateItem);

        menu.Items.Add(CreateSeparator());

        ToolStripMenuItem exitItem = new("退出", null, (_, _) => onExit())
        {
            Tag = "danger",
        };
        StyleItem(exitItem);
        menu.Items.Add(exitItem);

        return menu;
    }

    private static void StyleItem(ToolStripMenuItem item, bool isHeader = false)
    {
        item.BackColor = MenuBg;
        item.ForeColor = isHeader ? TextDim : TextPrimary;
        item.Padding = isHeader ? new Padding(10, 5, 14, 5) : new Padding(10, 6, 18, 6);
        item.Margin = new Padding(0, 1, 0, 1);
    }

    private static ToolStripSeparator CreateSeparator() => new()
    {
        Margin = new Padding(6, 4, 6, 4),
    };

    public event Action? OpenWindowRequested;
    public event Action? ToggleMiniHudRequested;
    public event Action? TogglePauseRequested;
    public event Action? OpenWebPracticeRequested;
    public event Action? OpenSettingsRequested;
    public event Action? CheckUpdateRequested;
    public event Action? ExitRequested;

    public void SetPaused(bool paused)
    {
        _paused = paused;
        _tray.Icon = paused ? _pausedIcon : _recordingIcon;
        _togglePauseItem.Text = paused ? "继续录制" : "暂停录制";
        _statusItem.Tag = paused ? "status-paused" : "status-recording";
        UpdateStatusText();
    }

    public void SetMiniHudVisible(bool visible)
    {
        _miniHudItem.Checked = visible;
    }

    public void SetEventCount(long count)
    {
        if (count == _eventCount)
        {
            return;
        }

        _eventCount = count;
        UpdateStatusText();
    }

    public void Notify(string message) => _tray.ShowBalloonTip(2000, AppName, message, ToolTipIcon.Info);

    public void Shutdown()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tray.Visible = false;
        _tray.Dispose();
        _recordingIcon.Dispose();
        _pausedIcon.Dispose();
        _menuFont.Dispose();
        _menuBoldFont.Dispose();
    }

    public void Dispose() => Shutdown();

    private void UpdateStatusText()
    {
        string state = _paused ? "已暂停" : "录制中";
        _statusItem.Text = $"{AppName} · {state}";
        string tip = _eventCount > 0
            ? $"{AppName} · {state} · {_eventCount:N0} 键"
            : $"{AppName} · {state}";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private static void TryApplyRoundedCorners(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            const int DwmwaWindowCornerPreference = 33;
            int preference = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
            // Windows 10 或不支持 DWM 圆角时静默降级
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private sealed class DarkTrayMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkTrayMenuRenderer()
            : base(new DarkTrayColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using SolidBrush brush = new(MenuBg);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Rectangle rect = new(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            using Pen pen = new(MenuBorder, 1f);
            e.Graphics.DrawRectangle(pen, rect);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || !e.Item.Selected)
            {
                return;
            }

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            using GraphicsPath path = CreateRoundedRect(rect, 6);
            using SolidBrush brush = new(MenuHoverBg);
            g.FillPath(brush, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (e.Item is ToolStripMenuItem menuItem)
            {
                if (menuItem.Tag is "status-recording" or "status-paused")
                {
                    Color dotColor = menuItem.Tag is "status-paused" ? AccentMuted : AccentGreen;
                    int dotSize = 7;
                    int dotX = 12;
                    int dotY = (menuItem.Height - dotSize) / 2;
                    using SolidBrush dotBrush = new(dotColor);
                    g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);

                    Rectangle textRect = new(dotX + dotSize + 8, e.TextRectangle.Y, menuItem.Width - (dotX + dotSize + 18), e.TextRectangle.Height);
                    TextRenderer.DrawText(g, e.Text, e.TextFont, textRect, TextDim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
                    return;
                }

                Color fg = menuItem.Tag is "danger" && menuItem.Selected
                    ? AccentDanger
                    : menuItem.Enabled ? TextPrimary : TextDim;

                Rectangle itemRect = new(12, e.TextRectangle.Y, menuItem.Width - 28, e.TextRectangle.Height);
                TextRenderer.DrawText(g, e.Text, e.TextFont, itemRect, fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);

                if (menuItem.Checked)
                {
                    int dotSize = 6;
                    int dotX = menuItem.Width - 18;
                    int dotY = (menuItem.Height - dotSize) / 2;
                    using SolidBrush checkBrush = new(AccentGreen);
                    g.FillEllipse(checkBrush, dotX, dotY, dotSize, dotSize);
                }

                return;
            }

            e.TextColor = e.Item.Enabled ? TextPrimary : TextDim;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using Pen pen = new(MenuSeparator, 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            GraphicsPath path = new();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    private sealed class DarkTrayColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => TrayApplication.MenuBorder;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => MenuHoverBg;
        public override Color ToolStripDropDownBackground => MenuBg;
        public override Color ImageMarginGradientBegin => MenuBg;
        public override Color ImageMarginGradientMiddle => MenuBg;
        public override Color ImageMarginGradientEnd => MenuBg;
        public override Color SeparatorDark => MenuSeparator;
        public override Color SeparatorLight => MenuSeparator;
    }
}
