using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KeyTrace.Collect;
using KeyTrace.Updates;

namespace KeyTrace.Ui;

/// <summary>
/// 统一设置窗口：集中管理桌面悬浮条、识别详情/隐私明文、自动检查更新与文本采集设置。
/// 所有开关即时生效并写入 <c>config.json</c>。
/// </summary>
internal sealed class SettingsDialog : Window
{
    private readonly CheckBox _showHudCheck;
    private readonly CheckBox _hudExpandedCheck;
    private readonly CheckBox _hideLiveTextCheck;
    private readonly CheckBox _autoUpdateCheck;
    private readonly CheckBox _captureTextCheck;
    private bool _suppressEvents;

    public SettingsDialog(
        UserConfig config,
        Action<bool> onShowMiniHudChanged,
        Action<bool> onMiniHudExpandedChanged,
        Action<bool> onHideLiveTextChanged,
        Action<bool> onAutoCheckUpdatesChanged,
        Action<bool> onCaptureTextChanged,
        Action onCheckUpdateNow)
    {
        Title = "KeyTrace 设置";
        Width = 430;
        Height = 408;
        MinWidth = 400;
        MinHeight = 360;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (AppIcons.LoadWindowIcon() is ImageSource appIcon)
        {
            Icon = appIcon;
        }

        DarkTheme.ApplyDarkTitleBar(this);
        DarkTheme.ApplyWindowResources(this);

        _showHudCheck = new CheckBox
        {
            Content = "显示桌面悬浮条（实时显示击键速度与错键归因）",
            IsChecked = config.ShowMiniHud,
            Margin = new Thickness(0, 0, 0, 10),
        };
        _hudExpandedCheck = new CheckBox
        {
            Content = "展开悬浮条识别详情（显示字词与诊断标签）",
            IsChecked = config.MiniHudExpanded,
            Margin = new Thickness(0, 0, 0, 10),
        };
        _hideLiveTextCheck = new CheckBox
        {
            Content = "隐藏识别明文（隐私模式，仅显示诊断结果）",
            IsChecked = config.HideLiveText,
        };

        _autoUpdateCheck = new CheckBox
        {
            Content = "启动时自动检查新版本（有更新时弹窗提醒）",
            IsChecked = config.AutoCheckUpdates,
            Margin = new Thickness(0, 0, 0, 10),
        };

        Button checkNowBtn = DarkTheme.CreateButton("立即检查更新", primary: false, compact: true);
        checkNowBtn.Padding = new Thickness(10, 4, 10, 4);
        checkNowBtn.HorizontalAlignment = HorizontalAlignment.Left;
        checkNowBtn.Click += (_, _) => onCheckUpdateNow();

        _captureTextCheck = new CheckBox
        {
            Content = "采集文本上下文用于错键归因（需重启生效）",
            IsChecked = config.CaptureText,
        };

        void Wire(CheckBox cb, Action<bool> handler)
        {
            cb.Checked += (_, _) =>
            {
                if (!_suppressEvents)
                {
                    handler(true);
                    UpdateSubToggleEnabled();
                }
            };
            cb.Unchecked += (_, _) =>
            {
                if (!_suppressEvents)
                {
                    handler(false);
                    UpdateSubToggleEnabled();
                }
            };
        }

        Wire(_showHudCheck, onShowMiniHudChanged);
        Wire(_hudExpandedCheck, onMiniHudExpandedChanged);
        Wire(_hideLiveTextCheck, onHideLiveTextChanged);
        Wire(_autoUpdateCheck, onAutoCheckUpdatesChanged);
        Wire(_captureTextCheck, onCaptureTextChanged);

        UpdateSubToggleEnabled();

        StackPanel hudBody = new();
        hudBody.Children.Add(SectionTitle("桌面悬浮条"));
        hudBody.Children.Add(_showHudCheck);
        hudBody.Children.Add(_hudExpandedCheck);
        hudBody.Children.Add(_hideLiveTextCheck);

        StackPanel updateBody = new();
        updateBody.Children.Add(SectionTitle("版本与更新"));
        updateBody.Children.Add(_autoUpdateCheck);
        updateBody.Children.Add(checkNowBtn);

        StackPanel privacyBody = new();
        privacyBody.Children.Add(SectionTitle("录制与隐私"));
        privacyBody.Children.Add(_captureTextCheck);

        StackPanel cards = new();
        Border hudCard = DarkTheme.CreateCard(hudBody, new Thickness(14, 12, 14, 12));
        hudCard.Margin = new Thickness(0, 0, 0, 10);
        cards.Children.Add(hudCard);

        Border updateCard = DarkTheme.CreateCard(updateBody, new Thickness(14, 12, 14, 12));
        updateCard.Margin = new Thickness(0, 0, 0, 10);
        cards.Children.Add(updateCard);

        Border privacyCard = DarkTheme.CreateCard(privacyBody, new Thickness(14, 12, 14, 12));
        cards.Children.Add(privacyCard);

        DockPanel footer = new() { Margin = new Thickness(0, 12, 0, 0) };
        TextBlock verText = new()
        {
            Text = $"当前版本 {UpdateService.GetCurrentVersion()}",
            FontFamily = DarkTheme.MonoFont,
            FontSize = 11.5,
            Foreground = DarkTheme.DimBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button closeBtn = DarkTheme.CreateButton("完成", primary: true, compact: true);
        closeBtn.Padding = new Thickness(16, 5, 16, 5);
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        footer.Children.Add(verText);

        DockPanel root = new() { Margin = new Thickness(16, 14, 16, 14) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(cards);

        Content = root;
    }

    public void SyncFromConfig(UserConfig config)
    {
        _suppressEvents = true;
        try
        {
            _showHudCheck.IsChecked = config.ShowMiniHud;
            _hudExpandedCheck.IsChecked = config.MiniHudExpanded;
            _hideLiveTextCheck.IsChecked = config.HideLiveText;
            _autoUpdateCheck.IsChecked = config.AutoCheckUpdates;
            _captureTextCheck.IsChecked = config.CaptureText;
            UpdateSubToggleEnabled();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void UpdateSubToggleEnabled()
    {
        bool hudOn = _showHudCheck.IsChecked == true;
        _hudExpandedCheck.IsEnabled = hudOn;
        _hideLiveTextCheck.IsEnabled = hudOn;
        _hudExpandedCheck.Opacity = hudOn ? 1.0 : 0.45;
        _hideLiveTextCheck.Opacity = hudOn ? 1.0 : 0.45;
    }

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = FontWeights.SemiBold,
        Foreground = DarkTheme.TextBrush,
        Margin = new Thickness(0, 0, 0, 8),
    };
}
