using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KeyTrace.Collect;
using KeyTrace.Control;
using KeyTrace.Updates;

namespace KeyTrace.Ui;

/// <summary>
/// 4 板块统一设置窗口：常规与启动、状态显示、录制与隐私、版本与更新。
/// 全页无括号文案；修改需重启项时底部自动出现「立即重启」按钮。
/// </summary>
internal sealed class SettingsDialog : Window
{
    private readonly Button[] _navButtons;
    private readonly UIElement[] _tabPanels;

    private readonly CheckBox _autoStartCheck;
    private readonly CheckBox _silentBootCheck;
    private readonly CheckBox _hotkeyCheck;

    private readonly Button _modeFloatingBtn;
    private readonly Button _modeTaskbarBtn;
    private readonly Button _modeHiddenBtn;
    private readonly CheckBox _hudExpandedCheck;
    private readonly CheckBox _hideLiveTextCheck;

    private readonly CheckBox _onlyTextInputsCheck;
    private readonly CheckBox _captureTextCheck;
    private readonly TextBox _exclusionInput;
    private readonly WrapPanel _exclusionChips;

    private readonly CheckBox _autoUpdateCheck;

    private readonly TextBlock _footerInfoText;
    private readonly Button _restartBtn;

    private readonly bool _initialCaptureText;
    private readonly bool _initialEnableHotkey;
    private readonly List<string> _exclusions;
    private readonly Action<IReadOnlyList<string>> _onExclusionsChanged;
    private string _currentMode;
    private int _activeTab;
    private bool _suppressEvents;

    public SettingsDialog(
        UserConfig config,
        string dataDirectory,
        bool initialCaptureText,
        bool initialEnableHotkey,
        Action<string> onHudModeChanged,
        Action<bool> onMiniHudExpandedChanged,
        Action<bool> onHideLiveTextChanged,
        Action onResetHudPosition,
        Action<bool> onStartSilentOnBootChanged,
        Action<bool> onEnableGlobalHotkeyChanged,
        Action<bool> onOnlyRecordTextInputsChanged,
        Action<bool> onCaptureTextChanged,
        Action<IReadOnlyList<string>> onExclusionsChanged,
        Action<bool> onAutoCheckUpdatesChanged,
        Action onCheckUpdateNow,
        Action onRestartNow)
    {
        _initialCaptureText = initialCaptureText;
        _initialEnableHotkey = initialEnableHotkey;
        _currentMode = config.HudMode;
        _exclusions = [.. config.ExtraExclusions];
        _onExclusionsChanged = onExclusionsChanged;

        Title = "KeyTrace 设置";
        Width = 600;
        Height = 430;
        MinWidth = 560;
        MinHeight = 390;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (AppIcons.LoadWindowIcon() is ImageSource appIcon)
        {
            Icon = appIcon;
        }

        DarkTheme.ApplyDarkTitleBar(this);
        DarkTheme.ApplyWindowResources(this);

        // ---------- Tab 0: 常规与启动 ----------
        bool autoStartOn = StartupManager.IsEnabled();
        _autoStartCheck = new CheckBox
        {
            Content = "开机自动启动",
            IsChecked = autoStartOn,
            Margin = new Thickness(0, 0, 0, 12),
        };
        _silentBootCheck = new CheckBox
        {
            Content = "开机静默启动到托盘",
            IsChecked = config.StartSilentOnBoot,
            Margin = new Thickness(0, 0, 0, 12),
        };
        _hotkeyCheck = new CheckBox
        {
            Content = "启用全局暂停热键 Ctrl + Alt + P",
            IsChecked = config.EnableGlobalHotkey,
        };

        _autoStartCheck.Checked += (_, _) =>
        {
            if (!_suppressEvents)
            {
                StartupManager.SetEnabled(true, _silentBootCheck.IsChecked == true);
                UpdateSubToggleStates();
            }
        };
        _autoStartCheck.Unchecked += (_, _) =>
        {
            if (!_suppressEvents)
            {
                StartupManager.SetEnabled(false, false);
                UpdateSubToggleStates();
            }
        };
        _silentBootCheck.Checked += (_, _) =>
        {
            if (!_suppressEvents)
            {
                onStartSilentOnBootChanged(true);
                if (_autoStartCheck.IsChecked == true)
                {
                    StartupManager.SetEnabled(true, true);
                }
            }
        };
        _silentBootCheck.Unchecked += (_, _) =>
        {
            if (!_suppressEvents)
            {
                onStartSilentOnBootChanged(false);
                if (_autoStartCheck.IsChecked == true)
                {
                    StartupManager.SetEnabled(true, false);
                }
            }
        };

        WireCheck(_hotkeyCheck, onEnableGlobalHotkeyChanged);

        StackPanel generalPanel = new();
        generalPanel.Children.Add(SectionTitle("常规与启动"));
        generalPanel.Children.Add(DarkTheme.CreateCard(BuildStack(_autoStartCheck, _silentBootCheck, _hotkeyCheck), new Thickness(16, 14, 16, 14)));

        // ---------- Tab 1: 状态显示 ----------
        _modeFloatingBtn = DarkTheme.CreatePillButton("桌面悬浮条", active: _currentMode == "floating");
        _modeTaskbarBtn = DarkTheme.CreatePillButton("嵌入任务栏", active: _currentMode == "taskbar");
        _modeHiddenBtn = DarkTheme.CreatePillButton("仅托盘静默", active: _currentMode == "hidden");
        _modeFloatingBtn.Margin = new Thickness(0, 0, 6, 0);
        _modeTaskbarBtn.Margin = new Thickness(0, 0, 6, 0);

        void SelectMode(string mode)
        {
            if (_suppressEvents || _currentMode == mode)
            {
                return;
            }

            _currentMode = mode;
            UpdateModeVisuals();
            onHudModeChanged(mode);
        }

        _modeFloatingBtn.Click += (_, _) => SelectMode("floating");
        _modeTaskbarBtn.Click += (_, _) => SelectMode("taskbar");
        _modeHiddenBtn.Click += (_, _) => SelectMode("hidden");

        Grid modeGrid = new() { Margin = new Thickness(0, 0, 0, 14) };
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_modeFloatingBtn, 0);
        Grid.SetColumn(_modeTaskbarBtn, 1);
        Grid.SetColumn(_modeHiddenBtn, 2);
        modeGrid.Children.Add(_modeFloatingBtn);
        modeGrid.Children.Add(_modeTaskbarBtn);
        modeGrid.Children.Add(_modeHiddenBtn);

        _hudExpandedCheck = new CheckBox
        {
            Content = "展开悬浮条识别详情",
            IsChecked = config.MiniHudExpanded,
            Margin = new Thickness(0, 0, 0, 10),
        };
        _hideLiveTextCheck = new CheckBox
        {
            Content = "隐藏识别明文",
            IsChecked = config.HideLiveText,
            Margin = new Thickness(0, 0, 0, 14),
        };
        WireCheck(_hudExpandedCheck, onMiniHudExpandedChanged);
        WireCheck(_hideLiveTextCheck, onHideLiveTextChanged);

        Button resetPosBtn = DarkTheme.CreateButton("重置显示位置", primary: false, compact: true);
        resetPosBtn.Padding = new Thickness(12, 5, 12, 5);
        resetPosBtn.HorizontalAlignment = HorizontalAlignment.Left;
        resetPosBtn.Click += (_, _) => onResetHudPosition();

        StackPanel displayPanel = new();
        displayPanel.Children.Add(SectionTitle("状态显示"));
        displayPanel.Children.Add(DarkTheme.CreateCard(
            BuildStack(modeGrid, _hudExpandedCheck, _hideLiveTextCheck, resetPosBtn),
            new Thickness(16, 14, 16, 14)));

        // ---------- Tab 2: 录制与隐私 ----------
        _onlyTextInputsCheck = new CheckBox
        {
            Content = "仅在文本输入框内录制",
            IsChecked = config.OnlyRecordTextInputs,
            Margin = new Thickness(0, 0, 0, 10),
        };
        WireCheck(_onlyTextInputsCheck, onOnlyRecordTextInputsChanged);

        _captureTextCheck = new CheckBox
        {
            Content = "采集文本上下文用于错键归因",
            IsChecked = config.CaptureText,
        };
        WireCheck(_captureTextCheck, onCaptureTextChanged);

        TextBlock exclTitle = new()
        {
            Text = "不监控的应用",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.TextBrush,
            Margin = new Thickness(0, 0, 0, 6),
        };
        TextBlock exclHint = new()
        {
            Text = "常见密码管理器已默认自动跳过，此处可额外添加进程名如 wechat.exe",
            FontSize = 11.5,
            Foreground = DarkTheme.DimBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };

        _exclusionInput = new TextBox
        {
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
        };
        Button addExclBtn = DarkTheme.CreateButton("添加", primary: false, compact: true);
        addExclBtn.Padding = new Thickness(12, 4, 12, 4);
        addExclBtn.Margin = new Thickness(6, 0, 0, 0);
        addExclBtn.Click += (_, _) => AddExclusionFromInput();
        _exclusionInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                AddExclusionFromInput();
                e.Handled = true;
            }
        };

        DockPanel exclInputRow = new() { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(addExclBtn, Dock.Right);
        exclInputRow.Children.Add(addExclBtn);
        exclInputRow.Children.Add(_exclusionInput);

        _exclusionChips = new WrapPanel { Orientation = Orientation.Horizontal };
        RenderExclusionChips();

        DockPanel dataRow = new();
        Button openDirBtn = DarkTheme.CreateButton("打开数据目录", primary: false, compact: true);
        openDirBtn.Padding = new Thickness(10, 4, 10, 4);
        openDirBtn.Click += (_, _) => OpenDataDirectory(dataDirectory);
        DockPanel.SetDock(openDirBtn, Dock.Right);
        dataRow.Children.Add(openDirBtn);
        dataRow.Children.Add(new TextBlock
        {
            Text = dataDirectory,
            FontFamily = DarkTheme.MonoFont,
            FontSize = 11.5,
            Foreground = DarkTheme.DimBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });

        StackPanel privacyPanel = new();
        privacyPanel.Children.Add(SectionTitle("录制与隐私"));
        Border captureCard = DarkTheme.CreateCard(
            BuildStack(_onlyTextInputsCheck, _captureTextCheck),
            new Thickness(16, 12, 16, 12));
        captureCard.Margin = new Thickness(0, 0, 0, 10);
        privacyPanel.Children.Add(captureCard);

        Border exclCard = DarkTheme.CreateCard(
            BuildStack(exclTitle, exclHint, exclInputRow, _exclusionChips),
            new Thickness(16, 12, 16, 12));
        exclCard.Margin = new Thickness(0, 0, 0, 10);
        privacyPanel.Children.Add(exclCard);

        privacyPanel.Children.Add(DarkTheme.CreateCard(dataRow, new Thickness(16, 10, 16, 10)));

        // ---------- Tab 3: 版本与更新 ----------
        _autoUpdateCheck = new CheckBox
        {
            Content = "每天自动检查新版本",
            IsChecked = config.AutoCheckUpdates,
            Margin = new Thickness(0, 0, 0, 12),
        };
        WireCheck(_autoUpdateCheck, onAutoCheckUpdatesChanged);

        TextBlock updateStatusText = new()
        {
            Text = UpdateService.GetDisplayVersionLabel(),
            FontFamily = DarkTheme.UiFont,
            FontSize = 12,
            Foreground = DarkTheme.DimBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };

        StackPanel changelogPanel = new() { Margin = new Thickness(2) };
        UpdateDialog.RenderChangelog(changelogPanel, remoteTag: null, remoteBody: null);

        Button checkNowBtn = DarkTheme.CreateButton("立即检查更新", primary: false, compact: true);
        checkNowBtn.Padding = new Thickness(12, 5, 12, 5);
        checkNowBtn.Click += async (_, _) =>
        {
            checkNowBtn.IsEnabled = false;
            updateStatusText.Text = "正在检查最新版本…";
            updateStatusText.Foreground = DarkTheme.DimBrush;
            try
            {
                UpdateCheckResult res = await UpdateService.CheckLatestAsync();
                if (res.ErrorMessage is not null)
                {
                    updateStatusText.Text = res.ErrorMessage;
                    updateStatusText.Foreground = DarkTheme.AmberBrush;
                }
                else if (res.HasUpdate && res.Latest is not null)
                {
                    updateStatusText.Text = $"发现新版本 {res.Latest.TagName}";
                    updateStatusText.Foreground = DarkTheme.GreenBrush;
                    UpdateDialog.RenderChangelog(changelogPanel, res.Latest.TagName, res.Latest.Body);
                    onCheckUpdateNow();
                }
                else
                {
                    updateStatusText.Text = $"当前已是最新版本 {res.CurrentVersion}";
                    updateStatusText.Foreground = DarkTheme.GreenBrush;
                    if (res.Latest is not null)
                    {
                        UpdateDialog.RenderChangelog(changelogPanel, res.Latest.TagName, res.Latest.Body);
                    }
                }
            }
            catch
            {
                updateStatusText.Text = "检查更新失败，请稍后重试";
                updateStatusText.Foreground = DarkTheme.AmberBrush;
            }
            finally
            {
                checkNowBtn.IsEnabled = true;
            }
        };

        DockPanel checkRow = new();
        DockPanel.SetDock(checkNowBtn, Dock.Left);
        checkRow.Children.Add(checkNowBtn);
        checkRow.Children.Add(updateStatusText);

        ScrollViewer changelogScroll = new()
        {
            MaxHeight = 165,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = changelogPanel,
        };

        StackPanel updatePanel = new();
        updatePanel.Children.Add(SectionTitle("版本与更新"));
        Border updateCtrlCard = DarkTheme.CreateCard(
            BuildStack(_autoUpdateCheck, checkRow),
            new Thickness(16, 12, 16, 12));
        updateCtrlCard.Margin = new Thickness(0, 0, 0, 10);
        updatePanel.Children.Add(updateCtrlCard);

        StackPanel logCardBody = new();
        logCardBody.Children.Add(new TextBlock
        {
            Text = "更新日志",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.TextBrush,
            Margin = new Thickness(0, 0, 0, 8),
        });
        logCardBody.Children.Add(changelogScroll);
        updatePanel.Children.Add(DarkTheme.CreateCard(logCardBody, new Thickness(16, 12, 10, 12)));

        // ---------- Left Navigation ----------
        _tabPanels = [generalPanel, displayPanel, privacyPanel, updatePanel];
        string[] navTitles = ["常规与启动", "状态显示", "录制与隐私", "版本与更新"];
        _navButtons = new Button[navTitles.Length];

        StackPanel navStack = new() { Margin = new Thickness(0, 0, 14, 0) };
        for (int i = 0; i < navTitles.Length; i++)
        {
            int idx = i;
            Button navBtn = DarkTheme.CreatePillButton(navTitles[i], active: i == 0);
            navBtn.HorizontalContentAlignment = HorizontalAlignment.Left;
            navBtn.Padding = new Thickness(12, 8, 12, 8);
            navBtn.Margin = new Thickness(0, 0, 0, 6);
            navBtn.Click += (_, _) => SwitchTab(idx);
            _navButtons[i] = navBtn;
            navStack.Children.Add(navBtn);
        }

        Grid contentHost = new();
        foreach (UIElement panel in _tabPanels)
        {
            ScrollViewer sv = new()
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Content = panel,
            };
            contentHost.Children.Add(sv);
        }

        Grid bodyGrid = new();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(navStack, 0);
        Grid.SetColumn(contentHost, 1);
        bodyGrid.Children.Add(navStack);
        bodyGrid.Children.Add(contentHost);

        // ---------- Shared Footer ----------
        _footerInfoText = new TextBlock
        {
            Text = UpdateService.GetDisplayVersionLabel(),
            FontFamily = DarkTheme.MonoFont,
            FontSize = 11.5,
            Foreground = DarkTheme.DimBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _restartBtn = DarkTheme.CreateButton("立即重启", primary: true, compact: true);
        _restartBtn.Padding = new Thickness(14, 5, 14, 5);
        _restartBtn.Margin = new Thickness(0, 0, 8, 0);
        _restartBtn.Visibility = Visibility.Collapsed;
        _restartBtn.Click += (_, _) =>
        {
            Close();
            onRestartNow();
        };

        Button closeBtn = DarkTheme.CreateButton("完成", primary: false, compact: true);
        closeBtn.Padding = new Thickness(16, 5, 16, 5);
        closeBtn.Click += (_, _) => Close();

        StackPanel rightBtns = new() { Orientation = Orientation.Horizontal };
        rightBtns.Children.Add(_restartBtn);
        rightBtns.Children.Add(closeBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        DockPanel footer = new() { Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(rightBtns);
        footer.Children.Add(_footerInfoText);

        DockPanel root = new() { Margin = new Thickness(16, 14, 16, 14) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(bodyGrid);

        Content = root;

        SwitchTab(0);
        UpdateSubToggleStates();
        UpdateModeVisuals();
        UpdateRestartVisibility();
    }

    public void SyncFromConfig(UserConfig config)
    {
        _suppressEvents = true;
        try
        {
            _currentMode = config.HudMode;
            _autoStartCheck.IsChecked = StartupManager.IsEnabled();
            _silentBootCheck.IsChecked = config.StartSilentOnBoot;
            _hotkeyCheck.IsChecked = config.EnableGlobalHotkey;
            _hudExpandedCheck.IsChecked = config.MiniHudExpanded;
            _hideLiveTextCheck.IsChecked = config.HideLiveText;
            _autoUpdateCheck.IsChecked = config.AutoCheckUpdates;
            _onlyTextInputsCheck.IsChecked = config.OnlyRecordTextInputs;
            _captureTextCheck.IsChecked = config.CaptureText;
            UpdateSubToggleStates();
            UpdateModeVisuals();
            UpdateRestartVisibility();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void SwitchTab(int index)
    {
        _activeTab = index;
        for (int i = 0; i < _navButtons.Length; i++)
        {
            DarkTheme.SetPillActive(_navButtons[i], i == index);
        }

        if (Content is DockPanel root && root.Children[1] is Grid body && body.Children[1] is Grid host)
        {
            for (int i = 0; i < host.Children.Count; i++)
            {
                host.Children[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void WireCheck(CheckBox cb, Action<bool> handler)
    {
        cb.Checked += (_, _) =>
        {
            if (!_suppressEvents)
            {
                handler(true);
                UpdateRestartVisibility();
            }
        };
        cb.Unchecked += (_, _) =>
        {
            if (!_suppressEvents)
            {
                handler(false);
                UpdateRestartVisibility();
            }
        };
    }

    private void UpdateSubToggleStates()
    {
        bool autoStart = _autoStartCheck.IsChecked == true;
        _silentBootCheck.IsEnabled = autoStart;
        _silentBootCheck.Opacity = autoStart ? 1.0 : 0.45;
    }

    private void UpdateModeVisuals()
    {
        DarkTheme.SetPillActive(_modeFloatingBtn, _currentMode == "floating");
        DarkTheme.SetPillActive(_modeTaskbarBtn, _currentMode == "taskbar");
        DarkTheme.SetPillActive(_modeHiddenBtn, _currentMode == "hidden");

        bool isFloating = _currentMode == "floating";
        _hudExpandedCheck.IsEnabled = isFloating;
        _hideLiveTextCheck.IsEnabled = isFloating;
        _hudExpandedCheck.Opacity = isFloating ? 1.0 : 0.45;
        _hideLiveTextCheck.Opacity = isFloating ? 1.0 : 0.45;
    }

    private void UpdateRestartVisibility()
    {
        bool needsRestart =
            (_captureTextCheck.IsChecked == true) != _initialCaptureText ||
            (_hotkeyCheck.IsChecked == true) != _initialEnableHotkey;

        _restartBtn.Visibility = needsRestart ? Visibility.Visible : Visibility.Collapsed;
        if (needsRestart)
        {
            _footerInfoText.Text = "有设置需要重启后生效";
            _footerInfoText.Foreground = DarkTheme.AmberBrush;
            _footerInfoText.FontFamily = DarkTheme.UiFont;
        }
        else
        {
            _footerInfoText.Text = UpdateService.GetDisplayVersionLabel();
            _footerInfoText.Foreground = DarkTheme.DimBrush;
            _footerInfoText.FontFamily = DarkTheme.MonoFont;
        }
    }

    private void AddExclusionFromInput()
    {
        string raw = _exclusionInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (!_exclusions.Any(x => x.Equals(raw, StringComparison.OrdinalIgnoreCase)))
        {
            _exclusions.Add(raw);
            _onExclusionsChanged([.. _exclusions]);
            RenderExclusionChips();
        }

        _exclusionInput.Text = "";
    }

    private void RenderExclusionChips()
    {
        _exclusionChips.Children.Clear();
        if (_exclusions.Count == 0)
        {
            _exclusionChips.Children.Add(new TextBlock
            {
                Text = "暂未添加自定义排除应用",
                FontSize = 11.5,
                Foreground = DarkTheme.FaintBrush,
            });
            return;
        }

        foreach (string exe in _exclusions)
        {
            string captured = exe;
            StackPanel chipRow = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            chipRow.Children.Add(new TextBlock
            {
                Text = captured,
                FontFamily = DarkTheme.MonoFont,
                FontSize = 11.5,
                Foreground = DarkTheme.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            TextBlock removeBtn = new()
            {
                Text = " ×",
                FontSize = 12.5,
                Foreground = DarkTheme.DimBrush,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            removeBtn.MouseLeftButtonUp += (_, _) =>
            {
                _exclusions.RemoveAll(x => x.Equals(captured, StringComparison.OrdinalIgnoreCase));
                _onExclusionsChanged([.. _exclusions]);
                RenderExclusionChips();
            };
            chipRow.Children.Add(removeBtn);

            _exclusionChips.Children.Add(new Border
            {
                Background = DarkTheme.ElevatedBrush,
                BorderBrush = DarkTheme.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Child = chipRow,
            });
        }
    }

    private static void OpenDataDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors
        }
    }

    private static StackPanel BuildStack(params UIElement[] items)
    {
        StackPanel sp = new();
        foreach (UIElement item in items)
        {
            sp.Children.Add(item);
        }

        return sp;
    }

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Foreground = DarkTheme.TextBrush,
        Margin = new Thickness(0, 0, 0, 10),
    };
}
