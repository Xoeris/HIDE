using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HIDE.Views;

/// <summary>
/// Loads bundled images at the size they are actually drawn at. The logo PNGs are huge (the welcome logo is 12500 × 5125 pixels, about
/// 256 MB once decoded) and are shown 16–48 pixels tall; drawing the original meant re-sampling that bitmap on every repaint of the area
/// around it, which is what made the whole editor area (and anything animating over it) so slow to paint.
/// </summary>
internal static class ImageAssets
{
    private static readonly Dictionary<(string, int), Bitmap> Cache = new();

    /// <summary>Decodes <paramref name="file"/> from resources/images to the given height (keeping the aspect ratio). Pick roughly three times
    /// the displayed height so it stays sharp on high-DPI screens.</summary>
    public static Bitmap Load(string file, int decodeHeight)
    {
        var key = (file, decodeHeight);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        using var stream = AssetLoader.Open(new Uri("avares://HIDE/resources/images/" + file));
        var bitmap = Bitmap.DecodeToHeight(stream, decodeHeight, BitmapInterpolationMode.HighQuality);
        Cache[key] = bitmap;
        return bitmap;
    }

    // Displayed height × 3.
    public static Bitmap WelcomeLogo() => Load("hide_logo_text.png", 144);      // shown 48 tall
    public static Bitmap WelcomeLiteLogo() => Load("hide_lite_logo_text.png", 144); // shown 48 tall
    public static Bitmap EffortIcon(bool max) => Load(max ? "assistant_logo_agent_max.png" : "assistant_logo_agent_pro.png", 54);   // shown 16–18 tall
    public static Bitmap AssistantEmptyLogo() => Load("assistant_logo_icon_black.png", 120);   // shown 40 tall
}
