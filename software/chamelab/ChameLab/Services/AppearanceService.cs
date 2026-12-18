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
    public const string DefaultAccent = "Emerald";
    public static ThemeVariant DefaultTheme => ThemeVariant.Dark;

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
            _ => DefaultTheme,
        };
    }

    public static bool LoadLegacySlotStyle() => AppSettings.GetString(SlotStyleSetting) == "legacy";

    public static void SaveLegacySlotStyle(bool legacy) =>
        AppSettings.Set(SlotStyleSetting, legacy ? "legacy" : "modern");

    public static void ApplyTheme(ThemeVariant theme, bool persist = true)
    {
        if (Application.Current is { } app && app.RequestedThemeVariant != theme)
            app.RequestedThemeVariant = theme;
        if (!persist) return;
        AppSettings.Set(ThemeSetting, theme.Key.ToString());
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
