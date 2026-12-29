using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using KeyTrace.Collect;
using KeyTrace.Control;
using KeyTrace.Updates;
using Wpf.Ui.Controls;
using WpfButton = Wpf.Ui.Controls.Button;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfTextBox = Wpf.Ui.Controls.TextBox;

namespace KeyTrace.Ui;

internal sealed record MainWindowSettingsBindings(
    UserConfig Config,
    string DataDirectory,
    bool InitialCaptureText,
    bool InitialEnableHotkey,
    Action<string> OnHudModeChanged,
    Action<bool> OnMiniHudExpandedChanged,
    Action<bool> OnHideLiveTextChanged,
    Action OnResetHudPosition,
    Action<bool> OnStartSilentOnBootChanged,
    Action<bool> OnEnableGlobalHotkeyChanged,
    Action<bool> OnOnlyRecordTextInputsChanged,
    Action<bool> OnCaptureTextChanged,
    Action<IReadOnlyList<string>> OnExclusionsChanged,
    Action<bool> OnAutoCheckUpdatesChanged,
    Action<bool> OnAutoDownloadUpdatesChanged,
    Action<UpdateCheckResult?> OnCheckUpdateNow,
    Action OnRestartNow);

/// <summary>
/// 将全部 4 个设置板块用原生 WPF-UI Windows 11 控件（CardControl / CardExpander / ToggleSwitch / ComboBox / InfoBar）
/// 构建为统一主窗口内的设置页面，颜色、Mica 材质与过渡动效与主窗口完全一致。
/// </summary>
internal sealed class IntegratedSettingsController
{
    private readonly MainWindowSettingsBindings _b;
    private readonly List<string> _exclusions;
    private readonly Dictionary<string, string> _friendlyNames = new(StringComparer.OrdinalIgnoreCase);

    private readonly ToggleSwitch _autoStartToggle;
    private readonly ToggleSwitch _silentBootToggle;
    private readonly ToggleSwitch _hotkeyToggle;

    private readonly ComboBox _hudModeCombo;
    private readonly ToggleSwitch _hudExpandedToggle;
    private readonly ToggleSwitch _hideLiveTextToggle;

    private readonly ToggleSwitch _onlyTextInputsToggle;
    private readonly ToggleSwitch _captureTextToggle;
    private readonly WpfTextBox _exclusionInput;
    private readonly WrapPanel _runningAppChips;
    private readonly WrapPanel _exclusionChips;

    private readonly ToggleSwitch _autoUpdateToggle;
    private readonly ToggleSwitch _autoDownloadUpdateToggle;

    private readonly InfoBar _restartInfoBarGeneral;
    private readonly InfoBar _restartInfoBarPrivacy;

    private bool _suppressEvents;

    public UIElement GeneralPage { get; }
    public UIElement DisplayPage { get; }
    public UIElement PrivacyPage { get; }
    public UIElement UpdatesPage { get; }

    public IntegratedSettingsController(MainWindowSettingsBindings bindings)
    {
        _b = bindings;
        _exclusions = [.. bindings.Config.ExtraExclusions];

        _restartInfoBarGeneral = CreateRestartInfoBar();
        _restartInfoBarPrivacy = CreateRestartInfoBar();

        // ---------- 1. 常规与启动 ----------
        _autoStartToggle = FluentThemeHost.CreateToggle(StartupManager.IsEnabled());
        _silentBootToggle = FluentThemeHost.CreateToggle(bindings.Config.StartSilentOnBoot);
        _hotkeyToggle = FluentThemeHost.CreateToggle(bindings.Config.EnableGlobalHotkey);

        _autoStartToggle.Checked += (_, _) =>
        {
            if (_suppressEvents) return;
            StartupManager.SetEnabled(true, _silentBootToggle.IsChecked == true);
            UpdateDependentStates();
        };
        _autoStartToggle.Unchecked += (_, _) =>
        {
            if (_suppressEvents) return;
            StartupManager.SetEnabled(false, false);
            UpdateDependentStates();
        };

        _silentBootToggle.Checked += (_, _) =>
        {
            if (_suppressEvents) return;
            _b.OnStartSilentOnBootChanged(true);
            if (_autoStartToggle.IsChecked == true)
            {
                StartupManager.SetEnabled(true, true);
            }
        };
        _silentBootToggle.Unchecked += (_, _) =>
        {
            if (_suppressEvents) return;
            _b.OnStartSilentOnBootChanged(false);
            if (_autoStartToggle.IsChecked == true)
            {
                StartupManager.SetEnabled(true, false);
            }
        };

        WireToggle(_hotkeyToggle, _b.OnEnableGlobalHotkeyChanged);

        GeneralPage = WrapPage(
            "常规与启动",
            _restartInfoBarGeneral,
            FluentThemeHost.CreateSettingCard("\uE7E8", "开机自动启动", "登录 Windows 后自动在后台启动 KeyTrace", _autoStartToggle),
            FluentThemeHost.CreateSettingCard("\uED1A", "开机静默启动到托盘", "开机自启时不弹出主窗口，可随时点击托盘图标唤醒", _silentBootToggle),
            FluentThemeHost.CreateSettingCard("\uE765", "全局暂停热键", "按下 Ctrl + Alt + P 可随时暂停或恢复录制（修改后需重启生效）", _hotkeyToggle));

        // ---------- 2. 状态显示 ----------
        _hudModeCombo = new ComboBox
        {
            MinWidth = 148,
            SelectedIndex = HudModeToIndex(bindings.Config.HudMode),
        };
        _hudModeCombo.Items.Add(new ComboBoxItem { Content = "桌面悬浮条", Tag = "floating" });
        _hudModeCombo.Items.Add(new ComboBoxItem { Content = "嵌入任务栏", Tag = "taskbar" });
        _hudModeCombo.Items.Add(new ComboBoxItem { Content = "仅托盘静默", Tag = "hidden" });
        _hudModeCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            if (_hudModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string mode)
            {
                _b.OnHudModeChanged(mode);
                UpdateDependentStates();
            }
        };

        _hudExpandedToggle = FluentThemeHost.CreateToggle(bindings.Config.MiniHudExpanded);
        _hideLiveTextToggle = FluentThemeHost.CreateToggle(bindings.Config.HideLiveText);
        WireToggle(_hudExpandedToggle, _b.OnMiniHudExpandedChanged);
        WireToggle(_hideLiveTextToggle, _b.OnHideLiveTextChanged);

        WpfButton resetPosBtn = new()
        {
            Content = "重置位置",
            Appearance = ControlAppearance.Secondary,
        };
        resetPosBtn.Click += (_, _) => _b.OnResetHudPosition();

        DisplayPage = WrapPage(
            "状态显示",
            FluentThemeHost.CreateSettingCard("\uE7F4", "状态条显示模式", "选择桌面悬浮条、任务栏内嵌条或仅在系统托盘静默运行", _hudModeCombo),
            FluentThemeHost.CreateSettingCard("\uE8A1", "展开悬浮条识别详情", "在桌面悬浮条实时展示当前识别字词与错键归因状态", _hudExpandedToggle),
            FluentThemeHost.CreateSettingCard("\uED1A", "隐藏识别明文", "录屏或共享屏幕时隐藏悬浮条中识别出的实时文字内容", _hideLiveTextToggle),
            FluentThemeHost.CreateSettingCard("\uE72C", "重置状态条位置", "将桌面悬浮条或任务栏偏移恢复到默认位置", resetPosBtn));

        // ---------- 3. 录制与隐私 ----------
        InfoBar privacyBanner = new()
        {
            Title = "零明文隐私架构",
            Message = "硬盘绝不保存任何打字原文，本机回环桥接仅向练习页输出脱敏键位统计，云端零上传。",
            Severity = InfoBarSeverity.Success,
            IsOpen = true,
            IsClosable = false,
            Margin = new Thickness(0, 0, 0, 12),
        };

        _onlyTextInputsToggle = FluentThemeHost.CreateToggle(bindings.Config.OnlyRecordTextInputs);
        _captureTextToggle = FluentThemeHost.CreateToggle(bindings.Config.CaptureText);
        WireToggle(_onlyTextInputsToggle, _b.OnOnlyRecordTextInputsChanged);
        WireToggle(_captureTextToggle, _b.OnCaptureTextChanged);

        _runningAppChips = new WrapPanel { Orientation = Orientation.Horizontal };
        _exclusionChips = new WrapPanel { Orientation = Orientation.Horizontal };
        _exclusionInput = new WpfTextBox
        {
            PlaceholderText = "输入进程名，如 wechat.exe",
            MinWidth = 220,
        };
        _exclusionInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                AddExclusionFromInput();
                e.Handled = true;
            }
        };

        WpfButton addExclBtn = new() { Content = "添加", Margin = new Thickness(8, 0, 0, 0) };
        addExclBtn.Click += (_, _) => AddExclusionFromInput();

        WpfButton browseExeBtn = new() { Content = "选择程序", Margin = new Thickness(8, 0, 0, 0) };
        browseExeBtn.Click += (_, _) => BrowseAndAddExclusion();

        WpfButton refreshAppsBtn = new() { Content = "刷新运行列表", Margin = new Thickness(8, 0, 0, 0) };
        refreshAppsBtn.Click += (_, _) => RenderRunningApps();

        StackPanel exclExpanderBody = new();

        DockPanel exclInputRow = new() { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(refreshAppsBtn, Dock.Right);
        DockPanel.SetDock(browseExeBtn, Dock.Right);
        DockPanel.SetDock(addExclBtn, Dock.Right);
        exclInputRow.Children.Add(refreshAppsBtn);
        exclInputRow.Children.Add(browseExeBtn);
        exclInputRow.Children.Add(addExclBtn);
        exclInputRow.Children.Add(_exclusionInput);
        exclExpanderBody.Children.Add(exclInputRow);

        exclExpanderBody.Children.Add(new WpfTextBlock
        {
            Text = "正在运行的应用（点击添加或取消排除）",
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12,
            Foreground = FluentThemeHost.TextSecondary,
            Margin = new Thickness(0, 0, 0, 6),
        });
        exclExpanderBody.Children.Add(new ScrollViewer
        {
            MaxHeight = 88,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 12),
            Content = _runningAppChips,
        });

        exclExpanderBody.Children.Add(new WpfTextBlock
        {
            Text = "已排除进程列表",
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12,
            Foreground = FluentThemeHost.TextSecondary,
            Margin = new Thickness(0, 0, 0, 6),
        });
        exclExpanderBody.Children.Add(_exclusionChips);

        CardExpander exclExpander = new()
        {
            Icon = FluentThemeHost.CreateIcon("\uE72E", 18),
            Header = BuildExpanderHeader("不监控的应用", "常见密码管理器已默认跳过，可点选下方运行中的应用或手动添加进程名"),
            Content = exclExpanderBody,
            Background = FluentThemeHost.CardCharcoal,
            BorderBrush = FluentThemeHost.CardStrokeSubtle,
            IsExpanded = true,
            Margin = new Thickness(0, 0, 0, 4),
        };

        WpfButton openDirBtn = new()
        {
            Content = "打开目录",
            Icon = FluentThemeHost.CreateIcon("\uE838", 14),
        };
        openDirBtn.Click += (_, _) => OpenDataDirectory(_b.DataDirectory);

        RenderRunningApps();
        RenderExclusionChips();

        PrivacyPage = WrapPage(
            "录制与隐私",
            _restartInfoBarPrivacy,
            privacyBanner,
            FluentThemeHost.CreateSettingCard("\uE8D2", "仅在文本输入框内录制", "过滤游戏、桌面与非文本窗口中的按键，非文本按键仅作频次统计", _onlyTextInputsToggle),
            FluentThemeHost.CreateSettingCard("\uE730", "内存实时识别错键与中英文", "仅在内存中归因错键，绝不落盘明文（修改后需重启生效）", _captureTextToggle),
            exclExpander,
            FluentThemeHost.CreateSettingCard("\uE8B7", "本地数据目录", _b.DataDirectory, openDirBtn));

        // ---------- 4. 版本与更新 ----------
        _autoUpdateToggle = FluentThemeHost.CreateToggle(bindings.Config.AutoCheckUpdates);
        _autoDownloadUpdateToggle = FluentThemeHost.CreateToggle(bindings.Config.AutoDownloadUpdates);

        _autoUpdateToggle.Checked += (_, _) =>
        {
            if (_suppressEvents) return;
            _b.OnAutoCheckUpdatesChanged(true);
            UpdateDependentStates();
        };
        _autoUpdateToggle.Unchecked += (_, _) =>
        {
            if (_suppressEvents) return;
            _b.OnAutoCheckUpdatesChanged(false);
            UpdateDependentStates();
        };
        WireToggle(_autoDownloadUpdateToggle, _b.OnAutoDownloadUpdatesChanged);

        WpfTextBlock versionSubtitle = new()
        {
            Text = UpdateService.GetDisplayVersionLabel(),
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12,
            Foreground = FluentThemeHost.TextSecondary,
            Margin = new Thickness(0, 2, 0, 0),
        };

        StackPanel changelogPanel = new() { Margin = new Thickness(2) };
        UpdateDialog.RenderChangelog(changelogPanel, remoteTag: null, remoteBody: null);

        WpfButton checkNowBtn = new()
        {
            Content = "检查更新",
            Appearance = ControlAppearance.Primary,
        };
        checkNowBtn.Click += async (_, _) =>
        {
            checkNowBtn.IsEnabled = false;
            versionSubtitle.Text = "正在检查最新版本…";
            try
            {
                UpdateCheckResult res = await UpdateService.CheckLatestAsync();
                if (res.ErrorMessage is not null)
                {
                    versionSubtitle.Text = res.ErrorMessage;
                }
                else if (res.HasUpdate && res.Latest is not null)
                {
                    versionSubtitle.Text = $"发现新版本 {res.Latest.TagName}";
                    UpdateDialog.RenderChangelog(changelogPanel, res.Latest.TagName, res.Latest.Body);
                    _b.OnCheckUpdateNow(res);
                }
                else
                {
                    versionSubtitle.Text = $"当前已是最新版本 {res.CurrentVersion}";
                    if (res.Latest is not null)
                    {
                        UpdateDialog.RenderChangelog(changelogPanel, res.Latest.TagName, res.Latest.Body);
                    }
                }
            }
            catch
            {
                versionSubtitle.Text = "检查更新失败，请稍后重试";
            }
            finally
            {
                checkNowBtn.IsEnabled = true;
            }
        };

        StackPanel versionHeader = new() { VerticalAlignment = VerticalAlignment.Center };
        versionHeader.Children.Add(new WpfTextBlock
        {
            Text = "当前版本",
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 14,
            FontWeight = FontWeights.Normal,
            Foreground = FluentThemeHost.TextPrimary,
        });
        versionHeader.Children.Add(versionSubtitle);

        CardControl versionCard = new()
        {
            Icon = FluentThemeHost.CreateIcon("\uE895", 18),
            Header = versionHeader,
            Content = checkNowBtn,
            Background = FluentThemeHost.CardCharcoal,
            BorderBrush = FluentThemeHost.CardStrokeSubtle,
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(16, 13, 16, 13),
        };

        CardExpander changelogExpander = new()
        {
            Icon = FluentThemeHost.CreateIcon("\uE81C", 18),
            Header = BuildExpanderHeader("更新日志", "查看近期版本变更记录"),
            Content = changelogPanel,
            Background = FluentThemeHost.CardCharcoal,
            BorderBrush = FluentThemeHost.CardStrokeSubtle,
            IsExpanded = true,
            Margin = new Thickness(0, 0, 0, 4),
        };

        UpdatesPage = WrapPage(
            "版本与更新",
            versionCard,
            FluentThemeHost.CreateSettingCard("\uE777", "每天自动检查新版本", "后台定期检测 GitHub Releases 是否有新版本", _autoUpdateToggle),
            FluentThemeHost.CreateSettingCard("\uE896", "自动静默下载更新包", "发现新版本后在后台完成下载并提示一键安装", _autoDownloadUpdateToggle),
            changelogExpander);

        UpdateDependentStates();
        UpdateRestartBanners();
    }

    public void SyncFromConfig(UserConfig config)
    {
        _suppressEvents = true;
        try
        {
            _autoStartToggle.IsChecked = StartupManager.IsEnabled();
            _silentBootToggle.IsChecked = config.StartSilentOnBoot;
            _hotkeyToggle.IsChecked = config.EnableGlobalHotkey;
            _hudModeCombo.SelectedIndex = HudModeToIndex(config.HudMode);
            _hudExpandedToggle.IsChecked = config.MiniHudExpanded;
            _hideLiveTextToggle.IsChecked = config.HideLiveText;
            _onlyTextInputsToggle.IsChecked = config.OnlyRecordTextInputs;
            _captureTextToggle.IsChecked = config.CaptureText;
            _autoUpdateToggle.IsChecked = config.AutoCheckUpdates;
            _autoDownloadUpdateToggle.IsChecked = config.AutoDownloadUpdates;
            UpdateDependentStates();
            UpdateRestartBanners();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private InfoBar CreateRestartInfoBar()
    {
        WpfButton restartBtn = new()
        {
            Content = "立即重启",
            Appearance = ControlAppearance.Primary,
            Margin = new Thickness(0, 6, 0, 2),
        };
        restartBtn.Click += (_, _) => _b.OnRestartNow();

        return new InfoBar
        {
            Title = "需要重启以应用更改",
            Message = "全局热键或内存识别开关已变更，重启后立即生效。",
            Severity = InfoBarSeverity.Warning,
            IsOpen = false,
            IsClosable = false,
            Content = restartBtn,
            Margin = new Thickness(0, 0, 0, 12),
        };
    }

    private static ScrollViewer WrapPage(string pageTitle, params UIElement[] items)
    {
        StackPanel stack = new()
        {
            MaxWidth = 960,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(36, 22, 36, 28),
        };

        WpfTextBlock titleBlock = FluentThemeHost.CreatePageTitle(pageTitle);
        titleBlock.Margin = new Thickness(0, 0, 0, 20);
        stack.Children.Add(titleBlock);

        foreach (UIElement item in items)
        {
            stack.Children.Add(item);
        }

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack,
        };
    }

    private static StackPanel BuildExpanderHeader(string title, string subtitle)
    {
        StackPanel sp = new() { VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new WpfTextBlock
        {
            Text = title,
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 14,
            FontWeight = FontWeights.Normal,
            Foreground = FluentThemeHost.TextPrimary,
        });
        sp.Children.Add(new WpfTextBlock
        {
            Text = subtitle,
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12,
            FontWeight = FontWeights.Normal,
            Foreground = FluentThemeHost.TextSecondary,
            Margin = new Thickness(0, 2, 0, 0),
        });
        return sp;
    }

    private void WireToggle(ToggleSwitch toggle, Action<bool> handler)
    {
        toggle.Checked += (_, _) =>
        {
            if (_suppressEvents) return;
            handler(true);
            UpdateRestartBanners();
        };
        toggle.Unchecked += (_, _) =>
        {
            if (_suppressEvents) return;
            handler(false);
            UpdateRestartBanners();
        };
    }

    private void UpdateDependentStates()
    {
        bool autoStart = _autoStartToggle.IsChecked == true;
        _silentBootToggle.IsEnabled = autoStart;

        bool isFloating = _hudModeCombo.SelectedIndex == 0;
        _hudExpandedToggle.IsEnabled = isFloating;
        _hideLiveTextToggle.IsEnabled = isFloating;

        bool autoUpdate = _autoUpdateToggle.IsChecked == true;
        _autoDownloadUpdateToggle.IsEnabled = autoUpdate;
    }

    private void UpdateRestartBanners()
    {
        bool needsRestart =
            (_captureTextToggle.IsChecked == true) != _b.InitialCaptureText ||
            (_hotkeyToggle.IsChecked == true) != _b.InitialEnableHotkey;
        _restartInfoBarGeneral.IsOpen = needsRestart;
        _restartInfoBarPrivacy.IsOpen = needsRestart;
    }

    private static int HudModeToIndex(string mode) => mode switch
    {
        "taskbar" => 1,
        "hidden" => 2,
        _ => 0,
    };

    private void AddExclusionFromInput()
    {
        string raw = _exclusionInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (raw.Contains('\\') || raw.Contains('/')) raw = Path.GetFileName(raw);
        if (!raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) raw += ".exe";

        AddExclusionExe(raw);
        _exclusionInput.Text = "";
    }

    private void AddExclusionExe(string exeName, string? friendlyName = null)
    {
        string clean = exeName.Trim();
        if (string.IsNullOrWhiteSpace(clean)) return;
        if (!string.IsNullOrWhiteSpace(friendlyName)) _friendlyNames[clean] = friendlyName.Trim();

        if (!_exclusions.Any(x => x.Equals(clean, StringComparison.OrdinalIgnoreCase)))
        {
            _exclusions.Add(clean);
            _b.OnExclusionsChanged([.. _exclusions]);
            RenderRunningApps();
            RenderExclusionChips();
        }
    }

    private void ToggleExclusionExe(string exeName, string? friendlyName = null)
    {
        if (!string.IsNullOrWhiteSpace(friendlyName)) _friendlyNames[exeName] = friendlyName.Trim();
        bool existed = _exclusions.RemoveAll(x => x.Equals(exeName, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!existed) _exclusions.Add(exeName);

        _b.OnExclusionsChanged([.. _exclusions]);
        RenderRunningApps();
        RenderExclusionChips();
    }

    private void BrowseAndAddExclusion()
    {
        OpenFileDialog dlg = new()
        {
            Title = "选择不监控的应用程序",
            Filter = "应用程序|*.exe|所有文件|*.*",
            CheckFileExists = true,
            DereferenceLinks = true,
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName)) return;

        string exeName = Path.GetFileName(dlg.FileName);
        if (string.IsNullOrWhiteSpace(exeName)) return;
        AddExclusionExe(exeName, TryGetFriendlyNameFromPath(dlg.FileName));
    }

    private void RenderRunningApps()
    {
        _runningAppChips.Children.Clear();
        List<(string Exe, string Label)> apps = EnumerateRunningDesktopApps();
        if (apps.Count == 0)
        {
            _runningAppChips.Children.Add(new WpfTextBlock
            {
                Text = "未检测到其他运行中的桌面窗口",
                FontSize = 12,
                Opacity = 0.55,
            });
            return;
        }

        foreach ((string exe, string label) in apps)
        {
            _friendlyNames[exe] = label;
            bool isExcluded = _exclusions.Any(x => x.Equals(exe, StringComparison.OrdinalIgnoreCase));
            string capturedExe = exe;
            string capturedLabel = label;

            WpfButton chip = new()
            {
                Content = isExcluded ? $"✓ {label}" : $"+ {label}",
                Appearance = isExcluded ? ControlAppearance.Primary : ControlAppearance.Secondary,
                FontSize = 12,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = $"进程名：{exe}",
            };
            chip.Click += (_, _) => ToggleExclusionExe(capturedExe, capturedLabel);
            _runningAppChips.Children.Add(chip);
        }
    }

    private void RenderExclusionChips()
    {
        _exclusionChips.Children.Clear();
        if (_exclusions.Count == 0)
        {
            _exclusionChips.Children.Add(new WpfTextBlock
            {
                Text = "暂未添加自定义排除应用",
                FontSize = 12,
                Opacity = 0.55,
            });
            return;
        }

        foreach (string exe in _exclusions)
        {
            string captured = exe;
            string display = _friendlyNames.TryGetValue(captured, out string? name) &&
                !name.Equals(Path.GetFileNameWithoutExtension(captured), StringComparison.OrdinalIgnoreCase)
                ? $"{name} · {captured}"
                : captured;

            WpfButton chip = new()
            {
                Content = $"{display}  ×",
                Appearance = ControlAppearance.Secondary,
                FontSize = 12,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
            };
            chip.Click += (_, _) =>
            {
                _exclusions.RemoveAll(x => x.Equals(captured, StringComparison.OrdinalIgnoreCase));
                _b.OnExclusionsChanged([.. _exclusions]);
                RenderRunningApps();
                RenderExclusionChips();
            };
            _exclusionChips.Children.Add(chip);
        }
    }

    private static List<(string Exe, string Label)> EnumerateRunningDesktopApps()
    {
        Dictionary<string, string> seen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> skip = new(StringComparer.OrdinalIgnoreCase)
        {
            "keytrace.exe",
            "explorer.exe",
            "ApplicationFrameHost.exe",
            "TextInputHost.exe",
            "SystemSettings.exe",
            "ShellExperienceHost.exe",
            "SearchHost.exe",
        };

        try
        {
            foreach (Process proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(proc.MainWindowTitle))
                    {
                        continue;
                    }

                    string exe = proc.ProcessName + ".exe";
                    if (skip.Contains(exe) || seen.ContainsKey(exe)) continue;

                    string? friendly = null;
                    try
                    {
                        string? path = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(path)) friendly = TryGetFriendlyNameFromPath(path);
                    }
                    catch
                    {
                    }

                    seen[exe] = string.IsNullOrWhiteSpace(friendly) ? proc.ProcessName : friendly;
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
        }

        return [.. seen
            .OrderBy(kv => kv.Value, StringComparer.CurrentCultureIgnoreCase)
            .Select(kv => (kv.Key, kv.Value))];
    }

    private static string? TryGetFriendlyNameFromPath(string path)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            string? desc = info.FileDescription?.Trim();
            if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 24) return desc;
            string? prod = info.ProductName?.Trim();
            if (!string.IsNullOrWhiteSpace(prod) && prod.Length <= 24) return prod;
        }
        catch
        {
        }

        return null;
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
        }
    }
}
