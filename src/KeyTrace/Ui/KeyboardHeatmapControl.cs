using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeyTrace.Ui;

internal sealed class KeyboardHeatmapControl : UserControl
{
    private const double AssetWidth = 1600.0;
    private const double AssetHeight = 552.0;
    private const double AssetPad = 18.0;
    private const double AssetGap = 8.0;
    private const double AssetKeyHeight = 96.0;
    private const double AssetInnerWidth = AssetWidth - AssetPad * 2.0;
    private const double TotalRowUnits = 15.0;

    internal const int FieldWidth = 240;
    internal const int FieldHeight = 84;

    private static readonly SolidColorBrush KeyBorderHover = Freeze(0xFF, 0xFF, 0xFF, 0x50);
    private static readonly SolidColorBrush KeyBorderActive = Freeze(0x5E, 0xE0, 0x8A, 0xFF);
    private static readonly SolidColorBrush KeyHoverFill = Freeze(0xFF, 0xFF, 0xFF, 0x0E);

    private static readonly Lazy<ImageSource?> BaseKeyboardImage =
        new(() => LoadEmbeddedPng("KeyTrace.assets.keyboard-ansi-base.png"));

    private static readonly Lazy<ImageSource?> OverlayKeyboardImage =
        new(() => LoadEmbeddedPng("KeyTrace.assets.keyboard-ansi-overlay.png"));

    private static readonly uint[] ThermalLut = BuildLut(
        (0.00, 0x16, 0x22, 0x44, 0x00),
        (0.10, 0x1A, 0x4F, 0x96, 0x82),
        (0.28, 0x1B, 0xB5, 0xA8, 0xC4),
        (0.50, 0x52, 0xD6, 0x5E, 0xDA),
        (0.72, 0xF5, 0xCF, 0x32, 0xE8),
        (0.88, 0xF9, 0x73, 0x16, 0xF4),
        (1.00, 0xEF, 0x3B, 0x3B, 0xFA));

    private static readonly uint[] ErrorLut = BuildLut(
        (0.00, 0x30, 0x18, 0x14, 0x00),
        (0.15, 0x78, 0x35, 0x15, 0x90),
        (0.45, 0xD9, 0x62, 0x1B, 0xCE),
        (0.78, 0xE5, 0x39, 0x35, 0xEB),
        (1.00, 0xFF, 0x4D, 0x6D, 0xFA));

    private static readonly uint[] LatencyLut = BuildLut(
        (0.00, 0x18, 0x28, 0x48, 0x00),
        (0.22, 0x32, 0x76, 0xD9, 0x9E),
        (0.52, 0x8B, 0x5C, 0xF6, 0xD2),
        (0.80, 0xF9, 0x73, 0x16, 0xE8),
        (1.00, 0xEF, 0x44, 0x44, 0xF8));

    private const int KernelRadius = 26;
    private const double KernelSigma = 11.2;
    private static readonly float[] GaussianKernel = BuildGaussianKernel(KernelRadius, KernelSigma);

    private readonly Grid _rootGrid;
    private readonly Image _heatmapImage;
    private readonly Canvas _hitCanvas;
    private readonly WriteableBitmap _bitmap;
    private readonly float[] _field = new float[FieldWidth * FieldHeight];
    private readonly byte[] _pixels = new byte[FieldWidth * FieldHeight * 4];

    private readonly Dictionary<int, KeyHitZone> _zonesByVk = [];
    private readonly List<KeyHitZone> _allZones = [];

    private KeyHeatmapSnapshot? _snapshot;
    private HeatmapDisplayMode _mode = HeatmapDisplayMode.Frequency;
    private int? _activeVk;
    private int? _hoveredVk;
    private int? _pinnedVk;

    public event Action<int?>? KeyHovered;
    public event Action<int?>? KeyPinnedChanged;

    public int? PinnedVk => _pinnedVk;

    private sealed class KeyHitZone
    {
        public required KeyboardKeyDef Def { get; init; }
        public required Border HitBox { get; init; }
        public double NormX { get; init; }
        public double NormY { get; init; }
        public double NormW { get; init; }
        public double NormH { get; init; }
        public double CenterNormX => NormX + NormW * 0.5;
        public double CenterNormY => NormY + NormH * 0.5;
        public bool IsHovered { get; set; }
    }

    public KeyboardHeatmapControl()
    {
        _bitmap = new WriteableBitmap(FieldWidth, FieldHeight, 96, 96, PixelFormats.Pbgra32, null);

        Image baseImg = new()
        {
            Source = BaseKeyboardImage.Value,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(baseImg, BitmapScalingMode.HighQuality);

        _heatmapImage = new Image
        {
            Source = _bitmap,
            Stretch = Stretch.Fill,
            Opacity = 0.88,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(_heatmapImage, BitmapScalingMode.HighQuality);

        Border heatmapClip = new()
        {
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = _heatmapImage,
        };

        Image overlayImg = new()
        {
            Source = OverlayKeyboardImage.Value,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(overlayImg, BitmapScalingMode.HighQuality);

        _hitCanvas = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            SnapsToDevicePixels = true,
        };

        _rootGrid = new Grid { Background = Brushes.Transparent };
        _rootGrid.Children.Add(baseImg);
        _rootGrid.Children.Add(heatmapClip);
        _rootGrid.Children.Add(overlayImg);
        _rootGrid.Children.Add(_hitCanvas);
        _rootGrid.MouseLeave += (_, _) =>
        {
            if (_hoveredVk is int prev)
            {
                _hoveredVk = null;
                if (_zonesByVk.TryGetValue(prev, out KeyHitZone? prevZ))
                {
                    prevZ.IsHovered = false;
                    ApplyZoneBorder(prevZ, _activeVk == prev);
                }

                KeyHovered?.Invoke(null);
            }
        };

        BuildHitZones();
        Content = _rootGrid;
        SizeChanged += (_, _) => LayoutForWidth(ActualWidth);
    }

    public void UpdateData(KeyHeatmapSnapshot? snapshot, HeatmapDisplayMode mode, int? activeVk = null)
    {
        _snapshot = snapshot;
        _mode = mode;
        _activeVk = activeVk;
        RenderHeatmapAndTooltips();
    }

    public void UpdateActiveKeyOnly(int? activeVk)
    {
        if (_activeVk == activeVk)
        {
            return;
        }

        if (_activeVk is int prev && _zonesByVk.TryGetValue(prev, out KeyHitZone? prevZ))
        {
            ApplyZoneBorder(prevZ, isActive: false);
        }

        _activeVk = activeVk;
        if (activeVk is int cur && _zonesByVk.TryGetValue(cur, out KeyHitZone? curZ))
        {
            ApplyZoneBorder(curZ, isActive: true);
        }
    }

    public void ClearPinnedKey()
    {
        if (_pinnedVk is null)
        {
            return;
        }

        int prev = _pinnedVk.Value;
        _pinnedVk = null;
        if (_zonesByVk.TryGetValue(prev, out KeyHitZone? z))
        {
            ApplyZoneBorder(z, _activeVk == prev);
        }

        KeyPinnedChanged?.Invoke(null);
    }

    internal void ForceLayoutForWidth(double width) => LayoutForWidth(width);

    private void BuildHitZones()
    {
        Dictionary<int, List<KeyboardKeyDef>> byRow = [];
        foreach (KeyboardKeyDef def in KeyHeatmapService.AnsiLayout)
        {
            if (!byRow.TryGetValue(def.Row, out List<KeyboardKeyDef>? list))
            {
                list = [];
                byRow[def.Row] = list;
            }

            list.Add(def);
        }

        foreach ((int row, List<KeyboardKeyDef> defs) in byRow.OrderBy(kv => kv.Key))
        {
            double gapTotal = AssetGap * (defs.Count - 1);
            double scaleU = (AssetInnerWidth - gapTotal) / TotalRowUnits;
            double x = AssetPad;
            double y = AssetPad + row * (AssetKeyHeight + AssetGap);

            foreach (KeyboardKeyDef def in defs)
            {
                double kw = def.WidthUnits * scaleU;

                Border hitBox = new()
                {
                    Background = Brushes.Transparent,
                    BorderBrush = Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Cursor = System.Windows.Input.Cursors.Hand,
                };

                KeyHitZone zone = new()
                {
                    Def = def,
                    HitBox = hitBox,
                    NormX = x / AssetWidth,
                    NormY = y / AssetHeight,
                    NormW = kw / AssetWidth,
                    NormH = AssetKeyHeight / AssetHeight,
                };

                hitBox.MouseEnter += (_, _) =>
                {
                    if (_hoveredVk is int prev && prev != zone.Def.Vk && _zonesByVk.TryGetValue(prev, out KeyHitZone? prevZ))
                    {
                        prevZ.IsHovered = false;
                        ApplyZoneBorder(prevZ, _activeVk == prev);
                    }

                    zone.IsHovered = true;
                    _hoveredVk = zone.Def.Vk;
                    ApplyZoneBorder(zone, _activeVk == zone.Def.Vk);
                    KeyHovered?.Invoke(zone.Def.Vk);
                };
                hitBox.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    int? prevPinned = _pinnedVk;
                    _pinnedVk = _pinnedVk == zone.Def.Vk ? null : zone.Def.Vk;
                    if (prevPinned is int p && _zonesByVk.TryGetValue(p, out KeyHitZone? prevZ))
                    {
                        ApplyZoneBorder(prevZ, _activeVk == p);
                    }

                    ApplyZoneBorder(zone, _activeVk == zone.Def.Vk);
                    KeyPinnedChanged?.Invoke(_pinnedVk);
                };

                _allZones.Add(zone);
                _zonesByVk[def.Vk] = zone;
                _hitCanvas.Children.Add(hitBox);

                x += kw + AssetGap;
            }
        }
    }

    private void LayoutForWidth(double width)
    {
        if (width <= 80)
        {
            return;
        }

        double height = Math.Round(width * (AssetHeight / AssetWidth));
        _rootGrid.Height = height;
        Height = height;

        double cornerR = Math.Clamp(width / AssetWidth * 11.0, 4.0, 8.0);
        foreach (KeyHitZone z in _allZones)
        {
            z.HitBox.Width = z.NormW * width;
            z.HitBox.Height = z.NormH * height;
            z.HitBox.CornerRadius = new CornerRadius(cornerR);
            Canvas.SetLeft(z.HitBox, z.NormX * width);
            Canvas.SetTop(z.HitBox, z.NormY * height);
        }

        RenderHeatmapAndTooltips();
    }

    private void ApplyZoneBorder(KeyHitZone zone, bool isActive)
    {
        bool isPinned = _pinnedVk == zone.Def.Vk;
        if (isActive)
        {
            zone.HitBox.BorderBrush = KeyBorderActive;
            zone.HitBox.BorderThickness = new Thickness(1.8);
            zone.HitBox.Background = Brushes.Transparent;
        }
        else if (isPinned)
        {
            zone.HitBox.BorderBrush = FluentThemeHost.ResolveBrush("AccentFillColorDefaultBrush", KeyBorderActive);
            zone.HitBox.BorderThickness = new Thickness(1.6);
            zone.HitBox.Background = KeyHoverFill;
        }
        else if (zone.IsHovered)
        {
            zone.HitBox.BorderBrush = KeyBorderHover;
            zone.HitBox.BorderThickness = new Thickness(1.2);
            zone.HitBox.Background = KeyHoverFill;
        }
        else
        {
            zone.HitBox.BorderBrush = Brushes.Transparent;
            zone.HitBox.BorderThickness = new Thickness(1);
            zone.HitBox.Background = Brushes.Transparent;
        }
    }

    private void RenderHeatmapAndTooltips()
    {
        IReadOnlyDictionary<int, KeyUsageMetric> byVk = _snapshot?.ByVk ?? new Dictionary<int, KeyUsageMetric>();
        RenderContinuousTerrainField(byVk);

        foreach (KeyHitZone z in _allZones)
        {
            ApplyZoneBorder(z, _activeVk == z.Def.Vk);
        }
    }

    internal void RenderContinuousTerrainField(IReadOnlyDictionary<int, KeyUsageMetric> byVk)
    {
        Array.Clear(_field, 0, _field.Length);

        List<(KeyHitZone Zone, double Raw)> activeItems = [];
        foreach (KeyHitZone z in _allZones)
        {
            if (!byVk.TryGetValue(z.Def.Vk, out KeyUsageMetric? m) || m.Hits <= 0)
            {
                continue;
            }

            double raw = _mode switch
            {
                HeatmapDisplayMode.Frequency => m.Hits,
                HeatmapDisplayMode.MissRatio => m.Misses > 0 ? m.MissRatio : 0,
                HeatmapDisplayMode.Latency => m.MedianIkiMs,
                _ => m.Hits,
            };

            if (raw > 0)
            {
                activeItems.Add((z, raw));
            }
        }

        if (activeItems.Count == 0)
        {
            Array.Clear(_pixels, 0, _pixels.Length);
            _bitmap.WritePixels(new Int32Rect(0, 0, FieldWidth, FieldHeight), _pixels, FieldWidth * 4, 0);
            return;
        }

        double refScale = ComputeSoftReference(activeItems.Select(x => x.Raw));

        foreach ((KeyHitZone z, double raw) in activeItems)
        {
            double normalized = _mode == HeatmapDisplayMode.Frequency
                ? Math.Pow(Math.Min(1.35, raw / refScale), 0.68)
                : (raw / refScale);
            float weight = (float)Math.Clamp(normalized, 0.04, 1.35);

            int lobes = z.Def.WidthUnits >= 5.0 ? 4 : (z.Def.WidthUnits >= 1.9 ? 2 : 1);
            float lobeWeight = lobes == 1 ? weight : weight / (1.0f + (lobes - 1) * 0.45f);
            double cyPx = z.CenterNormY * (FieldHeight - 1);

            if (lobes == 1)
            {
                double cxPx = z.CenterNormX * (FieldWidth - 1);
                StampGaussian(_field, cxPx, cyPx, lobeWeight);
            }
            else
            {
                double halfSpan = z.NormW * 0.36;
                for (int i = 0; i < lobes; i++)
                {
                    double frac = (double)i / (lobes - 1) * 2.0 - 1.0;
                    double cxPx = (z.CenterNormX + frac * halfSpan) * (FieldWidth - 1);
                    StampGaussian(_field, cxPx, cyPx, lobeWeight);
                }
            }
        }

        float maxField = 0f;
        for (int i = 0; i < _field.Length; i++)
        {
            if (_field[i] > maxField)
            {
                maxField = _field[i];
            }
        }

        uint[] lut = _mode switch
        {
            HeatmapDisplayMode.Frequency => ThermalLut,
            HeatmapDisplayMode.MissRatio => ErrorLut,
            HeatmapDisplayMode.Latency => LatencyLut,
            _ => ThermalLut,
        };

        float invMax = maxField > 1e-5f ? 1.0f / maxField : 0f;
        for (int i = 0; i < _field.Length; i++)
        {
            float h = _field[i] * invMax;
            int offset = i * 4;
            if (h <= 0.015f)
            {
                _pixels[offset] = 0;
                _pixels[offset + 1] = 0;
                _pixels[offset + 2] = 0;
                _pixels[offset + 3] = 0;
                continue;
            }

            double curved = Math.Pow(Math.Clamp(h, 0.0f, 1.0f), 0.78);
            int lutIdx = Math.Clamp((int)(curved * 255.0), 0, 255);
            uint bgra = lut[lutIdx];
            _pixels[offset] = (byte)(bgra & 0xFF);
            _pixels[offset + 1] = (byte)((bgra >> 8) & 0xFF);
            _pixels[offset + 2] = (byte)((bgra >> 16) & 0xFF);
            _pixels[offset + 3] = (byte)((bgra >> 24) & 0xFF);
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, FieldWidth, FieldHeight), _pixels, FieldWidth * 4, 0);
    }

    internal static void StampGaussian(float[] field, double cx, double cy, float weight)
    {
        int centerX = (int)Math.Round(cx);
        int centerY = (int)Math.Round(cy);
        int minX = Math.Max(0, centerX - KernelRadius);
        int maxX = Math.Min(FieldWidth - 1, centerX + KernelRadius);
        int minY = Math.Max(0, centerY - KernelRadius);
        int maxY = Math.Min(FieldHeight - 1, centerY + KernelRadius);
        int kSize = KernelRadius * 2 + 1;

        for (int y = minY; y <= maxY; y++)
        {
            int kyOffset = (y - centerY + KernelRadius) * kSize;
            int rowOffset = y * FieldWidth;
            for (int x = minX; x <= maxX; x++)
            {
                int kx = x - centerX + KernelRadius;
                field[rowOffset + x] += weight * GaussianKernel[kyOffset + kx];
            }
        }
    }

    private static double ComputeSoftReference(IEnumerable<double> values)
    {
        List<double> sorted = [.. values];
        sorted.Sort();
        if (sorted.Count == 0)
        {
            return 1.0;
        }

        double max = sorted[^1];
        if (sorted.Count < 6)
        {
            return Math.Max(1e-6, max);
        }

        int p92Index = Math.Clamp((int)Math.Floor((sorted.Count - 1) * 0.92), 0, sorted.Count - 1);
        double p92 = sorted[p92Index];
        return Math.Max(1e-6, Math.Max(p92 * 1.15, max * 0.65));
    }

    private static float[] BuildGaussianKernel(int radius, double sigma)
    {
        int size = radius * 2 + 1;
        float[] kernel = new float[size * size];
        double twoSigmaSq = 2.0 * sigma * sigma;
        double edgeValue = Math.Exp(-(radius * radius) / twoSigmaSq);
        double norm = 1.0 / (1.0 - edgeValue);

        for (int dy = -radius; dy <= radius; dy++)
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                double distSq = dx * dx + dy * dy;
                double val = Math.Exp(-distSq / twoSigmaSq);
                double smooth = Math.Max(0.0, (val - edgeValue) * norm);
                kernel[(dy + radius) * size + (dx + radius)] = (float)smooth;
            }
        }

        return kernel;
    }

    private static uint[] BuildLut(params (double Stop, byte R, byte G, byte B, byte A)[] stops)
    {
        uint[] lut = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            double t = i / 255.0;
            int seg = 0;
            while (seg < stops.Length - 2 && t > stops[seg + 1].Stop)
            {
                seg++;
            }

            var s0 = stops[seg];
            var s1 = stops[seg + 1];
            double localT = s1.Stop > s0.Stop ? Math.Clamp((t - s0.Stop) / (s1.Stop - s0.Stop), 0.0, 1.0) : 0.0;

            byte r = (byte)Math.Round(s0.R + (s1.R - s0.R) * localT);
            byte g = (byte)Math.Round(s0.G + (s1.G - s0.G) * localT);
            byte b = (byte)Math.Round(s0.B + (s1.B - s0.B) * localT);
            byte a = (byte)Math.Round(s0.A + (s1.A - s0.A) * localT);

            byte pr = (byte)(r * a / 255);
            byte pg = (byte)(g * a / 255);
            byte pb = (byte)(b * a / 255);
            lut[i] = (uint)(pb | (pg << 8) | (pr << 16) | (a << 24));
        }

        return lut;
    }

    private static string BuildKeyTooltip(KeyboardKeyDef def, KeyUsageMetric? m, int totalHits)
    {
        string baseName = def.Vk == 32 ? "Space" : def.PrimaryLabel;
        string title = string.IsNullOrEmpty(def.SecondaryLabel)
            ? baseName
            : $"{baseName} / {def.SecondaryLabel}";

        if (m is null || m.Hits == 0)
        {
            return $"{title}\n暂无击键记录";
        }

        double sharePct = totalHits > 0 ? (double)m.Hits / totalHits * 100.0 : 0.0;
        if (KeyTrace.Analysis.KeyCatalog.IsModifier(def.Vk))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{title}\n击键：{m.Hits:N0} 次（{sharePct:0.0}%）");
        }

        string ikiText = m.MedianIkiMs > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{m.MedianIkiMs:0} ms（约 {m.EstimatedWpm:0} WPM）")
            : "样本不足";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{title}\n击键：{m.Hits:N0} 次（{sharePct:0.0}%）\n错键：{m.Misses:N0} 次\n失误率：{m.MissRatio * 100:0.00}%\n中位间隔：{ikiText}");
    }

    private static ImageSource? LoadEmbeddedPng(string resourceName)
    {
        Assembly asm = typeof(KeyboardHeatmapControl).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        BitmapImage bmp = new();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b, byte a = 0xFF)
    {
        SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public static void ExportCardPng(
        string filePath,
        KeyHeatmapSnapshot snapshot,
        HeatmapDisplayMode mode,
        string rangeLabel,
        string modeLabel)
    {
        const double cardWidth = 880;
        StackPanel root = new() { Margin = new Thickness(28, 24, 28, 22) };

        DockPanel header = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"KeyTrace · {rangeLabel} · {modeLabel}"),
            FontFamily = DarkTheme.UiFont,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkTheme.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        double accPct = snapshot.TotalHits > 0
            ? Math.Clamp((1.0 - snapshot.OverallMissRatio) * 100.0, 0.0, 100.0)
            : 100.0;
        TextBlock statsBadge = new()
        {
            Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{snapshot.TotalHits:N0} 键 · {snapshot.TotalMisses:N0} 错 · {accPct:0.0}%"),
            FontFamily = DarkTheme.MonoFont,
            FontSize = 12.5,
            Foreground = DarkTheme.GreenBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(statsBadge, Dock.Right);
        header.Children.Add(statsBadge);
        root.Children.Add(header);

        KeyboardHeatmapControl heatmap = new() { Width = cardWidth - 56 };
        heatmap.ForceLayoutForWidth(cardWidth - 56);
        heatmap.UpdateData(snapshot, mode);
        root.Children.Add(heatmap);

        KeyFrequencyHistogramControl histogram = new()
        {
            Width = cardWidth - 56,
            Height = 205,
            Margin = new Thickness(0, 18, 0, 0),
        };
        histogram.UpdateData(snapshot);
        root.Children.Add(histogram);

        Border outer = new()
        {
            Width = cardWidth,
            Background = DarkTheme.CanvasBgBrush,
            BorderBrush = DarkTheme.CanvasBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = root,
        };

        outer.Measure(new Size(cardWidth, double.PositiveInfinity));
        Size finalSize = new(cardWidth, outer.DesiredSize.Height);
        outer.Arrange(new Rect(finalSize));
        outer.UpdateLayout();

        heatmap.ForceLayoutForWidth(cardWidth - 56);
        heatmap.UpdateData(snapshot, mode);
        histogram.UpdateData(snapshot);
        outer.Measure(new Size(cardWidth, double.PositiveInfinity));
        finalSize = new Size(cardWidth, outer.DesiredSize.Height);
        outer.Arrange(new Rect(finalSize));
        outer.UpdateLayout();

        const double dpi = 192.0;
        const double scale = dpi / 96.0;
        RenderTargetBitmap rtb = new(
            (int)Math.Ceiling(finalSize.Width * scale),
            (int)Math.Ceiling(finalSize.Height * scale),
            dpi,
            dpi,
            PixelFormats.Pbgra32);
        rtb.Render(outer);

        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(filePath);
        encoder.Save(fs);
    }
}
