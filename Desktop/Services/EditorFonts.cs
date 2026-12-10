using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;

namespace HIDE.Services;

/// <summary>The fonts offered for the editor: the ones shipped in resources/fonts plus the common code fonts found on this system.</summary>
public static class EditorFonts
{
    public const string Default = "Clear Sans";

    /// <summary>Base families of the bundled font files (weights such as Light/Medium are picked by the renderer, not listed separately).</summary>
    public static readonly string[] Bundled =
    {
        "Clear Sans", "Stack Sans Text", "Stack Sans Notch", "Stack Sans Headline", "Story Master Display", "Toronto", "J Audio Cassette",
    };

    private static readonly string[] CodeFonts =
    {
        "Cascadia Code", "Cascadia Mono", "Consolas", "JetBrains Mono", "Fira Code", "Source Code Pro", "Courier New", "Lucida Console",
        "Menlo", "Monaco", "SF Mono", "DejaVu Sans Mono", "Liberation Mono", "Ubuntu Mono", "Noto Sans Mono",
    };

    public static IEnumerable<string> BundledFiles()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "resources", "fonts");
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
            : Enumerable.Empty<string>();
    }

    /// <summary>Bundled fonts first, then the code fonts installed on this machine; the currently saved value is always kept in the list.</summary>
    public static string[] Available(string? current)
    {
        var system = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try { foreach (var f in FontManager.Current.SystemFonts) system.Add(f.Name); } catch { }

        var list = new List<string>(Bundled);
        list.AddRange(CodeFonts.Where(system.Contains));
        if (!string.IsNullOrWhiteSpace(current) && !list.Contains(current, StringComparer.OrdinalIgnoreCase)) list.Add(current);
        return list.ToArray();
    }
}
