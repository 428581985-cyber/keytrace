using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using KeyTrace.Updates;

namespace KeyTrace.Ui;

/// <summary>
/// 手动检查更新与更新日志弹窗。
/// </summary>
internal sealed class UpdateDialog : Window
{
    private readonly TextBlock _statusText;
    private readonly TextBox _changelogBox;
    private readonly Button _updateBtn;
    private readonly Button _openPageBtn;
    private readonly Action _requestExit;
    private readonly CancellationTokenSource _cts = new();
    private ReleaseInfo? _latestRelease;
    private bool _busy;

    public UpdateDialog(Action requestExit)
    {
        _requestExit = requestExit;

        Title = "KeyTrace 更新与日志";
        Width = 500;
        Height = 400;
        MinWidth = 420;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = DarkTheme.BgBrush;
        Foreground = DarkTheme.TextBrush;
        FontFamily = DarkTheme.UiFont;

        DarkTheme.ApplyDarkTitleBar(this);
        DarkTheme.ApplyWindowResources(this);

        Grid root = new() { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel header = new() { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock
        {
            Text = $"KeyTrace {UpdateService.GetCurrentVersion()}",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.TextBrush,
        });

        _statusText = new TextBlock
        {
            Text = "正在检查 GitHub 最新版本…",
            FontSize = 12,
            Foreground = DarkTheme.DimBrush,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        header.Children.Add(_statusText);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _changelogBox = new TextBox
        {
            Text = UpdateService.BuiltInChangelog,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = DarkTheme.PanelBrush,
            Foreground = DarkTheme.TextBrush,
            BorderBrush = DarkTheme.BorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            FontFamily = DarkTheme.UiFont,
            FontSize = 12.5,
        };
        Grid.SetRow(_changelogBox, 1);
        root.Children.Add(_changelogBox);

        DockPanel footer = new() { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };

        _openPageBtn = DarkTheme.CreateButton("打开发布页", primary: false, compact: true);
        _openPageBtn.Padding = new Thickness(10, 5, 10, 5);
        _openPageBtn.Click += (_, _) => OpenReleasePage();
        footer.Children.Add(_openPageBtn);

        StackPanel rightBtns = new() { Orientation = Orientation.Horizontal };
        _updateBtn = DarkTheme.CreateButton("一键更新并重启", primary: true, compact: true);
        _updateBtn.Padding = new Thickness(12, 5, 12, 5);
        _updateBtn.Margin = new Thickness(0, 0, 8, 0);
        _updateBtn.Visibility = Visibility.Collapsed;
        _updateBtn.Click += (_, _) => _ = RunOneClickUpdateAsync();

        Button closeBtn = DarkTheme.CreateButton("关闭", primary: false, compact: true);
        closeBtn.Padding = new Thickness(12, 5, 12, 5);
        closeBtn.Click += (_, _) => Close();

        rightBtns.Children.Add(_updateBtn);
        rightBtns.Children.Add(closeBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Loaded += (_, _) => _ = RunCheckAsync();
        Closed += (_, _) =>
        {
            _cts.Cancel();
            _cts.Dispose();
        };
    }

    private async System.Threading.Tasks.Task RunCheckAsync()
    {
        UpdateCheckResult result = await UpdateService.CheckLatestAsync(_cts.Token);
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        _latestRelease = result.Latest;
        if (result.ErrorMessage is not null)
        {
            _statusText.Text = result.ErrorMessage;
            return;
        }

        if (result.Latest is null)
        {
            _statusText.Text = $"当前已是最新版本（{result.CurrentVersion}）。";
            return;
        }

        string notes = string.IsNullOrWhiteSpace(result.Latest.Body)
            ? UpdateService.BuiltInChangelog
            : $"{result.Latest.TagName}\r\n\r\n{result.Latest.Body.Trim()}";
        _changelogBox.Text = notes;

        if (result.HasUpdate)
        {
            _statusText.Text = $"发现新版本：{result.CurrentVersion} → {result.Latest.TagName}（更新不会影响你的本地打字数据）";
            if (!string.IsNullOrWhiteSpace(result.Latest.ZipDownloadUrl))
            {
                _updateBtn.Visibility = Visibility.Visible;
            }
        }
        else
        {
            _statusText.Text = $"当前已是最新版本（{result.CurrentVersion}）。";
        }
    }

    private async System.Threading.Tasks.Task RunOneClickUpdateAsync()
    {
        if (_busy || _latestRelease is null)
        {
            return;
        }

        _busy = true;
        _updateBtn.IsEnabled = false;
        Progress<string> progress = new(msg => _statusText.Text = msg);
        (bool ok, string message) = await UpdateService.DownloadAndApplyUpdateAsync(
            _latestRelease,
            progress,
            () => Dispatcher.BeginInvoke(_requestExit),
            _cts.Token);
        _statusText.Text = message;
        if (!ok)
        {
            _busy = false;
            _updateBtn.IsEnabled = true;
        }
    }

    private void OpenReleasePage()
    {
        string url = _latestRelease?.HtmlUrl ?? UpdateService.RepoReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open error.
        }
    }
}
