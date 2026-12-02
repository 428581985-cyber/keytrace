using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using KeyTrace.Interop;

namespace KeyTrace.Ui;

/// <summary>
/// 桌面可选悬浮迷你状态条：始终置顶但不抢任何前台软件的输入焦点（WS_EX_NOACTIVATE），
/// 支持双行模式实时展示「识别到的字词 + 错字/错键/选字错/改措辞过滤诊断」与单行紧凑模式。
/// </summary>
internal sealed class MiniHudWindow : Window
{
    private const double ExpandedWidth = 312;
    private const double ExpandedHeight = 56;
    private const double CompactWidth = 248;
    private const double CompactHeight = 32;

    private readonly Border _shell;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _keysText;
    private readonly TextBlock _wpmText;
    private readonly TextBlock _appText;
    private readonly Border _correctionBadge;
    private readonly TextBlock _correctionText;

    private readonly Border _detailDivider;
    private readonly Grid _detailRow;
    private readonly TextBlock _recognizedText;
    private readonly Border _verdictPill;
    private readonly TextBlock _verdictText;

    private readonly MenuItem _pauseMenuItem;
    private readonly MenuItem _expandMenuItem;
    private readonly MenuItem _privacyMenuItem;

    private bool _expanded;
    private bool _hideLiveText;
    private bool _dragging;
    private bool _dragMoved;
    private Point _dragStartDip;
    private Point _windowStartDip;

    public MiniHudWindow(
        double? savedLeft,
        double? savedTop,
        bool canTogglePause,
        bool expandedInitial = true,
        bool hideLiveTextInitial = false)
    {
        _expanded = expandedInitial;
        _hideLiveText = hideLiveTextInitial;

        Width = _expanded ? ExpandedWidth : CompactWidth;
        Height = _expanded ? ExpandedHeight : CompactHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Title = "KeyTrace HUD";

        _statusDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = DarkTheme.GreenBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _keysText = new TextBlock
        {
            Text = "今日 0 键",
            FontFamily = DarkTheme.UiFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };

        _wpmText = new TextBlock
        {
            Text = "待机",
            FontFamily = DarkTheme.MonoFont,
            FontSize = 11.5,
            Foreground = DarkTheme.DimBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };

        _appText = new TextBlock
        {
            Text = "",
            FontFamily = DarkTheme.MonoFont,
            FontSize = 10.5,
            Foreground = DarkTheme.FaintBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 76,
            Margin = new Thickness(6, 0, 0, 0),
        };

        _correctionText = new TextBlock
        {
            Text = "",
            FontFamily = DarkTheme.MonoFont,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.AmberBrush,
        };

        _correctionBadge = new Border
        {
            Background = DarkTheme.AmberBgBrush,
            BorderBrush = DarkTheme.AmberBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _correctionText,
        };

        Grid topRow = new() { Height = 24 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_statusDot, 0);
        Grid.SetColumn(_keysText, 1);
        Grid.SetColumn(_wpmText, 2);
        Grid.SetColumn(_appText, 3);
        Grid.SetColumn(_correctionBadge, 4);

        topRow.Children.Add(_statusDot);
        topRow.Children.Add(_keysText);
        topRow.Children.Add(_wpmText);
        topRow.Children.Add(_appText);
        topRow.Children.Add(_correctionBadge);

        _detailDivider = new Border
        {
            Height = 1,
            Background = DarkTheme.BorderBrush,
            Margin = new Thickness(0, 0, 0, 1),
        };

        _recognizedText = new TextBlock
        {
            Text = "等待输入 · 实时识字与错键",
            FontFamily = DarkTheme.UiFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.DimBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _verdictText = new TextBlock
        {
            Text = "",
            FontFamily = DarkTheme.UiFont,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 186,
        };

        _verdictPill = new Border
        {
            Background = DarkTheme.ElevatedBrush,
            BorderBrush = DarkTheme.BorderStrongBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _verdictText,
        };

        _detailRow = new Grid { Height = 24 };
        _detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_recognizedText, 0);
        Grid.SetColumn(_verdictPill, 1);
        _detailRow.Children.Add(_recognizedText);
        _detailRow.Children.Add(_verdictPill);

        StackPanel stack = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(topRow);
        stack.Children.Add(_detailDivider);
        stack.Children.Add(_detailRow);

        SolidColorBrush pillBg = new(Color.FromArgb(0xEC, 0x1A, 0x1A, 0x1A));
        pillBg.Freeze();

        _shell = new Border
        {
            Background = pillBg,
            BorderBrush = DarkTheme.BorderStrongBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(_expanded ? 11 : 16),
            Padding = new Thickness(10, 2, 10, 2),
            Cursor = Cursors.Hand,
            Effect = new DropShadowEffect
            {
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = 0.5,
                Color = Colors.Black,
            },
            Child = stack,
        };

        Content = _shell;

        _pauseMenuItem = new MenuItem
        {
            Header = "暂停录制",
            IsEnabled = canTogglePause,
        };
        _pauseMenuItem.Click += (_, _) => TogglePauseRequested?.Invoke();

        _expandMenuItem = new MenuItem { Header = _expanded ? "收起识别详情" : "展开识别详情" };
        _expandMenuItem.Click += (_, _) =>
        {
            SetExpanded(!_expanded);
            ExpandedChanged?.Invoke(_expanded);
        };

        _privacyMenuItem = new MenuItem { Header = _hideLiveText ? "显示识别明文" : "隐藏识别明文" };
        _privacyMenuItem.Click += (_, _) =>
        {
            _hideLiveText = !_hideLiveText;
            _privacyMenuItem.Header = _hideLiveText ? "显示识别明文" : "隐藏识别明文";
            HideLiveTextChanged?.Invoke(_hideLiveText);
        };

        MenuItem openItem = new() { Header = "打开主窗口" };
        openItem.Click += (_, _) => OpenMainWindowRequested?.Invoke();

        MenuItem hideItem = new() { Header = "隐藏悬浮条" };
        hideItem.Click += (_, _) => HideRequested?.Invoke();

        ContextMenu menu = new()
        {
            Background = DarkTheme.ElevatedBrush,
            Foreground = DarkTheme.TextBrush,
            BorderBrush = DarkTheme.BorderStrongBrush,
        };
        menu.Items.Add(openItem);
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(_expandMenuItem);
        menu.Items.Add(_privacyMenuItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(hideItem);
        ContextMenu = menu;

        ApplyExpandedLayout();
        ApplyInitialPosition(savedLeft, savedTop);

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
    }

    public event Action? OpenMainWindowRequested;
    public event Action? TogglePauseRequested;
    public event Action? HideRequested;
    public event Action<bool>? ExpandedChanged;
    public event Action<bool>? HideLiveTextChanged;
    public event Action<double, double>? PositionChanged;

    public void UpdateState(LiveTelemetrySnapshot live, bool paused, bool captureText = true)
    {
        _statusDot.Fill = paused ? DarkTheme.FaintBrush : DarkTheme.GreenBrush;
        _pauseMenuItem.Header = paused ? "继续录制" : "暂停录制";
        _keysText.Text = string.Create(CultureInfo.InvariantCulture, $"今日 {live.TodayKeystrokes:N0} 键");

        if (paused)
        {
            _wpmText.Text = "已暂停";
            _wpmText.Foreground = DarkTheme.FaintBrush;
        }
        else if (live.LiveWpm > 0)
        {
            _wpmText.Text = string.Create(CultureInfo.InvariantCulture, $"{live.LiveWpm} wpm");
            _wpmText.Foreground = DarkTheme.GreenBrush;
        }
        else
        {
            _wpmText.Text = "待机";
            _wpmText.Foreground = DarkTheme.DimBrush;
        }

        _appText.Text = FormatExeLabel(live.CurrentExe);

        bool redact = _hideLiveText || !captureText;
        LiveHudInsight? insight = live.HudInsight;

        // 默认边框回归标准深色，仅当刚刚发生实质诊断事件时染色强调
        _shell.BorderBrush = insight?.Kind switch
        {
            HudVerdictKind.KeyTypo when !paused => DarkTheme.RedBrush,
            HudVerdictKind.SelectionError when !paused => DarkTheme.AmberBrush,
            HudVerdictKind.Rewording when !paused => DarkTheme.BlueBrush,
            _ => DarkTheme.BorderStrongBrush,
        };

        if (_expanded)
        {
            _appText.Visibility = Visibility.Visible;
            _correctionBadge.Visibility = Visibility.Collapsed;
            UpdateExpandedDetailRow(insight, paused, redact, isTyping: live.LiveWpm > 0);
        }
        else
        {
            _appText.Visibility = Visibility.Collapsed;
            UpdateCompactBadge(live, insight, paused, redact);
        }
    }

    private void UpdateExpandedDetailRow(LiveHudInsight? insight, bool paused, bool redact, bool isTyping)
    {
        if (paused)
        {
            _recognizedText.Text = redact ? "已暂停 · 隐私保护中" : "已暂停录制";
            _recognizedText.Foreground = DarkTheme.FaintBrush;
            _verdictText.Text = "已暂停";
            _verdictText.Foreground = DarkTheme.DimBrush;
            _verdictPill.Background = DarkTheme.ElevatedBrush;
            _verdictPill.BorderBrush = DarkTheme.BorderStrongBrush;
            _verdictPill.Visibility = Visibility.Visible;
            return;
        }

        if (insight is null)
        {
            _recognizedText.Text = redact
                ? "识别明文已隐藏（仅统计按键）"
                : (isTyping ? "按键监测中" : "等待输入 · 实时识字与错键");
            _recognizedText.Foreground = DarkTheme.DimBrush;
            _verdictPill.Visibility = Visibility.Collapsed;
            return;
        }

        if (redact)
        {
            _recognizedText.Text = insight.IsComposing ? "正在输入（已隐藏明文）" : "识别明文已隐藏";
            _recognizedText.Foreground = DarkTheme.DimBrush;
        }
        else
        {
            _recognizedText.Text = !string.IsNullOrEmpty(insight.RecognizedText)
                ? insight.RecognizedText
                : string.Empty;
            _recognizedText.Foreground = insight.IsComposing ? DarkTheme.DimBrush : DarkTheme.TextBrush;
        }

        string pillText = redact
            ? (insight.RedactedDetailText ?? insight.VerdictBadge)
            : (insight.Kind == HudVerdictKind.CommitClean ? "✓ 流畅" : insight.DetailText);

        (SolidColorBrush fg, SolidColorBrush bg, SolidColorBrush border) = ColorsForVerdict(insight.Kind);
        _verdictText.Text = pillText;
        _verdictText.Foreground = fg;
        _verdictPill.Background = bg;
        _verdictPill.BorderBrush = border;
        _verdictPill.Visibility = Visibility.Visible;
    }

    private void UpdateCompactBadge(LiveTelemetrySnapshot live, LiveHudInsight? insight, bool paused, bool redact)
    {
        if (paused)
        {
            _correctionBadge.Visibility = Visibility.Collapsed;
            return;
        }

        string? badgeText = null;
        HudVerdictKind kind = insight?.Kind ?? HudVerdictKind.None;

        if (kind == HudVerdictKind.KeyTypo)
        {
            if (!redact
                && insight!.ErrorTarget is { Length: 1 } hz
                && !string.IsNullOrEmpty(live.LastCorrectionCompact)
                && live.LastCorrectionCompact.StartsWith("误 ", StringComparison.Ordinal))
            {
                badgeText = $"错「{hz}」{live.LastCorrectionCompact[2..]}";
            }
            else
            {
                badgeText = live.LastCorrectionCompact ?? insight?.VerdictBadge;
            }
        }
        else if (kind == HudVerdictKind.SelectionError)
        {
            badgeText = redact || string.IsNullOrEmpty(insight!.ErrorTarget)
                ? "选字重打"
                : $"改 {TruncateCompact(insight.ErrorTarget, 7)}";
        }
        else if (kind == HudVerdictKind.Rewording)
        {
            badgeText = "已过滤";
        }
        else if (!string.IsNullOrEmpty(live.LastCorrectionCompact))
        {
            kind = HudVerdictKind.KeyTypo;
            badgeText = live.LastCorrectionCompact;
        }

        if (string.IsNullOrEmpty(badgeText))
        {
            _correctionBadge.Visibility = Visibility.Collapsed;
            return;
        }

        (SolidColorBrush fg, SolidColorBrush bg, SolidColorBrush border) = ColorsForVerdict(kind);
        _correctionText.Text = badgeText;
        _correctionText.Foreground = fg;
        _correctionBadge.Background = bg;
        _correctionBadge.BorderBrush = border;
        _correctionBadge.Visibility = Visibility.Visible;
    }

    private static (SolidColorBrush Fg, SolidColorBrush Bg, SolidColorBrush Border) ColorsForVerdict(HudVerdictKind kind) =>
        kind switch
        {
            HudVerdictKind.KeyTypo => (DarkTheme.RedBrush, DarkTheme.RedBgBrush, DarkTheme.RedBrush),
            HudVerdictKind.SelectionError => (DarkTheme.AmberBrush, DarkTheme.AmberBgBrush, DarkTheme.AmberBrush),
            HudVerdictKind.Rewording => (DarkTheme.BlueBrush, DarkTheme.BlueBgBrush, DarkTheme.BlueBrush),
            HudVerdictKind.CommitClean => (DarkTheme.GreenBrush, DarkTheme.GreenBgBrush, DarkTheme.GreenBrush),
            _ => (DarkTheme.DimBrush, DarkTheme.ElevatedBrush, DarkTheme.BorderStrongBrush),
        };

    private static string FormatExeLabel(string exe)
    {
        if (string.IsNullOrWhiteSpace(exe))
        {
            return "";
        }

        return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
    }

    private static string TruncateCompact(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "…";

    private void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        _expandMenuItem.Header = expanded ? "收起识别详情" : "展开识别详情";
        ApplyExpandedLayout();
        (Left, Top) = ClampToVirtualScreen(Left, Top);
    }

    private void ApplyExpandedLayout()
    {
        Width = _expanded ? ExpandedWidth : CompactWidth;
        Height = _expanded ? ExpandedHeight : CompactHeight;
        _shell.CornerRadius = new CornerRadius(_expanded ? 11 : 16);
        Visibility detailVis = _expanded ? Visibility.Visible : Visibility.Collapsed;
        _detailDivider.Visibility = detailVis;
        _detailRow.Visibility = detailVis;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
    }

    private void ApplyInitialPosition(double? savedLeft, double? savedTop)
    {
        Rect work = SystemParameters.WorkArea;
        double left = savedLeft ?? (work.Right - Width - 20);
        double top = savedTop ?? (work.Bottom - Height - 20);
        (Left, Top) = ClampToVirtualScreen(left, top);
    }

    private (double Left, double Top) ClampToVirtualScreen(double left, double top)
    {
        double minX = SystemParameters.VirtualScreenLeft;
        double maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width;
        double minY = SystemParameters.VirtualScreenTop;
        double maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height;

        return (
            Math.Clamp(left, minX, Math.Max(minX, maxX)),
            Math.Clamp(top, minY, Math.Max(minY, maxY)));
    }

    private Point CursorScreenDip(MouseEventArgs e)
    {
        Point px = PointToScreen(e.GetPosition(this));
        Matrix transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return transform.Transform(px);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragMoved = false;
        _dragStartDip = CursorScreenDip(e);
        _windowStartDip = new Point(Left, Top);
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Point current = CursorScreenDip(e);
        double dx = current.X - _dragStartDip.X;
        double dy = current.Y - _dragStartDip.Y;
        if (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4)
        {
            _dragMoved = true;
            (double clampedLeft, double clampedTop) = ClampToVirtualScreen(_windowStartDip.X + dx, _windowStartDip.Y + dy);
            Left = clampedLeft;
            Top = clampedTop;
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

        if (!_dragMoved)
        {
            OpenMainWindowRequested?.Invoke();
        }
        else
        {
            PositionChanged?.Invoke(Left, Top);
        }

        e.Handled = true;
    }
}
