using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Markup;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace KeyTrace.Ui;

/// <summary>
/// 统一托管 WPF-UI 4.x（Windows 11 Fluent 2）全局暗色中性灰主题与原生控件样式。
/// 修正两点：
/// 1. 覆写纯正深炭中性灰底色，避免 Mica 透出壁纸产生发灰发蓝的脏底色；
/// 2. 统一中文字体为 Microsoft YaHei UI + Normal(400) 字重，根治 Medium(500) 下中文忽粗忽细。
/// </summary>
internal static class FluentThemeHost
{
    public static readonly FontFamily CleanUiFont = new("Microsoft YaHei UI, Segoe UI");
    public static readonly FontFamily CleanNumFont = new("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
    public static readonly SolidColorBrush ShellCharcoal = Freeze(0x1C, 0x1C, 0x1C);
    public static readonly SolidColorBrush CanvasCharcoal = Freeze(0x22, 0x22, 0x22);
    public static readonly SolidColorBrush CardCharcoal = Freeze(0x2A, 0x2A, 0x2A);
    public static readonly SolidColorBrush CardHoverCharcoal = Freeze(0x31, 0x31, 0x31);
    public static readonly SolidColorBrush CardStrokeSubtle = Freeze(0x36, 0x36, 0x36);
    public static readonly SolidColorBrush TextPrimary = Freeze(0xF3, 0xF3, 0xF3);
    public static readonly SolidColorBrush TextSecondary = Freeze(0x9E, 0x9E, 0x9E);
    public static readonly SolidColorBrush TextTertiary = Freeze(0x76, 0x76, 0x76);

    private static bool _initialized;

    public static void EnsureInitialized(Application app)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        bool hasThemes = false;
        bool hasControls = false;
        foreach (ResourceDictionary dict in app.Resources.MergedDictionaries)
        {
            if (dict is ThemesDictionary) hasThemes = true;
            if (dict is ControlsDictionary) hasControls = true;
        }

        if (!hasThemes)
        {
            app.Resources.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        }

        if (!hasControls)
        {
            app.Resources.MergedDictionaries.Add(new ControlsDictionary());
        }

        ApplicationThemeManager.Apply(
            ApplicationTheme.Dark,
            WindowBackdropType.None,
            updateAccent: true);

        // 覆写为纯正深炭中性灰（对标 DeskBox / 原生深色 Win11 设置，彻底消除发灰发蓝）
        app.Resources["ApplicationBackgroundBrush"] = ShellCharcoal;
        app.Resources["SolidBackgroundFillColorBaseBrush"] = ShellCharcoal;
        app.Resources["SolidBackgroundFillColorSecondaryBrush"] = CanvasCharcoal;
        app.Resources["LayerFillColorDefaultBrush"] = CanvasCharcoal;
        app.Resources["CardBackgroundFillColorDefaultBrush"] = CardCharcoal;
        app.Resources["CardBackgroundFillColorSecondaryBrush"] = CardHoverCharcoal;
        app.Resources["CardStrokeColorDefaultBrush"] = CardStrokeSubtle;
        app.Resources["TextFillColorPrimaryBrush"] = TextPrimary;
        app.Resources["TextFillColorSecondaryBrush"] = TextSecondary;
        app.Resources["TextFillColorTertiaryBrush"] = TextTertiary;
        app.Resources["ControlFillColorDefaultBrush"] = Freeze(0x32, 0x32, 0x32);
        app.Resources["ControlFillColorSecondaryBrush"] = Freeze(0x3A, 0x3A, 0x3A);
        app.Resources["ControlStrokeColorDefaultBrush"] = Freeze(0x42, 0x42, 0x42);
    }

    public static FontIcon CreateIcon(string glyph, double size = 16) => new()
    {
        FontFamily = DarkTheme.IconFont,
        Glyph = glyph,
        FontSize = size,
        Foreground = TextPrimary,
    };

    public static CardControl CreateSettingCard(
        string glyph,
        string title,
        string? description,
        object rightContent,
        double bottomMargin = 4)
    {
        StackPanel header = new() { VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new WpfTextBlock
        {
            Text = title,
            FontFamily = CleanUiFont,
            FontSize = 14,
            FontWeight = FontWeights.Normal,
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.Wrap,
        });

        if (!string.IsNullOrWhiteSpace(description))
        {
            header.Children.Add(new WpfTextBlock
            {
                Text = description,
                FontFamily = CleanUiFont,
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return new CardControl
        {
            Icon = CreateIcon(glyph, 18),
            Header = header,
            Content = rightContent,
            Background = CardCharcoal,
            BorderBrush = CardStrokeSubtle,
            Margin = new Thickness(0, 0, 0, bottomMargin),
            Padding = new Thickness(16, 13, 16, 13),
        };
    }

    public static ToggleSwitch CreateToggle(bool isChecked) => new()
    {
        IsChecked = isChecked,
        OnContent = "开",
        OffContent = "关",
        FontFamily = CleanUiFont,
        FontWeight = FontWeights.Normal,
        Foreground = TextPrimary,
    };

    public static WpfTextBlock CreatePageTitle(string text) => new()
    {
        Text = text,
        FontFamily = CleanUiFont,
        FontSize = 24,
        FontWeight = FontWeights.Bold,
        Foreground = TextPrimary,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static Brush ResolveBrush(string resourceKey, Brush fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush b)
        {
            return b;
        }

        return fallback;
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b, byte a = 0xFF)
    {
        SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
