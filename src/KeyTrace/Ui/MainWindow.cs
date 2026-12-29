using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using KeyTrace.Collect;
using KeyTrace.Interop;
using KeyTrace.Updates;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Animations;
using Wpf.Ui.Controls;
using WpfButton = Wpf.Ui.Controls.Button;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace KeyTrace.Ui;

/// <summary>
/// 原生 Windows 11 Fluent 2（WPF-UI）统一主窗口：
/// - 真 Mica 云母背景 + 融合标题栏（ExtendsContentIntoTitleBar）
/// - 原生 NavigationView（含左缘强调色指示条滑动 + FadeInWithSlide 页面过渡动效）
/// - 完整融合「统计分析（热力图 / 榜单 / 直方图）」与「设置（常规 / 状态显示 / 录制与隐私 / 版本与更新）」
/// - 严格遵循 docs/ui-design-system.md：严禁容器套容器，单页单一职责
/// </summary>
internal sealed class MainWindow : FluentWindow
{
    internal const string TagHeatmap = "heatmap";
    internal const string TagRanks = "ranks";
    internal const string TagHistogram = "histogram";
    internal const string TagSettingsGeneral = "settings-general";
    internal const string TagSettingsDisplay = "settings-display";
    internal const string TagSettingsPrivacy = "settings-privacy";
    internal const string TagSettingsUpdates = "settings-updates";

    private sealed class HeatmapNavPage : ContentControl { }
    private sealed class RanksNavPage : ContentControl { }
    private sealed class HistogramNavPage : ContentControl { }
    private sealed class SettingsGeneralNavPage : ContentControl { }
    private sealed class SettingsDisplayNavPage : ContentControl { }
    private sealed class SettingsPrivacyNavPage : ContentControl { }
    private sealed class SettingsUpdatesNavPage : ContentControl { }

    private sealed class DictionaryPageProvider(Dictionary<Type, object> pages) : INavigationViewPageProvider
    {
        public object? GetPage(Type pageType) => pages.GetValueOrDefault(pageType);
    }

    private readonly string _eventsDir;
    private readonly LiveTelemetry _telemetry;
    private readonly bool _isViewerMode;
    private readonly IntegratedSettingsController? _settingsController;

    private readonly NavigationView _navView;
    private readonly Ellipse _statusDot;
    private readonly WpfTextBlock _statusText;
    private readonly WpfTextBlock _todayCountText;
    private readonly NavigationViewItem _pauseFooterItem;

    // 同步三页的时间范围下拉框
    private readonly ComboBox _heatmapRangeCombo;
    private readonly ComboBox _heatmapModeCombo;
    private readonly ComboBox _ranksRangeCombo;
    private readonly ComboBox _ranksCatCombo;
    private readonly WpfButton _ranksSortBtn;
    private readonly ComboBox _histRangeCombo;

    // 核心统计控件
    private readonly KeyboardHeatmapControl _keyboardHeatmap;
    private readonly WpfTextBlock _inspectorTitleText;
    private readonly WpfTextBlock _statHitsValue;
    private readonly WpfTextBlock _statErrorRateValue;
    private readonly WpfTextBlock _statSpeedValue;
    private readonly KeyLeaderboardControl _leaderboard;
    private readonly KeyFrequencyHistogramControl _keyHistogram;

    private int? _inspectedHoverVk;
    private int? _inspectedPinnedVk;

    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _diskTimer;

    private DateOnly _diskDay = DateOnly.FromDateTime(DateTime.Now);
    private long _diskBaseTotal;

    private string _activePageTag = TagHeatmap;
    private StatsRange _selectedRange = StatsRange.Days7;
    private bool _has30DaysOption;
    private HeatmapDisplayMode _heatmapMode = HeatmapDisplayMode.Frequency;
    private LeaderboardCategory _rankCategory = LeaderboardCategory.Frequency;
    private bool _rankSortAscending;

    private KeyHeatmapSnapshot? _diskHeatmap;
    private KeyHeatmapSnapshot? _lastDisplayedHeatmap;
    private CancellationTokenSource? _heatmapLoadCts;
    private int _lastLiveDeltaHash;
    private int? _lastActiveVk;

    private bool _paused;
    private bool _isLoading;
    private bool _syncingCombos;
    private bool _navInitialized;
    private string _pendingNavTag = TagHeatmap;
    private long _lastRenderedTotal = -1;

    public MainWindow(
        string eventsDir,
        LiveTelemetry telemetry,
        bool isViewerMode,
        bool isPausedInitial,
        MainWindowSettingsBindings? settingsBindings = null)
    {
        if (Application.Current is not null)
        {
            FluentThemeHost.EnsureInitialized(Application.Current);
        }

        _eventsDir = eventsDir;
        _telemetry = telemetry;
        _isViewerMode = isViewerMode;
        _paused = isPausedInitial;

        Title = isViewerMode ? "KeyTrace (只读)" : "KeyTrace";
        Width = 1000;
        Height = 640;
        MinWidth = 840;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WindowBackdropType.None;
        WindowCornerPreference = WindowCornerPreference.Round;
        Background = FluentThemeHost.ShellCharcoal;
        Foreground = FluentThemeHost.TextPrimary;
        FontFamily = FluentThemeHost.CleanUiFont;

        if (AppIcons.LoadWindowIcon() is ImageSource appIcon)
        {
            Icon = appIcon;
        }

        _statusDot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        _statusText = new WpfTextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        _todayCountText = new WpfTextBlock
        {
            Text = "今日 0 键",
            FontFamily = FluentThemeHost.CleanNumFont,
            FontSize = 12,
            Foreground = FluentThemeHost.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
        };

        // 统计控件与原生 Win11 ComboBox 筛选器（默认近 7 天，历史跨度 > 7 天时自动显示“近 30 天”）
        _has30DaysOption = KeyHeatmapService.GetHistorySpanDays(eventsDir) > 7;
        _heatmapRangeCombo = CreateRangeCombo();
        _ranksRangeCombo = CreateRangeCombo();
        _histRangeCombo = CreateRangeCombo();

        _heatmapModeCombo = new ComboBox { MinWidth = 104, SelectedIndex = 0, Margin = new Thickness(8, 0, 0, 0) };
        _heatmapModeCombo.Items.Add(new ComboBoxItem { Content = "击键数", Tag = HeatmapDisplayMode.Frequency });
        _heatmapModeCombo.Items.Add(new ComboBoxItem { Content = "错误率", Tag = HeatmapDisplayMode.MissRatio });
        _heatmapModeCombo.Items.Add(new ComboBoxItem { Content = "速度", Tag = HeatmapDisplayMode.Latency });
        _heatmapModeCombo.SelectionChanged += (_, _) =>
        {
            if (_heatmapModeCombo.SelectedItem is ComboBoxItem item && item.Tag is HeatmapDisplayMode mode && mode != _heatmapMode)
            {
                _heatmapMode = mode;
                RefreshActiveViews(force: true);
            }
        };

        _ranksSortBtn = new WpfButton
        {
            Width = 34,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
        };
        UpdateRankSortButtonVisual();
        _ranksSortBtn.Click += (_, _) =>
        {
            _rankSortAscending = !_rankSortAscending;
            UpdateRankSortButtonVisual();
            _leaderboard?.UpdateData(_lastDisplayedHeatmap ?? _diskHeatmap, _rankCategory, _rankSortAscending);
        };

        _ranksCatCombo = new ComboBox { MinWidth = 104, SelectedIndex = 0, Margin = new Thickness(8, 0, 0, 0) };
        _ranksCatCombo.Items.Add(new ComboBoxItem { Content = "击键数", Tag = LeaderboardCategory.Frequency });
        _ranksCatCombo.Items.Add(new ComboBoxItem { Content = "错误率", Tag = LeaderboardCategory.Errors });
        _ranksCatCombo.Items.Add(new ComboBoxItem { Content = "速度", Tag = LeaderboardCategory.Latency });
        _ranksCatCombo.SelectionChanged += (_, _) =>
        {
            if (_ranksCatCombo.SelectedItem is ComboBoxItem item && item.Tag is LeaderboardCategory cat && cat != _rankCategory)
            {
                _rankCategory = cat;
                _rankSortAscending = cat == LeaderboardCategory.Latency;
                UpdateRankSortButtonVisual();
                _leaderboard?.UpdateData(_lastDisplayedHeatmap ?? _diskHeatmap, _rankCategory, _rankSortAscending);
            }
        };

        _keyboardHeatmap = new KeyboardHeatmapControl();
        _keyboardHeatmap.KeyHovered += vk =>
        {
            _inspectedHoverVk = vk;
            UpdateHeatmapInspectorCards();
        };
        _keyboardHeatmap.KeyPinnedChanged += vk =>
        {
            _inspectedPinnedVk = vk;
            UpdateHeatmapInspectorCards();
        };

        _inspectorTitleText = new WpfTextBlock
        {
            Text = "整体概览",
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = FluentThemeHost.TextPrimary,
            Margin = new Thickness(2, 20, 0, 10),
        };

        _statHitsValue = CreateStatValueBlock("0");
        _statErrorRateValue = CreateStatValueBlock("0.0%");
        _statSpeedValue = CreateStatValueBlock("—");
        _leaderboard = new KeyLeaderboardControl();
        _keyHistogram = new KeyFrequencyHistogramControl();

        if (settingsBindings is not null)
        {
            _settingsController = new IntegratedSettingsController(settingsBindings);
        }

        // 构造所有页面映射，交给 WPF-UI NavigationView 原生驱动切换与过渡动效
        Dictionary<Type, object> pageMap = new()
        {
            [typeof(HeatmapNavPage)] = new HeatmapNavPage { Content = BuildHeatmapPage() },
            [typeof(RanksNavPage)] = new RanksNavPage { Content = BuildRanksPage() },
            [typeof(HistogramNavPage)] = new HistogramNavPage { Content = BuildHistogramPage() },
        };

        if (_settingsController is not null)
        {
            pageMap[typeof(SettingsGeneralNavPage)] = new SettingsGeneralNavPage { Content = _settingsController.GeneralPage };
            pageMap[typeof(SettingsDisplayNavPage)] = new SettingsDisplayNavPage { Content = _settingsController.DisplayPage };
            pageMap[typeof(SettingsPrivacyNavPage)] = new SettingsPrivacyNavPage { Content = _settingsController.PrivacyPage };
            pageMap[typeof(SettingsUpdatesNavPage)] = new SettingsUpdatesNavPage { Content = _settingsController.UpdatesPage };
        }

        _pauseFooterItem = new NavigationViewItem
        {
            Content = isViewerMode ? "升级后台" : "暂停录制",
            ToolTip = isViewerMode ? "升级后台" : "暂停录制",
            Icon = FluentThemeHost.CreateIcon(isViewerMode ? "\uE74A" : "\uE769"),
            NavigationCacheMode = NavigationCacheMode.Disabled,
        };
        _pauseFooterItem.Click += (_, e) =>
        {
            e.Handled = true;
            if (_isViewerMode)
            {
                RunInstallTaskScript();
            }
            else
            {
                TogglePauseRequested?.Invoke();
            }
        };

        NavigationViewItem practiceFooterItem = new()
        {
            Content = "在线练习",
            ToolTip = "在线练习",
            Icon = FluentThemeHost.CreateIcon("\uE774"),
            NavigationCacheMode = NavigationCacheMode.Disabled,
        };
        practiceFooterItem.Click += (_, e) =>
        {
            e.Handled = true;
            OpenPracticeRequested?.Invoke();
        };

        _navView = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
            OpenPaneLength = 216,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsPaneToggleVisible = true,
            Transition = Transition.FadeInWithSlide,
            TransitionDuration = 200,
            Padding = new Thickness(0),
            FrameMargin = new Thickness(0),
        };
        _navView.SetPageProviderService(new DictionaryPageProvider(pageMap));

        _navView.MenuItems.Add(CreateNavItem("键位热力图", "\uE765", TagHeatmap, typeof(HeatmapNavPage)));
        _navView.MenuItems.Add(CreateNavItem("按键榜单", "\uE734", TagRanks, typeof(RanksNavPage)));
        _navView.MenuItems.Add(CreateNavItem("频率直方图", "\uE9D2", TagHistogram, typeof(HistogramNavPage)));

        if (_settingsController is not null)
        {
            _navView.MenuItems.Add(new NavigationViewItemSeparator());
            _navView.MenuItems.Add(CreateNavItem("常规与启动", "\uE713", TagSettingsGeneral, typeof(SettingsGeneralNavPage)));
            _navView.MenuItems.Add(CreateNavItem("状态显示", "\uE7F4", TagSettingsDisplay, typeof(SettingsDisplayNavPage)));
            _navView.MenuItems.Add(CreateNavItem("录制与隐私", "\uE72E", TagSettingsPrivacy, typeof(SettingsPrivacyNavPage)));
            _navView.MenuItems.Add(CreateNavItem("版本与更新", "\uE895", TagSettingsUpdates, typeof(SettingsUpdatesNavPage)));
        }

        _navView.FooterMenuItems.Add(practiceFooterItem);
        _navView.FooterMenuItems.Add(_pauseFooterItem);

        _navView.Navigated += (_, args) =>
        {
            _activePageTag = args.Page switch
            {
                HeatmapNavPage => TagHeatmap,
                RanksNavPage => TagRanks,
                HistogramNavPage => TagHistogram,
                SettingsGeneralNavPage => TagSettingsGeneral,
                SettingsDisplayNavPage => TagSettingsDisplay,
                SettingsPrivacyNavPage => TagSettingsPrivacy,
                SettingsUpdatesNavPage => TagSettingsUpdates,
                _ => _activePageTag,
            };
            RefreshActiveViews(force: true);
        };

        // 融合标题栏（TitleBar）
        TitleBar titleBar = new()
        {
            Title = Title,
            Height = 44,
            ShowMaximize = true,
            ShowMinimize = true,
            ShowClose = true,
        };
        if (AppIcons.LoadWindowIcon() is ImageSource titleIcon)
        {
            titleBar.Icon = new ImageIcon
            {
                Source = titleIcon,
                Width = 18,
                Height = 18,
            };
        }

        StackPanel trailingStatus = new()
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        trailingStatus.Children.Add(_statusDot);
        trailingStatus.Children.Add(_statusText);
        trailingStatus.Children.Add(_todayCountText);
        titleBar.TrailingContent = trailingStatus;

        Grid shell = new();
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(titleBar, 0);
        Grid.SetRow(_navView, 1);
        shell.Children.Add(titleBar);
        shell.Children.Add(_navView);
        Content = shell;

        SetPaused(isPausedInitial);

        Loaded += (_, _) =>
        {
            if (!_navInitialized)
            {
                _navInitialized = true;
                NavigateToPage(_pendingNavTag);
            }
        };

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _liveTimer.Tick += (_, _) => OnLiveTimerTick();

        _diskTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _diskTimer.Tick += async (_, _) =>
        {
            await ReloadCountsAsync();
            await ReloadHeatmapAsync();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _ = ReloadCountsAsync();
                _ = ReloadHeatmapAsync();
                _liveTimer.Start();
                _diskTimer.Start();
            }
            else
            {
                _liveTimer.Stop();
                _diskTimer.Stop();
            }
        };

        Closing += (_, e) =>
        {
            if (!AllowClose)
            {
                e.Cancel = true;
                Hide();
            }
        };

        Closed += (_, _) => _settingsController?.CancelPendingUpdate();
    }

    public bool AllowClose { get; set; }

    public event Action? TogglePauseRequested;
    public event Action? OpenPracticeRequested;

    public void OpenUpdatesPage(
        UpdateCheckResult? preloaded = null,
        string? preloadedInstallerPath = null,
        bool autoCheckIfNull = false)
    {
        _settingsController?.ShowUpdateState(preloaded, preloadedInstallerPath, autoCheckIfNull);
        BringToFront(TagSettingsUpdates);
    }

    public void NavigateToPage(string pageTag)
    {
        _pendingNavTag = pageTag;
        if (!_navInitialized)
        {
            return;
        }

        Type targetType = pageTag switch
        {
            TagRanks => typeof(RanksNavPage),
            TagHistogram => typeof(HistogramNavPage),
            TagSettingsGeneral when _settingsController is not null => typeof(SettingsGeneralNavPage),
            TagSettingsDisplay when _settingsController is not null => typeof(SettingsDisplayNavPage),
            TagSettingsPrivacy when _settingsController is not null => typeof(SettingsPrivacyNavPage),
            TagSettingsUpdates when _settingsController is not null => typeof(SettingsUpdatesNavPage),
            _ => typeof(HeatmapNavPage),
        };

        _navView.Navigate(targetType);
    }

    public void SyncSettingsFromConfig(UserConfig config) => _settingsController?.SyncFromConfig(config);

    public void BringToFront() => BringToFront(null);

    public void BringToFront(string? pageTag)
    {
        if (!string.IsNullOrWhiteSpace(pageTag))
        {
            _pendingNavTag = pageTag;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!string.IsNullOrWhiteSpace(pageTag) && _navInitialized)
        {
            NavigateToPage(pageTag);
        }

        ForceForeground();

        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (IsVisible && !IsActive)
            {
                ForceForeground();
            }
        });
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (_isViewerMode)
        {
            _statusDot.Fill = DarkTheme.BlueBrush;
            _statusText.Text = "只读";
            _statusText.Foreground = DarkTheme.BlueBrush;
            _pauseFooterItem.Content = "升级后台";
            _pauseFooterItem.ToolTip = "升级后台";
            _pauseFooterItem.Icon = FluentThemeHost.CreateIcon("\uE74A");
        }
        else
        {
            Brush accent = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", DarkTheme.FluentAccentBrush);
            _statusDot.Fill = paused ? DarkTheme.FaintBrush : accent;
            _statusText.Text = paused ? "已暂停" : "录制中";
            _statusText.Foreground = paused ? DarkTheme.DimBrush : accent;
            string pauseText = paused ? "继续录制" : "暂停录制";
            _pauseFooterItem.Content = pauseText;
            _pauseFooterItem.ToolTip = pauseText;
            _pauseFooterItem.Icon = FluentThemeHost.CreateIcon(paused ? "\uE768" : "\uE769");
        }
    }

    public async Task ReloadCountsAsync()
    {
        if (_isLoading)
        {
            return;
        }

        _isLoading = true;
        try
        {
            TodayCountsSnapshot snap = await DesktopStatsService.LoadTodayCountsAsync(_eventsDir);
            ApplyCountsSnapshot(snap);
        }
        catch (Exception)
        {
        }
        finally
        {
            _isLoading = false;
        }
    }

    public async Task ReloadHeatmapAsync()
    {
        _heatmapLoadCts?.Cancel();
        _heatmapLoadCts?.Dispose();
        CancellationTokenSource cts = new();
        _heatmapLoadCts = cts;

        StatsRange requestedRange = _selectedRange;
        try
        {
            bool nowHas30 = KeyHeatmapService.GetHistorySpanDays(_eventsDir) > 7;
            if (nowHas30 != _has30DaysOption)
            {
                _has30DaysOption = nowHas30;
                RebuildRangeComboItems(_heatmapRangeCombo);
                RebuildRangeComboItems(_ranksRangeCombo);
                RebuildRangeComboItems(_histRangeCombo);
            }

            KeyHeatmapSnapshot snap = await KeyHeatmapService.LoadAsync(_eventsDir, requestedRange, cts.Token);
            if (!cts.IsCancellationRequested && requestedRange == _selectedRange)
            {
                _diskHeatmap = snap;
                RefreshActiveViews(force: true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    internal void ApplyCountsSnapshot(TodayCountsSnapshot snap)
    {
        _diskDay = snap.Day;
        _diskBaseTotal = snap.TotalKeystrokes;
        _telemetry.SeedFromTodayCount(snap.TotalKeystrokes, snap.MaxEventTs);
        RefreshTodayCount(force: true);
    }

    private UIElement BuildHeatmapPage()
    {
        WpfButton exportBtn = new()
        {
            Content = "导出 PNG",
            Icon = FluentThemeHost.CreateIcon("\uE74E", 14),
            Margin = new Thickness(8, 0, 0, 0),
        };
        exportBtn.Click += (_, _) => ExportHeatmapPng();

        DockPanel header = BuildPageHeader("键位热力图", _heatmapRangeCombo, _heatmapModeCombo, exportBtn);

        Grid metricsGrid = new();
        metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        CardControl tileHits = BuildMetricCard("\uE765", "击键数", _statHitsValue);
        CardControl tileError = BuildMetricCard("\uE783", "错误率", _statErrorRateValue);
        CardControl tileSpeed = BuildMetricCard("\uE916", "速度", _statSpeedValue);

        Grid.SetColumn(tileHits, 0);
        Grid.SetColumn(tileError, 2);
        Grid.SetColumn(tileSpeed, 4);
        metricsGrid.Children.Add(tileHits);
        metricsGrid.Children.Add(tileError);
        metricsGrid.Children.Add(tileSpeed);

        StackPanel stack = new()
        {
            MaxWidth = 960,
            Margin = new Thickness(36, 22, 36, 28),
        };
        stack.Children.Add(header);
        // 键盘直接铺展在页面上，严禁再套外层卡片边框
        stack.Children.Add(_keyboardHeatmap);
        stack.Children.Add(_inspectorTitleText);
        stack.Children.Add(metricsGrid);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack,
        };
    }

    private UIElement BuildRanksPage()
    {
        DockPanel header = BuildPageHeader("按键榜单", _ranksRangeCombo, _ranksCatCombo, _ranksSortBtn);

        StackPanel stack = new()
        {
            MaxWidth = 960,
            Margin = new Thickness(36, 22, 36, 28),
        };
        stack.Children.Add(header);
        stack.Children.Add(_leaderboard);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack,
        };
    }

    private UIElement BuildHistogramPage()
    {
        Grid grid = new()
        {
            MaxWidth = 960,
            Margin = new Thickness(36, 22, 36, 28),
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        DockPanel header = BuildPageHeader("频率直方图", _histRangeCombo);
        Grid.SetRow(header, 0);
        Grid.SetRow(_keyHistogram, 1);
        grid.Children.Add(header);
        grid.Children.Add(_keyHistogram);
        return grid;
    }

    private static DockPanel BuildPageHeader(string title, params UIElement[] rightControls)
    {
        DockPanel header = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 20) };
        header.Children.Add(FluentThemeHost.CreatePageTitle(title));

        StackPanel right = new()
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (UIElement ctrl in rightControls)
        {
            right.Children.Add(ctrl);
        }

        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        return header;
    }

    private static CardControl BuildMetricCard(string glyph, string label, WpfTextBlock valueBlock)
    {
        StackPanel body = new() { VerticalAlignment = VerticalAlignment.Center };
        body.Children.Add(new WpfTextBlock
        {
            Text = label,
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12,
            FontWeight = FontWeights.Normal,
            Foreground = FluentThemeHost.TextSecondary,
        });
        body.Children.Add(valueBlock);

        return new CardControl
        {
            Icon = FluentThemeHost.CreateIcon(glyph, 18),
            Header = body,
            Background = FluentThemeHost.CardCharcoal,
            BorderBrush = FluentThemeHost.CardStrokeSubtle,
            Padding = new Thickness(16, 13, 16, 13),
        };
    }

    private static NavigationViewItem CreateNavItem(string title, string glyph, string tag, Type pageType) => new()
    {
        Content = title,
        ToolTip = title,
        FontFamily = FluentThemeHost.CleanUiFont,
        FontWeight = FontWeights.Normal,
        Icon = FluentThemeHost.CreateIcon(glyph, 16),
        TargetPageTag = tag,
        TargetPageType = pageType,
        NavigationCacheMode = NavigationCacheMode.Enabled,
    };

    private ComboBox CreateRangeCombo()
    {
        ComboBox combo = new() { MinWidth = 104 };
        RebuildRangeComboItems(combo);
        combo.SelectionChanged += (_, _) =>
        {
            if (_syncingCombos)
            {
                return;
            }

            if (combo.SelectedItem is ComboBoxItem item && item.Tag is StatsRange range && range != _selectedRange)
            {
                SelectRange(range);
            }
        };
        return combo;
    }

    private void RebuildRangeComboItems(ComboBox combo)
    {
        _syncingCombos = true;
        try
        {
            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = "今日", Tag = StatsRange.Today });
            combo.Items.Add(new ComboBoxItem { Content = "近 7 天", Tag = StatsRange.Days7 });
            if (_has30DaysOption)
            {
                combo.Items.Add(new ComboBoxItem { Content = "近 30 天", Tag = StatsRange.Days30 });
            }

            combo.Items.Add(new ComboBoxItem { Content = "全部", Tag = StatsRange.All });

            int targetIdx = 1;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem ci && ci.Tag is StatsRange r && r == _selectedRange)
                {
                    targetIdx = i;
                    break;
                }
            }

            combo.SelectedIndex = targetIdx;
        }
        finally
        {
            _syncingCombos = false;
        }
    }

    private void SelectRange(StatsRange range)
    {
        _selectedRange = range;
        _syncingCombos = true;
        try
        {
            SelectComboRange(_heatmapRangeCombo, range);
            SelectComboRange(_ranksRangeCombo, range);
            SelectComboRange(_histRangeCombo, range);
        }
        finally
        {
            _syncingCombos = false;
        }

        _ = ReloadHeatmapAsync();
    }

    private static void SelectComboRange(ComboBox combo, StatsRange range)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && ci.Tag is StatsRange r && r == range)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private void UpdateRankSortButtonVisual()
    {
        _ranksSortBtn.Icon = FluentThemeHost.CreateIcon(_rankSortAscending ? "\uE74A" : "\uE74B", 13);
        _ranksSortBtn.ToolTip = _rankSortAscending
            ? "当前：从低到高（点击切换为从高到低）"
            : "当前：从高到低（点击切换为从低到高）";
    }

    private static WpfTextBlock CreateStatValueBlock(string initial) => new()
    {
        Text = initial,
        FontFamily = FluentThemeHost.CleanNumFont,
        FontSize = 18,
        FontWeight = FontWeights.SemiBold,
        Foreground = FluentThemeHost.TextPrimary,
        Margin = new Thickness(0, 3, 0, 0),
    };

    private void OnLiveTimerTick()
    {
        if (_isViewerMode)
        {
            _telemetry.PollTodayFile(_eventsDir);
        }

        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (today != _diskDay)
        {
            _diskDay = today;
            _diskBaseTotal = 0;
            _ = ReloadCountsAsync();
            _ = ReloadHeatmapAsync();
            RefreshTodayCount(force: true);
            return;
        }

        RefreshTodayCount(force: false);
        RefreshActiveViews(force: false);
    }

    private void RefreshTodayCount(bool force)
    {
        LiveTelemetrySnapshot live = _telemetry.Snapshot();
        long total = Math.Max(_diskBaseTotal, live.TodayKeystrokes);
        if (force || total != _lastRenderedTotal)
        {
            _todayCountText.Text = string.Create(CultureInfo.InvariantCulture, $"今日 {total:N0} 键");
            _lastRenderedTotal = total;
        }
    }

    private void RefreshActiveViews(bool force)
    {
        bool isAnalyticsPage = _activePageTag is TagHeatmap or TagRanks or TagHistogram;
        if (!isAnalyticsPage)
        {
            return;
        }

        KeyHeatmapSnapshot baseSnap = _diskHeatmap ?? new KeyHeatmapSnapshot
        {
            Range = _selectedRange,
            Today = DateOnly.FromDateTime(DateTime.Now),
        };

        KeyHeatmapSnapshot effective = baseSnap;
        int? activeVk = null;

        if (_selectedRange == StatsRange.Today)
        {
            (Dictionary<int, int> hitsDelta, Dictionary<int, int> missesDelta, int? liveActiveVk) =
                _telemetry.SnapshotKeyDeltas(baseSnap.MaxTodayEventTs);
            activeVk = liveActiveVk;

            int hash = ComputeDeltaHash(hitsDelta, missesDelta);
            if (!force && hash == _lastLiveDeltaHash)
            {
                if (_activePageTag == TagHeatmap && activeVk != _lastActiveVk)
                {
                    _lastActiveVk = activeVk;
                    _keyboardHeatmap.UpdateActiveKeyOnly(activeVk);
                }

                return;
            }

            _lastLiveDeltaHash = hash;
            _lastActiveVk = activeVk;
            effective = KeyHeatmapService.MergeLiveDelta(baseSnap, hitsDelta, missesDelta);
        }
        else if (!force)
        {
            return;
        }

        _lastDisplayedHeatmap = effective;

        switch (_activePageTag)
        {
            case TagHeatmap:
                _keyboardHeatmap.UpdateData(effective, _heatmapMode, activeVk);
                UpdateHeatmapInspectorCards();
                break;

            case TagRanks:
                _leaderboard.UpdateData(effective, _rankCategory, _rankSortAscending);
                break;

            case TagHistogram:
                _keyHistogram.UpdateData(effective);
                break;
        }
    }

    private void UpdateHeatmapInspectorCards()
    {
        KeyHeatmapSnapshot? snap = _lastDisplayedHeatmap ?? _diskHeatmap;
        int? targetVk = _inspectedHoverVk ?? _inspectedPinnedVk;

        if (snap is null || targetVk is null)
        {
            _inspectorTitleText.Text = "整体概览";
            _inspectorTitleText.Foreground = FluentThemeHost.TextPrimary;

            _statHitsValue.Text = (snap?.TotalHits ?? 0).ToString("N0", CultureInfo.InvariantCulture);
            _statErrorRateValue.Text = snap is not null && snap.TotalHits > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{snap.OverallMissRatio * 100:0.0}%")
                : "0.0%";
            _statSpeedValue.Text = snap is not null && snap.GlobalMedianIkiMs > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{12000.0 / snap.GlobalMedianIkiMs:0} WPM")
                : "—";
            return;
        }

        int vk = targetVk.Value;
        KeyboardKeyDef? def = KeyHeatmapService.AnsiLayout.FirstOrDefault(k => k.Vk == vk);
        _inspectorTitleText.Text = FormatInspectorKeyTitle(vk, def);
        _inspectorTitleText.Foreground = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", FluentThemeHost.TextPrimary);

        snap.ByVk.TryGetValue(vk, out KeyUsageMetric? m);
        bool isModifier = KeyTrace.Analysis.KeyCatalog.IsModifier(vk);

        if (m is null || m.Hits == 0)
        {
            _statHitsValue.Text = "0";
            _statErrorRateValue.Text = "—";
            _statSpeedValue.Text = "—";
            return;
        }

        _statHitsValue.Text = m.Hits.ToString("N0", CultureInfo.InvariantCulture);
        _statErrorRateValue.Text = isModifier
            ? "—"
            : string.Create(CultureInfo.InvariantCulture, $"{m.MissRatio * 100:0.00}%");
        _statSpeedValue.Text = isModifier || m.EstimatedWpm <= 0
            ? "—"
            : string.Create(CultureInfo.InvariantCulture, $"{m.EstimatedWpm:0} WPM");
    }

    private static string FormatInspectorKeyTitle(int vk, KeyboardKeyDef? def)
    {
        if (vk == 32) return "Space";
        if (def is not null && !string.IsNullOrEmpty(def.SecondaryLabel))
        {
            return $"{def.PrimaryLabel}  /  {def.SecondaryLabel}";
        }

        return vk switch
        {
            160 => "Left Shift",
            161 => "Right Shift",
            162 => "Left Ctrl",
            163 => "Right Ctrl",
            164 => "Left Alt",
            165 => "Right Alt",
            91 => "Left Win",
            92 => "Right Win",
            _ => def?.PrimaryLabel ?? KeyTrace.Analysis.KeyCatalog.Name(vk),
        };
    }

    private void ExportHeatmapPng()
    {
        KeyHeatmapSnapshot? snap = _lastDisplayedHeatmap ?? _diskHeatmap;
        if (snap is null)
        {
            return;
        }

        SaveFileDialog dlg = new()
        {
            Title = "导出 KeyTrace 热力图",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = ".png",
            FileName = string.Create(CultureInfo.InvariantCulture, $"KeyTrace-Heatmap-{snap.Today:yyyyMMdd}.png"),
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            KeyboardHeatmapControl.ExportCardPng(
                dlg.FileName,
                snap,
                _heatmapMode,
                FormatRangeLabel(_selectedRange),
                FormatModeLabel(_heatmapMode));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"导出图片失败：{ex.Message}", "KeyTrace", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private void ForceForeground()
    {
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.BringWindowToTop(hwnd);
            _ = NativeMethods.SetForegroundWindow(hwnd);
        }
    }

    private void RunInstallTaskScript()
    {
        string[] candidates =
        [
            System.IO.Path.Combine(AppContext.BaseDirectory, "scripts", "install-task.bat"),
            System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "scripts", "install-task.bat"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Project", "keytrace", "scripts", "install-task.bat"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "keytrace", "scripts", "install-task.bat"),
        ];

        string? script = candidates.FirstOrDefault(File.Exists);
        if (script is null)
        {
            _statusText.Text = "未找到安装脚本";
            _statusText.Foreground = DarkTheme.RedBrush;
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = script,
                Verb = "runas",
                UseShellExecute = true,
            });
            _statusText.Text = "已调起升级";
            _statusText.Foreground = DarkTheme.FluentAccentBrush;
        }
        catch (Exception)
        {
            _statusText.Text = "已取消升级";
            _statusText.Foreground = DarkTheme.DimBrush;
        }
    }

    private static string FormatRangeLabel(StatsRange range) => range switch
    {
        StatsRange.Today => "今日",
        StatsRange.Days7 => "近 7 天",
        StatsRange.Days30 => "近 30 天",
        _ => "全部",
    };

    private static string FormatModeLabel(HeatmapDisplayMode mode) => mode switch
    {
        HeatmapDisplayMode.Frequency => "击键数",
        HeatmapDisplayMode.MissRatio => "错误率",
        HeatmapDisplayMode.Latency => "速度",
        _ => "击键数",
    };

    private static int ComputeDeltaHash(Dictionary<int, int> hits, Dictionary<int, int> misses)
    {
        int h = hits.Count * 397 ^ misses.Count;
        foreach ((int k, int v) in hits)
        {
            h ^= (k * 31) ^ (v * 17);
        }

        foreach ((int k, int v) in misses)
        {
            h ^= (k * 131) ^ (v * 29);
        }

        return h;
    }
}
