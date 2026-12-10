using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace HIDE.Services;

/// <summary>
/// Light/Dark switching. The UI is authored with dark-theme colours; every colour is registered here as a live brush
/// (<see cref="Brush"/> in code, <c>{DynamicResource T_RRGGBB}</c> in XAML) and switching the theme recolours those same brush
/// instances in place, so open windows update without being rebuilt.
/// </summary>
public static class Theme
{
    public const string Key = "app.theme";
    public static bool IsLight { get; private set; }
    public static bool IsDeepBlue { get; private set; }
    public static event Action? Changed;

    private static readonly Dictionary<string, SolidColorBrush> Brushes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The live brush for a dark-theme colour written as #RRGGBB or #AARRGGBB.</summary>
    public static SolidColorBrush Brush(string darkHex)
    {
        darkHex = Normalize(darkHex);
        if (!Brushes.TryGetValue(darkHex, out var b))
            Brushes[darkHex] = b = new SolidColorBrush(Resolve(Color.Parse(darkHex)));
        return b;
    }

    /// <summary>Registers a brush under a XAML resource key for every colour the XAML uses.</summary>
    public static void RegisterResources(IResourceDictionary target, IEnumerable<string> darkHexes)
    {
        foreach (var h in darkHexes) target["T_" + Normalize(h).TrimStart('#')] = Brush(h);
    }

    public static Color Resolve(Color dark) => IsLight ? ToLight(dark) : IsDeepBlue ? ToDeepBlue(dark) : dark;

    public static void Apply(bool light) => Apply(light ? "Light" : "Dark");

    /// <summary>Mode is "Dark", "Light" or "DeepBlue" (dark with blue-tinted surfaces).</summary>
    public static void Apply(string mode)
    {
        bool light = string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase);
        IsLight = light;
        IsDeepBlue = string.Equals(mode, "DeepBlue", StringComparison.OrdinalIgnoreCase);
        foreach (var (hex, brush) in Brushes) brush.Color = Resolve(Color.Parse(hex));
        if (Application.Current != null) Application.Current.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        Changed?.Invoke();
    }

    public static void Initialize() => Apply(SettingsService.GetString(Key, "Dark"));

    private static string Normalize(string hex)
    {
        hex = hex.Trim().ToUpperInvariant();
        if (hex.Length == 4) hex = "#" + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
        return hex;
    }

    /// <summary>Neutral greys take a navy hue (surfaces more saturated than text); accents are untouched.</summary>
    private static Color ToDeepBlue(Color c)
    {
        var hsl = new HslColor(c);
        if (hsl.S >= 0.30) return c;
        double s = hsl.L < 0.5 ? 0.30 : 0.14;
        return new HslColor(c.A / 255.0, 218, s, hsl.L).ToRgb();
    }

    /// <summary>Neutral greys flip lightness (dark surfaces become light, light text becomes dark); saturated accents are darkened so they stay readable on white; translucent black shadows stay black.</summary>
    private static Color ToLight(Color c)
    {
        var hsl = new HslColor(c);
        double s = hsl.S, l = hsl.L;
        if (c.A < 255 && l < 0.02) return c;
        double nl = s < 0.30 ? 1.0 - l : l * 0.80;
        if (s < 0.30) nl = 0.03 + nl * 0.94;
        return new HslColor(c.A / 255.0, hsl.H, s, nl).ToRgb();
    }
}
