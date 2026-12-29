using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KeyTrace.Analysis;
using Wpf.Ui.Controls;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace KeyTrace.Ui;

internal enum LeaderboardCategory
{
    Frequency,
    Errors,
    Latency,
}

/// <summary>
/// 基于 WPF-UI 原生 CardControl 的单层扁平按键榜单（SettingsCardSpacing = 4px），
/// 自动跟随 Windows 11 主题强调色与半透明玻璃表面材质，零容器套容器。
/// </summary>
internal sealed class KeyLeaderboardControl : UserControl
{
    private static readonly SolidColorBrush ErrorAccent = Freeze(0xE0, 0x5A, 0x47);
    private static readonly SolidColorBrush LatencyAccent = Freeze(0xD9, 0x9B, 0x38);
    private static readonly SolidColorBrush TrackFallback = Freeze(0xFF, 0xFF, 0xFF, 0x18);

    private readonly StackPanel _rowsPanel;
    private KeyHeatmapSnapshot? _snapshot;
    private LeaderboardCategory _category = LeaderboardCategory.Frequency;
    private bool _ascending;

    public KeyLeaderboardControl()
    {
        _rowsPanel = new StackPanel { Orientation = Orientation.Vertical };
        Content = _rowsPanel;
    }

    public void UpdateData(KeyHeatmapSnapshot? snapshot, LeaderboardCategory category, bool ascending = false)
    {
        _snapshot = snapshot;
        _category = category;
        _ascending = ascending;
        RenderRows();
    }

    private void RenderRows()
    {
        _rowsPanel.Children.Clear();

        if (_snapshot is null)
        {
            AddEmptyCard("暂无击键统计数据");
            return;
        }

        Brush freqAccent = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", DarkTheme.FluentAccentBrush);

        switch (_category)
        {
            case LeaderboardCategory.Frequency:
                {
                    IEnumerable<KeyUsageMetric> candidates = _snapshot.ByVk.Values.Where(m => m.Hits > 0);
                    List<KeyUsageMetric> items = _ascending
                        ? [.. candidates.OrderBy(m => m.Hits).ThenBy(m => m.Vk).Take(10)]
                        : [.. candidates.OrderByDescending(m => m.Hits).ThenBy(m => m.Vk).Take(10)];
                    RenderList(
                        items,
                        freqAccent,
                        m => m.Hits,
                        m => m.Hits.ToString("N0", CultureInfo.InvariantCulture));
                    break;
                }

            case LeaderboardCategory.Errors:
                {
                    IEnumerable<KeyUsageMetric> candidates = _snapshot.ByVk.Values
                        .Where(m => m.Misses > 0 && m.Role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol);
                    List<KeyUsageMetric> items = _ascending
                        ? [.. candidates.OrderBy(m => m.MissRatio).ThenBy(m => m.Misses).ThenBy(m => m.Vk).Take(10)]
                        : [.. candidates.OrderByDescending(m => m.MissRatio).ThenByDescending(m => m.Misses).ThenBy(m => m.Vk).Take(10)];
                    RenderList(
                        items,
                        ErrorAccent,
                        m => m.MissRatio,
                        m => string.Create(CultureInfo.InvariantCulture, $"{m.MissRatio * 100:0.0}%"));
                    break;
                }

            case LeaderboardCategory.Latency:
                {
                    List<KeyUsageMetric> allCandidates = [.. _snapshot.ByVk.Values
                        .Where(m => m.MedianIkiMs > 0 && m.EstimatedWpm > 0 && m.Role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol)];
                    List<KeyUsageMetric> qualified = [.. allCandidates.Where(m => m.Hits >= 5)];
                    List<KeyUsageMetric> pool = qualified.Count >= 3 ? qualified : allCandidates;
                    List<KeyUsageMetric> items = _ascending
                        ? [.. pool.OrderBy(m => m.EstimatedWpm).ThenByDescending(m => m.Hits).ThenBy(m => m.Vk).Take(10)]
                        : [.. pool.OrderByDescending(m => m.EstimatedWpm).ThenByDescending(m => m.Hits).ThenBy(m => m.Vk).Take(10)];
                    RenderList(
                        items,
                        LatencyAccent,
                        m => m.EstimatedWpm,
                        m => string.Create(CultureInfo.InvariantCulture, $"{m.EstimatedWpm:0} WPM"));
                    break;
                }
        }
    }

    private void RenderList(
        IReadOnlyList<KeyUsageMetric> items,
        Brush accent,
        Func<KeyUsageMetric, double> valueSelector,
        Func<KeyUsageMetric, string> valueLabelSelector)
    {
        if (items.Count == 0)
        {
            AddEmptyCard("当前时间范围暂无足够样本");
            return;
        }

        double maxVal = items.Max(valueSelector);
        if (maxVal <= 0)
        {
            AddEmptyCard("当前时间范围暂无足够样本");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            KeyUsageMetric m = items[i];
            double ratio = Math.Clamp(valueSelector(m) / maxVal, 0.04, 1.0);
            _rowsPanel.Children.Add(BuildFluentRow(
                rank: i + 1,
                keyName: FormatKeyName(m),
                ratio: ratio,
                accent: accent,
                valueLabel: valueLabelSelector(m)));
        }
    }

    private static Border BuildFluentRow(
        int rank,
        string keyName,
        double ratio,
        Brush accent,
        string valueLabel)
    {
        Grid rowGrid = new() { VerticalAlignment = VerticalAlignment.Center };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        WpfTextBlock rankBlock = new()
        {
            Text = rank.ToString(CultureInfo.InvariantCulture),
            FontFamily = FluentThemeHost.CleanNumFont,
            FontSize = 13.5,
            FontWeight = rank <= 3 ? FontWeights.Bold : FontWeights.Normal,
            Foreground = rank <= 3 ? accent : FluentThemeHost.TextTertiary,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Grid.SetColumn(rankBlock, 0);
        rowGrid.Children.Add(rankBlock);

        WpfTextBlock keyBlock = new()
        {
            Text = keyName,
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 13.5,
            FontWeight = FontWeights.Normal,
            Foreground = FluentThemeHost.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(keyBlock, 1);
        rowGrid.Children.Add(keyBlock);

        Grid barGrid = new()
        {
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 20, 0),
        };
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1.0 - ratio), GridUnitType.Star) });

        Border track = new()
        {
            Background = TrackFallback,
            CornerRadius = new CornerRadius(3),
        };
        Grid.SetColumnSpan(track, 2);
        barGrid.Children.Add(track);

        Border fill = new()
        {
            Background = accent,
            CornerRadius = new CornerRadius(3),
        };
        Grid.SetColumn(fill, 0);
        barGrid.Children.Add(fill);
        Grid.SetColumn(barGrid, 2);
        rowGrid.Children.Add(barGrid);

        WpfTextBlock valueText = new()
        {
            Text = valueLabel,
            FontFamily = FluentThemeHost.CleanNumFont,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentThemeHost.TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
        };
        Grid.SetColumn(valueText, 3);
        rowGrid.Children.Add(valueText);

        return new Border
        {
            Background = FluentThemeHost.CardCharcoal,
            BorderBrush = FluentThemeHost.CardStrokeSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(0, 0, 0, 3),
            Padding = new Thickness(14, 8, 18, 8),
            Child = rowGrid,
        };
    }

    private void AddEmptyCard(string message)
    {
        _rowsPanel.Children.Add(new CardControl
        {
            Header = new WpfTextBlock
            {
                Text = message,
                FontSize = 13,
                Opacity = 0.7,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
            Padding = new Thickness(18, 22, 18, 22),
        });
    }

    private static string FormatKeyName(KeyUsageMetric m) => m.Vk switch
    {
        32 => "Space",
        8 => "Backspace",
        13 => "Enter",
        9 => "Tab",
        20 => "Caps Lock",
        160 => "Left Shift",
        161 => "Right Shift",
        162 => "Left Ctrl",
        163 => "Right Ctrl",
        164 => "Left Alt",
        165 => "Right Alt",
        91 => "Left Win",
        92 => "Right Win",
        93 => "Menu",
        106 => "Num *",
        107 => "Num +",
        108 => "Num Enter",
        109 => "Num -",
        110 => "Num .",
        111 => "Num /",
        _ => m.Name,
    };

    private static SolidColorBrush Freeze(byte r, byte g, byte b, byte a = 0xFF)
    {
        SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
