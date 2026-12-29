using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KeyTrace.Ui;

/// <summary>
/// 极简三行按键频率直方图（A–Z）：
/// - 每行各自配备对齐的 A–Z 坐标轴
/// - 无灰色弹窗与冗余字段：悬停某根柱子时，仅在柱顶直接浮现该柱子的数值，其余柱子轻度淡化突出焦点
/// </summary>
internal sealed class KeyFrequencyHistogramControl : UserControl
{
    private const int LetterCount = 26;
    private const double ValueHeadroom = 18.0;

    private static readonly SolidColorBrush HitFallbackBrush = Freeze(0x4A, 0xDE, 0x80);
    private static readonly SolidColorBrush MissBarBrush = Freeze(0xE0, 0x5A, 0x47);
    private static readonly SolidColorBrush RatioBarBrush = Freeze(0xD9, 0x9B, 0x38);
    private static readonly SolidColorBrush EmptyBarBrush = Freeze(0xFF, 0xFF, 0xFF, 0x16);
    private static readonly SolidColorBrush BaselineBrush = Freeze(0xFF, 0xFF, 0xFF, 0x1E);

    private readonly Grid _hitPlot;
    private readonly Grid _missPlot;
    private readonly Grid _ratioPlot;
    private readonly Border[] _hitBars = new Border[LetterCount];
    private readonly Border[] _missBars = new Border[LetterCount];
    private readonly Border[] _ratioBars = new Border[LetterCount];
    private readonly TextBlock[] _hitLabels = new TextBlock[LetterCount];
    private readonly TextBlock[] _missLabels = new TextBlock[LetterCount];
    private readonly TextBlock[] _ratioLabels = new TextBlock[LetterCount];
    private readonly TextBlock[] _hitAxisLabels = new TextBlock[LetterCount];
    private readonly TextBlock[] _missAxisLabels = new TextBlock[LetterCount];
    private readonly TextBlock[] _ratioAxisLabels = new TextBlock[LetterCount];

    private KeyHeatmapSnapshot? _snapshot;

    public KeyFrequencyHistogramControl()
    {
        Grid root = new();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(33, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(33, GridUnitType.Star) });

        (_hitPlot, Grid hitBand) = BuildBand("击键次数", _hitBars, _hitLabels, _hitAxisLabels, 0);
        (_missPlot, Grid missBand) = BuildBand("错键次数", _missBars, _missLabels, _missAxisLabels, 1);
        (_ratioPlot, Grid ratioBand) = BuildBand("失误率", _ratioBars, _ratioLabels, _ratioAxisLabels, 2);

        Grid.SetRow(hitBand, 0);
        Grid.SetRow(missBand, 2);
        Grid.SetRow(ratioBand, 4);
        root.Children.Add(hitBand);
        root.Children.Add(missBand);
        root.Children.Add(ratioBand);

        _hitPlot.SizeChanged += (_, _) => RenderBars();
        _missPlot.SizeChanged += (_, _) => RenderBars();
        _ratioPlot.SizeChanged += (_, _) => RenderBars();

        Content = root;
    }

    public void UpdateData(KeyHeatmapSnapshot? snapshot)
    {
        _snapshot = snapshot;
        ClearHoverState(0);
        ClearHoverState(1);
        ClearHoverState(2);
        RenderBars();
    }

    private (Grid Plot, Grid Band) BuildBand(
        string title,
        Border[] bars,
        TextBlock[] valueLabels,
        TextBlock[] axisLabels,
        int bandIndex)
    {
        Grid band = new();
        band.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        band.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        band.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBlock titleText = new()
        {
            Text = title,
            FontFamily = FluentThemeHost.CleanUiFont,
            FontSize = 12,
            Foreground = FluentThemeHost.TextSecondary,
            Margin = new Thickness(0, 0, 0, 2),
        };
        Grid.SetRow(titleText, 0);
        band.Children.Add(titleText);

        Grid plot = new()
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            MinHeight = 54,
            ClipToBounds = false,
        };

        for (int i = 0; i < LetterCount; i++)
        {
            int colIndex = i;
            plot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 悬停时浮在柱子正上方的单值数字（无边框、无弹窗）
            TextBlock valLabel = new()
            {
                Text = "",
                FontFamily = FluentThemeHost.CleanNumFont,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = FluentThemeHost.TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(-14, 0, -14, 4),
                Visibility = Visibility.Hidden,
                IsHitTestVisible = false,
            };

            Border bar = new()
            {
                Height = 2,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(3, 0, 3, 0),
                CornerRadius = new CornerRadius(3, 3, 0, 0),
                Background = EmptyBarBrush,
                IsHitTestVisible = false,
            };

            StackPanel barStack = new()
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false,
            };
            barStack.Children.Add(valLabel);
            barStack.Children.Add(bar);

            Grid slot = new()
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ClipToBounds = false,
            };
            slot.Children.Add(barStack);
            slot.MouseEnter += (_, _) => OnSlotHover(bandIndex, colIndex, entering: true);
            slot.MouseLeave += (_, _) => OnSlotHover(bandIndex, colIndex, entering: false);

            Grid.SetColumn(slot, i);
            plot.Children.Add(slot);

            bars[i] = bar;
            valueLabels[i] = valLabel;
        }

        Border baselineWrap = new()
        {
            BorderBrush = BaselineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            ClipToBounds = false,
            Child = plot,
        };
        Grid.SetRow(baselineWrap, 1);
        band.Children.Add(baselineWrap);

        Grid axisGrid = new() { Margin = new Thickness(0, 5, 0, 0) };
        for (int i = 0; i < LetterCount; i++)
        {
            axisGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock label = new()
            {
                Text = ((char)('A' + i)).ToString(CultureInfo.InvariantCulture),
                FontFamily = FluentThemeHost.CleanNumFont,
                FontSize = 11,
                Foreground = FluentThemeHost.TextSecondary,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetColumn(label, i);
            axisGrid.Children.Add(label);
            axisLabels[i] = label;
        }

        Grid.SetRow(axisGrid, 2);
        band.Children.Add(axisGrid);

        return (plot, band);
    }

    private void OnSlotHover(int bandIndex, int colIndex, bool entering)
    {
        if (!entering)
        {
            ClearHoverState(bandIndex);
            return;
        }

        (Border[] bars, TextBlock[] labels, TextBlock[] axisLabels) = GetBandControls(bandIndex);
        IReadOnlyList<KeyUsageMetric> letters = _snapshot?.LetterHistogram ?? [];
        bool hasMetric = colIndex >= 0 && colIndex < letters.Count;

        for (int i = 0; i < LetterCount; i++)
        {
            bool isTarget = i == colIndex;
            bars[i].Opacity = isTarget ? 1.0 : 0.42;
            axisLabels[i].Foreground = isTarget ? FluentThemeHost.TextPrimary : FluentThemeHost.TextSecondary;
            axisLabels[i].FontWeight = isTarget ? FontWeights.SemiBold : FontWeights.Normal;
            labels[i].Visibility = isTarget && hasMetric ? Visibility.Visible : Visibility.Hidden;
        }

        if (hasMetric)
        {
            KeyUsageMetric m = letters[colIndex];
            labels[colIndex].Text = bandIndex switch
            {
                0 => m.Hits.ToString("N0", CultureInfo.InvariantCulture),
                1 => m.Misses.ToString("N0", CultureInfo.InvariantCulture),
                _ => string.Create(CultureInfo.InvariantCulture, $"{m.MissRatio * 100:0.#}%"),
            };
        }
    }

    private void ClearHoverState(int bandIndex)
    {
        (Border[] bars, TextBlock[] labels, TextBlock[] axisLabels) = GetBandControls(bandIndex);
        for (int i = 0; i < LetterCount; i++)
        {
            bars[i].Opacity = 1.0;
            labels[i].Visibility = Visibility.Hidden;
            axisLabels[i].Foreground = FluentThemeHost.TextSecondary;
            axisLabels[i].FontWeight = FontWeights.Normal;
        }
    }

    private (Border[] Bars, TextBlock[] Labels, TextBlock[] AxisLabels) GetBandControls(int bandIndex) => bandIndex switch
    {
        0 => (_hitBars, _hitLabels, _hitAxisLabels),
        1 => (_missBars, _missLabels, _missAxisLabels),
        _ => (_ratioBars, _ratioLabels, _ratioAxisLabels),
    };

    private void RenderBars()
    {
        IReadOnlyList<KeyUsageMetric> letters = _snapshot?.LetterHistogram ?? [];
        bool hasAny = letters.Any(x => x.Hits > 0);
        Brush hitBrush = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", HitFallbackBrush);

        if (!hasAny || letters.Count != LetterCount)
        {
            for (int i = 0; i < LetterCount; i++)
            {
                _hitBars[i].Height = 2;
                _hitBars[i].Background = EmptyBarBrush;
                _missBars[i].Height = 2;
                _missBars[i].Background = EmptyBarBrush;
                _ratioBars[i].Height = 2;
                _ratioBars[i].Background = EmptyBarBrush;
            }

            return;
        }

        int maxHit = letters.Max(x => x.Hits);
        int maxMiss = letters.Max(x => x.Misses);
        double maxRatio = letters.Max(x => x.MissRatio);

        double hitH = Math.Max(20, (_hitPlot.ActualHeight > 28 ? _hitPlot.ActualHeight : 72) - ValueHeadroom);
        double missH = Math.Max(20, (_missPlot.ActualHeight > 28 ? _missPlot.ActualHeight : 68) - ValueHeadroom);
        double ratioH = Math.Max(20, (_ratioPlot.ActualHeight > 28 ? _ratioPlot.ActualHeight : 68) - ValueHeadroom);

        for (int i = 0; i < LetterCount; i++)
        {
            KeyUsageMetric m = letters[i];

            _hitBars[i].Height = m.Hits > 0 && maxHit > 0
                ? Math.Max(4.0, (double)m.Hits / maxHit * hitH)
                : 2;
            _hitBars[i].Background = m.Hits > 0 ? hitBrush : EmptyBarBrush;

            _missBars[i].Height = m.Misses > 0 && maxMiss > 0
                ? Math.Max(4.0, (double)m.Misses / maxMiss * missH)
                : 2;
            _missBars[i].Background = m.Misses > 0 ? MissBarBrush : EmptyBarBrush;

            _ratioBars[i].Height = m.MissRatio > 0 && maxRatio > 0
                ? Math.Max(4.0, m.MissRatio / maxRatio * ratioH)
                : 2;
            _ratioBars[i].Background = m.MissRatio > 0 ? RatioBarBrush : EmptyBarBrush;
        }
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b, byte a = 0xFF)
    {
        SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
