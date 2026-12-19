using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using ActiproSoftware.UI.Avalonia.Media;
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
    private const string HighContrastSetting = "highContrast";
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

    /// <summary>Whether high contrast mode is enabled (off by default).</summary>
    public static bool LoadHighContrast() =>
        AppSettings.Get(HighContrastSetting) is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;

    /// <summary>Applies the saved accent, contrast and theme. Called once at start-up.</summary>
    public static void ApplySaved()
    {
        var accent = LoadAccent();
        var highContrast = LoadHighContrast();
        if (ModernTheme.TryGetCurrent(out var theme) && theme?.Definition is { } definition)
        {
            var changed = false;
            if (definition.AccentColorRampName != accent)
            {
                definition.AccentColorRampName = accent;
                changed = true;
            }
            var currentHighContrast = definition.ColorPaletteFactory is HighContrastColorPaletteFactory;
            if (currentHighContrast != highContrast)
            {
                definition.ColorPaletteFactory = CreatePaletteFactory(highContrast);
                changed = true;
            }
            if (changed)
                theme.RefreshResources();
        }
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

    public static bool LoadListSlotStyle() => AppSettings.GetString(SlotStyleSetting) == "list";

    public static void SaveListSlotStyle(bool list) =>
        AppSettings.Set(SlotStyleSetting, list ? "list" : "twoColumns");

    public static void ApplyTheme(ThemeVariant theme, bool persist = true)
    {
        if (Application.Current is { } app && app.RequestedThemeVariant != theme)
            app.RequestedThemeVariant = theme;
        if (!persist) return;
        AppSettings.Set(ThemeSetting, theme.Key.ToString());
    }

    public static void ApplyHighContrast(bool enabled, bool persist = true)
    {
        if (ModernTheme.TryGetCurrent(out var theme) && theme?.Definition is { } definition)
        {
            var current = definition.ColorPaletteFactory is HighContrastColorPaletteFactory;
            if (current != enabled)
            {
                definition.ColorPaletteFactory = CreatePaletteFactory(enabled);
                theme.RefreshResources();
            }
        }
        if (!persist) return;
        AppSettings.Set(HighContrastSetting, enabled);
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

    private static IColorPaletteFactory CreatePaletteFactory(bool highContrast) =>
        highContrast ? new HighContrastColorPaletteFactory() : new DefaultColorPaletteFactory();

    internal static UIColor AdjustColorForHighContrast(UIColor color, bool isNeutral)
    {
        // High contrast (equivalent to 100 on the 0..100 logarithmic scale): k = 2.0.
        const double k = 2.0;
        var l = Math.Clamp(color.HslLightness, 0.0, 1.0);

        double adjustedL;
        if (l <= 0.0)
        {
            adjustedL = 0.0;
        }
        else if (l >= 1.0)
        {
            adjustedL = 1.0;
        }
        else
        {
            // Log-odds S-curve: sigma(k * logit(L)) = L^k / (L^k + (1 - L)^k).
            var lk = l * l;
            var invL = 1.0 - l;
            adjustedL = lk / (lk + invL * invL);
        }

        // Use HSL so hue stays exact and RGB channels never overflow (Actipro's FromOklab
        // wraps out-of-gamut channels modulo 256).
        var saturation = isNeutral
            ? color.HslSaturation
            : Math.Clamp(color.HslSaturation * Math.Pow(k, 0.2), 0.0, 1.0);

        return UIColor.FromHsl(color.HslHue, saturation, Math.Clamp(adjustedL, 0.0, 1.0), color.Alpha);
    }

    private sealed class HighContrastColorPaletteFactory : IColorPaletteFactory
    {
        public ColorPalette Create()
        {
            var basePalette = new DefaultColorPaletteFactory().Create();
            var palette = new ColorPalette();
            foreach (var ramp in basePalette.Ramps)
            {
                var adjusted = new ColorRamp(ramp.Name, ramp.IsNeutral);
                foreach (var shade in ramp.Shades)
                    adjusted.Shades.Add(new ColorRampShade(shade.Number, AdjustColorForHighContrast(shade.Color, ramp.IsNeutral)));
                palette.Ramps.Add(adjusted);
            }
            return palette;
        }
    }
}
