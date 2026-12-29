using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using KeyTrace.Interop;

namespace KeyTrace.Ui;

/// <summary>
/// 嵌入任务栏极简单行状态条：无边框贴合 Windows 任务栏托盘左侧空白处，
/// 平时展示实时速度与今日击键数，手滑错键时轻提示；不抢焦点，全屏应用时自动隐身，支持沿任务栏水平拖动微调。
/// </summary>
internal sealed class TaskbarHudWindow : Window
{
    private const double BarHeight = 30;

    private static readonly SolidColorBrush IdleBgBrush = CreateFrozenBrush(0x01, 0x00, 0x00, 0x00);
    private static readonly SolidColorBrush HoverBgBrush = CreateFrozenBrush(0xCC, 0x1E, 0x22, 0x28);

    private readonly Border _shell;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _primaryText;
    private readonly TextBlock _sepText;
    private readonly TextBlock _secondaryText;
    private readonly MenuItem _pauseMenuItem;

    private double _offsetX;
    private bool _dragging;
    private bool _dragMoved;
    private Point _dragStartScreen;
    private double _dragStartOffsetX;
    private bool _isHover;
    private long _lastPositionTick;
    private bool _reassertingTopmost;
    private bool _suppressedForFullscreen;
    private readonly uint _taskbarCreatedMsg;
    private readonly DispatcherTimer _watchdogTimer;

    public TaskbarHudWindow(double savedOffsetX, bool canTogglePause)
    {
        _offsetX = savedOffsetX;

        SizeToContent = SizeToContent.Width;
        Height = BarHeight;
        MinWidth = 64;
        MaxWidth = 260;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = DarkTheme.UiFont;

        _statusDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = DarkTheme.GreenBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };

        _primaryText = new TextBlock
        {
            Text = "今日 0 键",
            FontFamily = DarkTheme.UiFont,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = DarkTheme.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _sepText = new TextBlock
        {
            Text = " · ",
            FontSize = 11.5,
            Foreground = DarkTheme.FaintBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };

        _secondaryText = new TextBlock
        {
            Text = "",
            FontFamily = DarkTheme.UiFont,
            FontSize = 11.5,
            Foreground = DarkTheme.DimBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };

        StackPanel row = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(_statusDot);
        row.Children.Add(_primaryText);
        row.Children.Add(_sepText);
        row.Children.Add(_secondaryText);

        _shell = new Border
        {
            Background = IdleBgBrush,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 0, 10, 0),
            Cursor = Cursors.Hand,
            Child = row,
        };

        Content = _shell;

        _pauseMenuItem = DarkTheme.CreateDarkMenuItem(
            "暂停录制",
            () => TogglePauseRequested?.Invoke(),
            isEnabled: canTogglePause);

        ContextMenu menu = DarkTheme.CreateDarkContextMenu();
        menu.Items.Add(DarkTheme.CreateDarkMenuItem("打开练习页面", () => OpenPracticeRequested?.Invoke()));
        menu.Items.Add(DarkTheme.CreateDarkMenuItem("打开主窗口", () => OpenMainWindowRequested?.Invoke()));
        menu.Items.Add(DarkTheme.CreateDarkMenuItem("切换为桌面悬浮条", () => SwitchToFloatingRequested?.Invoke()));
        menu.Items.Add(DarkTheme.CreateDarkMenuItem("设置...", () => OpenSettingsRequested?.Invoke()));
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(DarkTheme.CreateDarkMenuSeparator());
        menu.Items.Add(DarkTheme.CreateDarkMenuItem("仅托盘静默", () => HideRequested?.Invoke()));
        ContextMenu = menu;

        MouseEnter += (_, _) =>
        {
            _isHover = true;
            UpdateShellVisual();
        };
        MouseLeave += (_, _) =>
        {
            _isHover = false;
            UpdateShellVisual();
        };
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        SizeChanged += (_, _) => SyncTaskbarPosition(force: true);

        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _watchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _watchdogTimer.Tick += (_, _) => SyncTaskbarPosition(force: false);
        _watchdogTimer.Start();

        SystemEvents.DisplaySettingsChanged += OnSystemEnvironmentChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        Closed += (_, _) =>
        {
            _watchdogTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnSystemEnvironmentChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        };
    }

    private void OnSystemEnvironmentChanged(object? sender, EventArgs e) =>
        _ = Dispatcher.BeginInvoke(() => RecoverTaskbarHud());

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            _ = Dispatcher.BeginInvoke(() => RecoverTaskbarHud());
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _ = Dispatcher.BeginInvoke(() => RecoverTaskbarHud());
        }
    }

    private void RecoverTaskbarHud()
    {
        if (!IsVisible)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        SyncTaskbarPosition(force: true);
    }

    public event Action? OpenPracticeRequested;
    public event Action? OpenMainWindowRequested;
    public event Action? SwitchToFloatingRequested;
    public event Action? OpenSettingsRequested;
    public event Action? TogglePauseRequested;
    public event Action? HideRequested;
    public event Action<double>? OffsetChanged;

    public void UpdateState(LiveTelemetrySnapshot live, bool paused)
    {
        _statusDot.Fill = paused ? DarkTheme.FaintBrush : DarkTheme.GreenBrush;
        _pauseMenuItem.Header = paused ? "继续录制" : "暂停录制";
        string countLabel = string.Create(CultureInfo.InvariantCulture, $"{live.TodayKeystrokes:N0} 键");

        LiveHudInsight? insight = live.HudInsight;

        if (paused)
        {
            _statusDot.Fill = DarkTheme.FaintBrush;
            _primaryText.Text = "已暂停";
            _primaryText.Foreground = DarkTheme.DimBrush;
            _sepText.Visibility = Visibility.Visible;
            _secondaryText.Text = countLabel;
            _secondaryText.Visibility = Visibility.Visible;
        }
        else if (insight is { Kind: HudVerdictKind.KeyTypo })
        {
            _statusDot.Fill = DarkTheme.RedBrush;
            _primaryText.Text = FormatCompactTypo(insight, live.LastCorrectionCompact);
            _primaryText.Foreground = DarkTheme.RedBrush;
            if (live.LiveWpm > 0)
            {
                _sepText.Visibility = Visibility.Visible;
                _secondaryText.Text = string.Create(CultureInfo.InvariantCulture, $"{live.LiveWpm} wpm");
                _secondaryText.Visibility = Visibility.Visible;
            }
            else
            {
                _sepText.Visibility = Visibility.Collapsed;
                _secondaryText.Visibility = Visibility.Collapsed;
            }
        }
        else if (insight is { Kind: HudVerdictKind.SelectionError })
        {
            _statusDot.Fill = DarkTheme.AmberBrush;
            _primaryText.Text = "选字错";
            _primaryText.Foreground = DarkTheme.AmberBrush;
            if (live.LiveWpm > 0)
            {
                _sepText.Visibility = Visibility.Visible;
                _secondaryText.Text = string.Create(CultureInfo.InvariantCulture, $"{live.LiveWpm} wpm");
                _secondaryText.Visibility = Visibility.Visible;
            }
            else
            {
                _sepText.Visibility = Visibility.Collapsed;
                _secondaryText.Visibility = Visibility.Collapsed;
            }
        }
        else if (live.LiveWpm > 0)
        {
            _statusDot.Fill = DarkTheme.GreenBrush;
            _primaryText.Text = string.Create(CultureInfo.InvariantCulture, $"{live.LiveWpm} wpm");
            _primaryText.Foreground = DarkTheme.GreenBrush;
            _sepText.Visibility = Visibility.Visible;
            _secondaryText.Text = countLabel;
            _secondaryText.Visibility = Visibility.Visible;
        }
        else
        {
            _statusDot.Fill = DarkTheme.GreenBrush;
            _primaryText.Text = $"今日 {countLabel}";
            _primaryText.Foreground = DarkTheme.TextBrush;
            _sepText.Visibility = Visibility.Collapsed;
            _secondaryText.Visibility = Visibility.Collapsed;
        }

        UpdateShellVisual();
        SyncTaskbarPosition(force: false);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

            if (HwndSource.FromHwnd(hwnd) is HwndSource source)
            {
                source.AddHook(WndProcHook);
            }
        }

        SyncTaskbarPosition(force: true);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 资源管理器重启重建任务栏时，立刻重新定位并提层
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _ = Dispatcher.BeginInvoke(() => RecoverTaskbarHud());
            return IntPtr.Zero;
        }

        // 当点击任务栏或托盘导致 Shell_TrayWnd 被提到 Z-order 最前时，
        // 立刻把自己拉回任务栏上方，避免出现“点击任务栏后状态条消失”。
        if (msg == NativeMethods.WM_WINDOWPOSCHANGED && !_reassertingTopmost && !_suppressedForFullscreen && IsVisible && Opacity > 0)
        {
            IntPtr trayHwnd = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (trayHwnd != IntPtr.Zero &&
                !FullscreenDetector.IsFullscreenForeground(hwnd, trayHwnd) &&
                IsCoveredBy(hwnd, trayHwnd))
            {
                EnsureTopmost(hwnd, forceReassert: true);
            }
        }

        return IntPtr.Zero;
    }

    private void EnsureTopmost(IntPtr selfHwnd, bool forceReassert = false)
    {
        if (selfHwnd == IntPtr.Zero || _reassertingTopmost)
        {
            return;
        }

        _reassertingTopmost = true;
        try
        {
            const uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW;
            if (forceReassert)
            {
                // Win11 下已置顶窗口直接调一次 HWND_TOPMOST 可能被 DWM 忽略；
                // 先短暂降层再提层可强制把它重新排到 Shell_TrayWnd 之上。
                NativeMethods.SetWindowPos(selfHwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            }

            NativeMethods.SetWindowPos(selfHwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }
        finally
        {
            _reassertingTopmost = false;
        }
    }

    private void UpdateShellVisual()
    {
        if (_isHover || _dragging)
        {
            _shell.Background = HoverBgBrush;
            _shell.BorderBrush = DarkTheme.BorderBrush;
        }
        else
        {
            _shell.Background = IdleBgBrush;
            _shell.BorderBrush = Brushes.Transparent;
        }
    }

    private void SyncTaskbarPosition(bool force)
    {
        if (!IsVisible)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (!force && now - _lastPositionTick < 200)
        {
            return;
        }

        _lastPositionTick = now;

        // Win+D（显示桌面）等操作可能把浮窗最小化，自动拉回正常态。
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        IntPtr selfHwnd = new WindowInteropHelper(this).Handle;
        IntPtr trayHwnd = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (trayHwnd == IntPtr.Zero ||
            !NativeMethods.IsWindowVisible(trayHwnd) ||
            !NativeMethods.GetWindowRect(trayHwnd, out NativeMethods.RECT trayRect) ||
            IsTaskbarCollapsed(trayHwnd, trayRect) ||
            FullscreenDetector.IsFullscreenForeground(selfHwnd, trayHwnd))
        {
            SetSuppressed(selfHwnd, suppressed: true);
            return;
        }

        bool restoredFromSuppressed = _suppressedForFullscreen;
        SetSuppressed(selfHwnd, suppressed: false);

        double scaleX = 1.0;
        double scaleY = 1.0;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is CompositionTarget ct)
        {
            scaleX = ct.TransformFromDevice.M11;
            scaleY = ct.TransformFromDevice.M22;
        }

        double trayLeft = trayRect.Left * scaleX;
        double trayTop = trayRect.Top * scaleY;
        double trayRight = trayRect.Right * scaleX;
        double trayBottom = trayRect.Bottom * scaleY;
        double trayHeight = trayBottom - trayTop;

        double anchorRight = trayRight - 140;
        IntPtr notifyHwnd = NativeMethods.FindWindowEx(trayHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        if (notifyHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(notifyHwnd, out NativeMethods.RECT notifyRect))
        {
            anchorRight = notifyRect.Left * scaleX - 10;
        }

        double w = ActualWidth > 1 ? ActualWidth : MinWidth;
        double desiredLeft = anchorRight - w + _offsetX;
        double clampedLeft = Math.Clamp(desiredLeft, trayLeft + 8, Math.Max(trayLeft + 8, trayRight - w - 8));
        double desiredTop = trayTop + Math.Max(0, (trayHeight - BarHeight) / 2.0);

        if (!_dragging)
        {
            if (Math.Abs(Left - clampedLeft) > 0.5)
            {
                Left = clampedLeft;
            }

            if (Math.Abs(Top - desiredTop) > 0.5)
            {
                Top = desiredTop;
            }
        }

        if (selfHwnd != IntPtr.Zero)
        {
            bool covered = IsCoveredBy(selfHwnd, trayHwnd);
            if (force || restoredFromSuppressed || covered)
            {
                EnsureTopmost(selfHwnd, forceReassert: covered || restoredFromSuppressed);
            }
        }
    }

    private void SetSuppressed(IntPtr selfHwnd, bool suppressed)
    {
        if (_suppressedForFullscreen == suppressed &&
            (suppressed ? Opacity == 0 : Opacity >= 1))
        {
            return;
        }

        _suppressedForFullscreen = suppressed;
        IsHitTestVisible = !suppressed;
        Opacity = suppressed ? 0 : 1;

        if (selfHwnd != IntPtr.Zero)
        {
            long ex = NativeMethods.GetWindowLongPtr(selfHwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            long nextEx = suppressed
                ? (ex | NativeMethods.WS_EX_TRANSPARENT)
                : (ex & ~NativeMethods.WS_EX_TRANSPARENT);
            if (nextEx != ex)
            {
                NativeMethods.SetWindowLongPtr(selfHwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(nextEx));
            }
        }
    }

    private static bool IsTaskbarCollapsed(IntPtr trayHwnd, NativeMethods.RECT trayRect)
    {
        int w = trayRect.Right - trayRect.Left;
        int h = trayRect.Bottom - trayRect.Top;
        if (w <= 4 || h <= 4)
        {
            return true;
        }

        IntPtr mon = NativeMethods.MonitorFromWindow(trayHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero)
        {
            return false;
        }

        NativeMethods.MONITORINFO info = new() { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(mon, ref info))
        {
            return false;
        }

        NativeMethods.RECT m = info.rcMonitor;
        // 自动隐藏任务栏缩出屏幕外（仅在边缘露出 <= 4px）时，跟随隐藏状态条
        int visibleW = Math.Min(trayRect.Right, m.Right) - Math.Max(trayRect.Left, m.Left);
        int visibleH = Math.Min(trayRect.Bottom, m.Bottom) - Math.Max(trayRect.Top, m.Top);
        return visibleW <= 4 || visibleH <= 4;
    }

    /// <summary>
    /// 检查 targetHwnd 是否在 Z-order 上盖住了 selfHwnd（从 selfHwnd 向上沿 GW_HWNDPREV 扫描，不受上方无关顶层窗口数量干扰）。
    /// </summary>
    private static bool IsCoveredBy(IntPtr selfHwnd, IntPtr targetHwnd) =>
        FullscreenDetector.IsWindowAbove(targetHwnd, selfHwnd);

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragMoved = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartOffsetX = _offsetX;
        CaptureMouse();
        UpdateShellVisual();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Point currentScreen = PointToScreen(e.GetPosition(this));
        double dxPx = currentScreen.X - _dragStartScreen.X;
        if (Math.Abs(dxPx) > 4)
        {
            _dragMoved = true;
        }

        if (_dragMoved)
        {
            double scaleX = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            _offsetX = _dragStartOffsetX + dxPx * scaleX;
            SyncTaskbarPosition(force: true);
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ReleaseMouseCapture();
        UpdateShellVisual();

        if (_dragMoved)
        {
            OffsetChanged?.Invoke(_offsetX);
        }
        else
        {
            OpenMainWindowRequested?.Invoke();
        }

        e.Handled = true;
    }

    private static string FormatCompactTypo(LiveHudInsight insight, string? compactCorrection)
    {
        if (!string.IsNullOrWhiteSpace(compactCorrection))
        {
            string trimmed = compactCorrection.Trim();
            return trimmed.Length <= 12 ? trimmed : trimmed[..12] + "…";
        }

        if (!string.IsNullOrWhiteSpace(insight.ErrorTarget))
        {
            string target = insight.ErrorTarget.Trim();
            string shortTarget = target.Length <= 10 ? target : target[..10] + "…";
            return $"「{shortTarget}」";
        }

        return "手滑";
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
