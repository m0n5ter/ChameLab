using System;
using System.Collections.Generic;
using System.Linq;
using ActiproSoftware.UI.Avalonia.Themes;
using ActiproSoftware.UI.Avalonia.Themes.Generation;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace ChameLab.Services;

/// <summary>One choosable Actipro accent color ramp, with a swatch for the picker.</summary>
public sealed record AccentOption(string Name, IBrush Swatch);

/// <summary>
/// App-side appearance preferences (not device settings). The accent is an
/// Actipro color ramp name, applied by regenerating the ModernTheme resources.
/// The light / dark choice is the application's requested theme variant.
/// </summary>
public static class AppearanceService
{
    private const string AccentSetting = "accent";
    private const string ThemeSetting = "theme";
    private const string SlotStyleSetting = "slotListStyle";

    // Neutral Actipro surface keys used by expanders, popups, search/edit fields, lists and headers.
    // Pure Dark overrides them to true black; every other theme restores its own value.
    private static readonly string[] SurfaceResourceKeys =
    [
        "BackgroundBrush", "ButtonBackgroundBrush", "Container1BackgroundBrush",
        "Container2BackgroundBrush", "Container3BackgroundBrush", "Container4BackgroundBrush",
        "Container5BackgroundBrush", "ControlBackgroundBrush", "DefaultBackgroundBrush",
        "DockHostBackgroundBrush", "EditBackgroundBrush", "ExpanderBackgroundBrush",
        "ExpanderHeaderBackgroundBrush", "ListBackgroundBrush", "ListGroupingBackgroundBrush",
        "ListHeaderBackgroundBrush", "ListItemBackgroundBrush", "MenuItemBackgroundBrush",
        "MenuPopupBackgroundBrush", "NavigationPageHeaderBackgroundBrush", "NotificationBackgroundBrush",
        "PopupBackgroundBrush", "SegmentGroupBackgroundBrush", "SplitViewPaneBackgroundBrush",
        "StatusBarBackgroundBrush", "TabControlBackgroundBrush", "TabItemBackgroundBrush",
        "TitleBarBackgroundBrush", "ToolBarBackgroundBrush", "ToolBarGalleryBackgroundBrush",
        "ToolBarGalleryItemBackgroundBrush", "ToolTipBackgroundBrush",
        "DockGuideArrowBackgroundBrush", "DockGuideBackgroundBrush", "DockGuideGlyphBackgroundBrush",
        "GridSplitterBackgroundBrush", "KeyTipBackgroundBrush", "MenuSeparatorBackgroundBrush",
        "PopupResizeGripBackgroundBrush", "ProgressBarBackgroundBrush",
        "RibbonFooterControlBackgroundBrush", "RibbonGroupSeparatorBackgroundBrush",
        "RibbonTabControlBackgroundBrush", "RibbonToolBarTrayBackgroundBrush",
        "ScrollBarBackgroundBrush", "ScrollBarButtonBackgroundBrush",
        "ScrollViewerScrollBarSeparatorBackgroundBrush", "SliderTrackBackgroundBrush",
    ];
    public const string DefaultAccent = "Emerald";
    public static ThemeVariant DefaultTheme => ThemeVariant.Dark;

    /// <summary>Dark variant with every large surface forced to true black (AMOLED friendly).</summary>
    public static ThemeVariant PureDarkVariant { get; } = new("PureDark", ThemeVariant.Dark);
    public static bool IsPureDark { get; private set; }

    /// <summary>Every Actipro hue, with its mid (500) shade as the swatch color.</summary>
    public static IReadOnlyList<AccentOption> Accents => field ??= BuildAccents();

    private static IReadOnlyList<AccentOption> BuildAccents()
    {
        var palette = new DefaultColorPaletteFactory().Create();
        return Enum.GetValues<Hue>()
            .Select(hue => (hue, ramp: palette.Ramps[hue]))
            .Where(x => x.ramp is not null)
            .Select(x => new AccentOption(x.hue.ToString(),
                new SolidColorBrush(x.ramp!.Shades.Resolve(500).Color.ToRgb())))
            .ToArray();
    }

    /// <summary>The saved accent name, or the default when none is saved or it is unknown.</summary>
    public static string LoadAccent()
    {
        var saved = AppSettings.GetString(AccentSetting);
        return Accents.Any(a => a.Name == saved) ? saved! : DefaultAccent;
    }

    /// <summary>Applies the saved accent and theme. Called once at start-up.</summary>
    public static void ApplySaved()
    {
        Apply(LoadAccent(), persist: false);
        ApplyTheme(LoadTheme(), persist: false);
    }

    /// <summary>The saved theme variant, or the default when none is saved or it is unknown.</summary>
    public static ThemeVariant LoadTheme()
    {
        return AppSettings.GetString(ThemeSetting) switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            "Default" => ThemeVariant.Default,
            "PureDark" => PureDarkVariant,
            _ => DefaultTheme,
        };
    }

    public static bool LoadListSlotStyle() => AppSettings.GetString(SlotStyleSetting) == "list";

    public static void SaveListSlotStyle(bool list) =>
        AppSettings.Set(SlotStyleSetting, list ? "list" : "twoColumns");

    public static void ApplyTheme(ThemeVariant theme, bool persist = true)
    {
        IsPureDark = ReferenceEquals(theme, PureDarkVariant) || theme.Key == PureDarkVariant.Key;
        if (Application.Current is { } app)
        {
            if (app.RequestedThemeVariant != theme) app.RequestedThemeVariant = theme;
            // DynamicResource consumers pick these up immediately, including open views/modals.
            var surface = IsPureDark ? Colors.Black
                : theme == ThemeVariant.Light ? Colors.White
                : Color.FromRgb(20, 23, 26);
            app.Resources["SurfaceBrush"] = new SolidColorBrush(surface);
            app.Resources["ScrimBrush"] = new SolidColorBrush(IsPureDark ? Colors.Black : Color.FromArgb(128, 0, 0, 0));
            // Override the theme's neutral surfaces only in Pure Dark; removing the keys lets
            // Actipro's own theme values come back for System/Light/Dark.
            foreach (var key in SurfaceResourceKeys)
            {
                if (IsPureDark) app.Resources[key] = new SolidColorBrush(Colors.Black);
                else app.Resources.Remove(key);
            }
        }
        if (!persist) return;
        AppSettings.Set(ThemeSetting, IsPureDark ? "PureDark" : theme.Key.ToString());
    }

    public static void Apply(string name, bool persist = true)
    {
        if (ModernTheme.TryGetCurrent(out var theme) && theme?.Definition is { } definition
            && definition.AccentColorRampName != name)
        {
            definition.AccentColorRampName = name;
            theme.RefreshResources();
        }
        if (!persist) return;
        AppSettings.Set(AccentSetting, name);
    }
}
