using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace HIDE.Services;

/// <summary>Small JSON-backed settings store (%APPDATA%\HIDE\settings.json). Ported subset of the WPF SettingsService.</summary>
public static class SettingsService
{
    public static class Keys
    {
        public const string EditorFontFamily = "editor.fontFamily";
        public const string EditorFontSize = "editor.fontSize";
        public const string EditorFontScale = "editor.fontScale";
        public const string EditorTabSize = "editor.tabSize";
        public const string EditorWordWrap = "editor.wordWrap";
    }

    private static readonly object Gate = new();
    private static Dictionary<string, JsonElement>? _values;

    static SettingsService() => MigrateLegacyAppDataDir();

    public static string FilePath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "settings.json");

    /// <summary>
    /// One-time carry-over of the settings folder from its older names (%APPDATA%\HIDE, then %APPDATA%\HIDE) to
    /// %APPDATA%\HIDE. When the new folder does not exist yet the old one is simply renamed (instant, even with
    /// gigabytes of models); otherwise missing files are copied in and the old folder is left untouched.
    /// Program.Main calls this before anything else touches the folder.
    /// </summary>
    internal static void MigrateLegacyAppDataDir()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string newDir = Path.Combine(appData, "HIDE");

            foreach (var legacyDir in new[] { Path.Combine(appData, "HIDE"), Path.Combine(appData, "HIDE") })
            {
                if (!Directory.Exists(legacyDir)) continue;
                if (!Directory.Exists(newDir))
                {
                    try { Directory.Move(legacyDir, newDir); continue; } catch { /* in use: fall back to copying */ }
                }
                Directory.CreateDirectory(newDir);
                foreach (var file in Directory.GetFiles(legacyDir, "*.*", SearchOption.AllDirectories))
                {
                    string dest = Path.Combine(newDir, Path.GetRelativePath(legacyDir, file));
                    if (File.Exists(dest)) continue;
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        File.Copy(file, dest);
                    }
                    catch { /* best-effort: skip files we can't read/write */ }
                }
            }
        }
        catch { /* legacy dir may be inaccessible entirely - nothing to migrate then */ }
    }

    /// <summary>Raised after a value is changed through <see cref="Set"/>.</summary>
    public static event Action<string>? Changed;

    private static Dictionary<string, JsonElement> Load()
    {
        lock (Gate)
        {
            if (_values != null) return _values;
            try
            {
                if (File.Exists(FilePath))
                    _values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(FilePath), new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch { }
            return _values ??= new Dictionary<string, JsonElement>();
        }
    }

    /// <summary>Drops the cache so the next read re-parses the file (used after the user edits settings.json by hand).</summary>
    public static void Reload() { lock (Gate) _values = null; }

    public static string GetString(string key, string fallback) =>
        Load().TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public static double GetDouble(string key, double fallback) =>
        Load().TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    public static int GetInt(string key, int fallback) =>
        Load().TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;

    public static bool GetBool(string key, bool fallback) =>
        Load().TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    public static void Set(string key, object value)
    {
        lock (Gate)
        {
            var d = Load();
            d[key] = JsonSerializer.SerializeToElement(value);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
        Changed?.Invoke(key);
    }
}
