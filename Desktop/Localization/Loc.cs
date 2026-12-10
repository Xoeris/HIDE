using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HIDE;

/// <summary>Interface language. The picked language is kept in %APPDATA%\HIDE\language.txt; the strings come from the embedded
/// Languages\&lt;code&gt;.json files (written by gen_languages.py) and fall back to English.</summary>
public static class Loc
{
    public sealed record Language(string Code, string Name);

    private static Dictionary<string, string> _en = new();
    private static Dictionary<string, string> _cur = new();
    private static string PrefPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "language.txt");

    public static IReadOnlyList<Language> Languages { get; private set; } = new[] { new Language("en", "English") };
    public static string Current { get; private set; } = "en";
    public static event Action? Changed;

    /// <summary>Loads the language list and the saved (or system) language. Call once at start-up.</summary>
    public static void Init()
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(Read("languages.json") ?? "[]");
            if (list is { Count: > 0 }) Languages = list.Select(d => new Language(d["code"], d["name"])).ToList();
        }
        catch { }
        _en = Parse(Read("en.json"));
        string code = "en";
        try { code = File.Exists(PrefPath) ? File.ReadAllText(PrefPath).Trim() : FromSystem(); } catch { }
        Apply(code, save: false);
    }

    public static void Set(string code) => Apply(code, save: true);

    /// <summary>The text for a key in the current language, else English, else <paramref name="fallback"/>, else the key.</summary>
    public static string T(string key, string? fallback = null) =>
        _cur.TryGetValue(key, out var v) ? v : _en.TryGetValue(key, out var e) ? e : fallback ?? key;

    private static void Apply(string code, bool save)
    {
        if (Languages.All(l => l.Code != code)) code = "en";
        Current = code;
        _cur = code == "en" ? _en : Parse(Read(code + ".json"));
        if (save)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(PrefPath)!); File.WriteAllText(PrefPath, code); } catch { }
        }
        Changed?.Invoke();
    }

    private static string FromSystem()
    {
        string two = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        if (two == "in") two = "id";       // legacy code for Indonesian
        return Languages.Any(l => l.Code == two) ? two : "en";
    }

    private static Dictionary<string, string> Parse(string? json)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json ?? "{}") ?? new(); } catch { return new(); }
    }

    private static string? Read(string file)
    {
        var asm = typeof(Loc).Assembly;
        string? res = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".Languages." + file, StringComparison.OrdinalIgnoreCase));
        if (res == null) return null;
        using var s = asm.GetManifestResourceStream(res)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
