using System;
using System.Drawing;
using System.Windows.Forms;

namespace KeyTrace.Ui;

/// <summary>
/// 托盘图标控制器（纯 NotifyIcon，消息循环交给 WPF Application）。
/// 使用内嵌多分辨率 .ico 图标区分状态：翠绿图标 = 录制中，灰阶图标 = 已暂停；左键单击/双击直接打开主窗口。
/// </summary>
internal sealed class TrayApplication : IDisposable
{
    internal const string OpenDashboardMenuText = "查看统计看板";
    internal const string OpenWebPracticeMenuText = "打开网页练习";
    internal const string OpenSettingsMenuText = "设置...";
    internal const string CheckUpdateMenuText = "检查更新与日志";

    private const string AppName = "KeyTrace";

    private readonly NotifyIcon _tray;
    private readonly Icon _recordingIcon;
    private readonly Icon _pausedIcon;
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

        _statusItem = new ToolStripMenuItem($"{AppName} · 录制中 (0 事件)") { Enabled = false };

        ToolStripMenuItem openMainItem = new("打开主窗口", null, (_, _) => OpenWindowRequested?.Invoke());
        openMainItem.Font = new Font(openMainItem.Font, FontStyle.Bold);

        _miniHudItem = new ToolStripMenuItem("悬浮状态条", null, (_, _) => ToggleMiniHudRequested?.Invoke())
        {
            Checked = miniHudChecked,
        };

        _togglePauseItem = new ToolStripMenuItem("暂停录制 (Ctrl+Alt+P)", null, (_, _) => TogglePauseRequested?.Invoke());

        ContextMenuStrip menu = BuildContextMenu(
            _statusItem,
            openMainItem,
            _miniHudItem,
            _togglePauseItem,
            showWebPractice,
            onOpenDashboard: () => OpenDashboardRequested?.Invoke(),
            onOpenWebPractice: () => OpenWebPracticeRequested?.Invoke(),
            onOpenSettings: () => OpenSettingsRequested?.Invoke(),
            onCheckUpdate: () => CheckUpdateRequested?.Invoke(),
            onExit: () => ExitRequested?.Invoke());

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
        Action onOpenDashboard,
        Action onOpenWebPractice,
        Action onExit,
        Action? onCheckUpdate = null,
        Action? onOpenSettings = null)
    {
        ContextMenuStrip menu = new();
        menu.Items.Add(statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openMainItem);
        menu.Items.Add(new ToolStripMenuItem(OpenDashboardMenuText, null, (_, _) => onOpenDashboard()));
        menu.Items.Add(miniHudItem);
        menu.Items.Add(togglePauseItem);
        if (showWebPractice)
        {
            menu.Items.Add(new ToolStripMenuItem(OpenWebPracticeMenuText, null, (_, _) => onOpenWebPractice()));
        }

        if (onOpenSettings is not null)
        {
            menu.Items.Add(new ToolStripMenuItem(OpenSettingsMenuText, null, (_, _) => onOpenSettings()));
        }

        menu.Items.Add(new ToolStripMenuItem(CheckUpdateMenuText, null, (_, _) => onCheckUpdate?.Invoke()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => onExit()));
        return menu;
    }

    public event Action? OpenWindowRequested;
    public event Action? OpenDashboardRequested;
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
        _togglePauseItem.Text = paused ? "继续录制 (Ctrl+Alt+P)" : "暂停录制 (Ctrl+Alt+P)";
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
    }

    public void Dispose() => Shutdown();

    private void UpdateStatusText()
    {
        string state = _paused ? "已暂停" : "录制中";
        string text = _eventCount > 0
            ? $"{AppName} · {state} ({_eventCount:N0} 事件)"
            : $"{AppName} · {state} (0 事件)";
        _statusItem.Text = text;
        string tip = _eventCount > 0
            ? $"{AppName} · {state} ({_eventCount} 事件)"
            : $"{AppName} · {state}";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }
}
