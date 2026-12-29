using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using KeyTrace.Updates;

namespace KeyTrace.Ui;

/// <summary>
/// 检查更新与更新日志弹窗：内置轻量 Markdown 富文本排版渲染（标题、加粗、行内代码、列表与链接），
/// 避免直接显示原始 Markdown 符号，并始终展示可读的版本更新日志。
/// </summary>
internal sealed class UpdateDialog : Window
{
    private static readonly Regex VersionHeadingRegex = new(@"^v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$", RegexOptions.Compiled);
    private static readonly Regex InlineTokenRegex = new(
        @"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|\[(?<linkText>[^\]]+)\]\((?<linkUrl>https?://[^)\s]+)\)|(?<bareUrl>https?://\S+)",
        RegexOptions.Compiled);

    private readonly TextBlock _statusText;
    private readonly Border _progressTrack;
    private readonly Border _progressFill;
    private readonly StackPanel _notesPanel;
    private readonly Button _updateBtn;
    private readonly Button _ignoreBtn;
    private readonly Button _openPageBtn;
    private readonly Action _requestExit;
    private readonly Action<string>? _onIgnoreVersion;
    private readonly UpdateCheckResult? _preloadedResult;
    private string? _preloadedInstallerPath;
    private readonly CancellationTokenSource _cts = new();
    private ReleaseInfo? _latestRelease;
    private bool _busy;

    public UpdateDialog(
        Action requestExit,
        Action<string>? onIgnoreVersion = null,
        UpdateCheckResult? preloadedResult = null,
        string? preloadedInstallerPath = null)
    {
        _requestExit = requestExit;
        _onIgnoreVersion = onIgnoreVersion;
        _preloadedResult = preloadedResult;
        _preloadedInstallerPath = preloadedInstallerPath;

        Title = "KeyTrace 更新与日志";
        Width = 520;
        Height = 430;
        MinWidth = 430;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = DarkTheme.BgBrush;
        Foreground = DarkTheme.TextBrush;
        FontFamily = DarkTheme.UiFont;

        if (AppIcons.LoadWindowIcon() is ImageSource appIcon)
        {
            Icon = appIcon;
        }

        DarkTheme.ApplyDarkTitleBar(this);
        DarkTheme.ApplyWindowResources(this);

        Grid root = new() { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel header = new() { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = UpdateService.GetDisplayVersionLabel(),
            FontSize = 16,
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

        _progressFill = new Border
        {
            Background = DarkTheme.GreenBrush,
            CornerRadius = new CornerRadius(3.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0,
        };
        _progressTrack = new Border
        {
            Height = 7,
            Background = DarkTheme.ElevatedBrush,
            BorderBrush = DarkTheme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3.5),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = _progressFill,
        };
        header.Children.Add(_progressTrack);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _notesPanel = new StackPanel { Margin = new Thickness(2) };
        ScrollViewer scroll = new()
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = _notesPanel,
        };
        Border notesCard = DarkTheme.CreateCard(scroll, new Thickness(14, 12, 10, 12));
        Grid.SetRow(notesCard, 1);
        root.Children.Add(notesCard);

        RenderNotes(remoteTag: null, remoteBody: null);

        DockPanel footer = new() { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };

        _openPageBtn = DarkTheme.CreateButton("打开发布页", primary: false, compact: true);
        _openPageBtn.Padding = new Thickness(10, 5, 10, 5);
        _openPageBtn.Click += (_, _) => OpenReleasePage();
        footer.Children.Add(_openPageBtn);

        StackPanel rightBtns = new() { Orientation = Orientation.Horizontal };
        _ignoreBtn = DarkTheme.CreateButton("不再提示此版本", primary: false, compact: true);
        _ignoreBtn.Padding = new Thickness(10, 5, 10, 5);
        _ignoreBtn.Margin = new Thickness(0, 0, 8, 0);
        _ignoreBtn.Visibility = Visibility.Collapsed;
        _ignoreBtn.Click += (_, _) =>
        {
            if (_latestRelease is not null)
            {
                _onIgnoreVersion?.Invoke(_latestRelease.TagName);
            }

            Close();
        };

        _updateBtn = DarkTheme.CreateButton("下载并更新", primary: true, compact: true);
        _updateBtn.Padding = new Thickness(12, 5, 12, 5);
        _updateBtn.Margin = new Thickness(0, 0, 8, 0);
        _updateBtn.Visibility = Visibility.Collapsed;
        _updateBtn.Click += (_, _) => _ = RunOneClickUpdateAsync();

        Button closeBtn = DarkTheme.CreateButton("关闭", primary: false, compact: true);
        closeBtn.Padding = new Thickness(12, 5, 12, 5);
        closeBtn.Click += (_, _) => Close();

        rightBtns.Children.Add(_ignoreBtn);
        rightBtns.Children.Add(_updateBtn);
        rightBtns.Children.Add(closeBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        if (_preloadedResult is not null)
        {
            ApplyCheckResult(_preloadedResult);
        }
        else
        {
            Loaded += (_, _) => _ = RunCheckAsync();
        }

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

        ApplyCheckResult(result);
    }

    private void ApplyCheckResult(UpdateCheckResult result)
    {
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

        RenderNotes(result.Latest.TagName, result.Latest.Body);

        if (result.HasUpdate)
        {
            if (string.IsNullOrWhiteSpace(_preloadedInstallerPath))
            {
                _preloadedInstallerPath = UpdateService.TryGetExistingCachedPackage(result.Latest);
            }

            bool readyToInstall = !string.IsNullOrWhiteSpace(_preloadedInstallerPath) && System.IO.File.Exists(_preloadedInstallerPath);
            string fromLabel = result.CurrentVersion == "v0.0.0" ? "旧版套件" : result.CurrentVersion;
            _statusText.Text = readyToInstall
                ? $"新版本 {fromLabel} → {result.Latest.TagName} 已在后台下载完成，点击「立即安装」即可升级，不触碰本地打字数据"
                : $"发现新版本 {fromLabel} → {result.Latest.TagName}，更新不触碰本地打字数据";
            _updateBtn.Content = readyToInstall ? "立即安装" : "下载并更新";
            if (_onIgnoreVersion is not null)
            {
                _ignoreBtn.Visibility = Visibility.Visible;
            }

            if (readyToInstall || !string.IsNullOrWhiteSpace(result.Latest.ZipDownloadUrl))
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
        _ignoreBtn.IsEnabled = false;
        _progressTrack.Visibility = Visibility.Visible;
        _progressFill.Width = 0;

        Progress<UpdateProgress> progress = new(p =>
        {
            _statusText.Text = p.Message;
            if (p.Percent is double pct && _progressTrack.ActualWidth > 2)
            {
                _progressFill.Width = Math.Clamp(pct / 100.0, 0, 1) * (_progressTrack.ActualWidth - 2);
            }
        });
        (bool ok, string message) = !string.IsNullOrWhiteSpace(_preloadedInstallerPath) && System.IO.File.Exists(_preloadedInstallerPath)
            ? await UpdateService.ApplyDownloadedUpdateAsync(
                _latestRelease,
                _preloadedInstallerPath,
                progress,
                () => Dispatcher.BeginInvoke(_requestExit),
                _cts.Token)
            : await UpdateService.DownloadAndApplyUpdateAsync(
                _latestRelease,
                progress,
                () => Dispatcher.BeginInvoke(_requestExit),
                _cts.Token);
        _statusText.Text = message;
        if (!ok)
        {
            _busy = false;
            _updateBtn.IsEnabled = true;
            _ignoreBtn.IsEnabled = true;
            _progressTrack.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderNotes(string? remoteTag, string? remoteBody)
    {
        RenderChangelog(_notesPanel, remoteTag, remoteBody);
    }

    internal static void RenderChangelog(StackPanel target, string? remoteTag, string? remoteBody)
    {
        target.Children.Clear();

        List<string> cleanedRemoteLines = ExtractMeaningfulReleaseLines(remoteBody);
        bool hasRemoteNotes = !string.IsNullOrWhiteSpace(remoteTag) && cleanedRemoteLines.Count > 0;

        if (hasRemoteNotes)
        {
            AddVersionHeader(target, remoteTag!, isLatest: true);
            AppendMarkdownLines(target, cleanedRemoteLines);

            // 若内置日志里还有历史版本，附在下方供查阅
            target.Children.Add(new Border
            {
                Height = 1,
                Background = DarkTheme.BorderBrush,
                Margin = new Thickness(0, 12, 0, 10),
            });
            target.Children.Add(new TextBlock
            {
                Text = "历史更新日志",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = DarkTheme.DimBrush,
                Margin = new Thickness(0, 0, 0, 8),
            });
        }

        string[] builtInLines = UpdateService.BuiltInChangelog.Replace("\r\n", "\n").Split('\n');
        AppendMarkdownLines(target, builtInLines);
    }

    /// <summary>过滤掉 GitHub Release 里重复的「下载说明」样板段和原始 compare 链接行，保留真正的更新日志。</summary>
    private static List<string> ExtractMeaningfulReleaseLines(string? body)
    {
        List<string> result = [];
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        bool skippingDownloadSection = false;
        foreach (string raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("## ", StringComparison.Ordinal) || trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                string headingText = trimmed.TrimStart('#').Trim();
                skippingDownloadSection =
                    headingText.Contains("下载", StringComparison.OrdinalIgnoreCase) ||
                    headingText.Contains("Download", StringComparison.OrdinalIgnoreCase);
                if (skippingDownloadSection)
                {
                    continue;
                }
            }

            if (skippingDownloadSection)
            {
                continue;
            }

            if (trimmed.StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Full Changelog:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(raw);
        }

        // 去掉首尾空行
        while (result.Count > 0 && string.IsNullOrWhiteSpace(result[0]))
        {
            result.RemoveAt(0);
        }

        while (result.Count > 0 && string.IsNullOrWhiteSpace(result[^1]))
        {
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    private static void AppendMarkdownLines(StackPanel target, IEnumerable<string> lines)
    {
        bool firstBlock = target.Children.Count == 0;
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (VersionHeadingRegex.IsMatch(trimmed))
            {
                AddVersionHeader(target, trimmed, isLatest: firstBlock);
                firstBlock = false;
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal) ||
                trimmed.StartsWith("## ", StringComparison.Ordinal) ||
                trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                string heading = trimmed.TrimStart('#').Trim();
                target.Children.Add(new TextBlock
                {
                    Text = heading,
                    FontFamily = FluentThemeHost.CleanUiFont,
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    Foreground = FluentThemeHost.TextPrimary,
                    Margin = new Thickness(0, firstBlock ? 0 : 10, 0, 5),
                    TextWrapping = TextWrapping.Wrap,
                });
                firstBlock = false;
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                string itemText = trimmed[2..].Trim();
                Grid row = new() { Margin = new Thickness(0, 0, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                TextBlock dot = new()
                {
                    Text = "•",
                    FontFamily = FluentThemeHost.CleanUiFont,
                    FontSize = 13,
                    Foreground = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", DarkTheme.GreenBrush),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 0, 0),
                };
                TextBlock content = BuildFormattedTextBlock(itemText);
                Grid.SetColumn(dot, 0);
                Grid.SetColumn(content, 1);
                row.Children.Add(dot);
                row.Children.Add(content);
                target.Children.Add(row);
                firstBlock = false;
                continue;
            }

            TextBlock para = BuildFormattedTextBlock(trimmed);
            para.Margin = new Thickness(0, 0, 0, 6);
            target.Children.Add(para);
            firstBlock = false;
        }
    }

    private static void AddVersionHeader(StackPanel target, string version, bool isLatest)
    {
        Brush latestBrush = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", DarkTheme.GreenBrush);
        TextBlock tb = new()
        {
            Text = version,
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = isLatest ? latestBrush : FluentThemeHost.TextPrimary,
            Margin = new Thickness(0, target.Children.Count == 0 ? 0 : 14, 0, 6),
        };
        target.Children.Add(tb);
    }

    private static TextBlock BuildFormattedTextBlock(string markdownLine)
    {
        TextBlock tb = new()
        {
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12.5,
            FontWeight = FontWeights.Normal,
            Foreground = FluentThemeHost.TextPrimary,
            Opacity = 0.88,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
        };

        int cursor = 0;
        foreach (Match m in InlineTokenRegex.Matches(markdownLine))
        {
            if (m.Index > cursor)
            {
                tb.Inlines.Add(new Run(markdownLine[cursor..m.Index]));
            }

            if (m.Groups["bold"].Success)
            {
                tb.Inlines.Add(new Run(m.Groups["bold"].Value) { FontWeight = FontWeights.Bold });
            }
            else if (m.Groups["code"].Success)
            {
                tb.Inlines.Add(new Run(m.Groups["code"].Value)
                {
                    FontFamily = FluentThemeHost.CleanUiFont,
                    FontSize = 12.2,
                    Foreground = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", DarkTheme.GreenBrush),
                });
            }
            else if (m.Groups["linkText"].Success)
            {
                string url = m.Groups["linkUrl"].Value;
                tb.Inlines.Add(CreateLink(m.Groups["linkText"].Value, url));
            }
            else if (m.Groups["bareUrl"].Success)
            {
                string url = m.Groups["bareUrl"].Value.TrimEnd('.', ',', ')', ';');
                tb.Inlines.Add(CreateLink(url, url));
            }

            cursor = m.Index + m.Length;
        }

        if (cursor < markdownLine.Length)
        {
            tb.Inlines.Add(new Run(markdownLine[cursor..]));
        }

        return tb;
    }

    private static Hyperlink CreateLink(string label, string url)
    {
        Hyperlink link = new(new Run(label))
        {
            Foreground = DarkTheme.BlueBrush,
            TextDecorations = null,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        link.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                // Ignore browser launch errors
            }
        };
        return link;
    }

    private void OpenReleasePage()
    {
        string url = _latestRelease?.HtmlUrl ?? UpdateService.ActiveReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _statusText.Text = $"无法打开浏览器：{ex.Message}";
        }
    }
}
