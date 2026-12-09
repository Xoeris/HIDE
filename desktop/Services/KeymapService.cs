using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Input;

namespace HIDE.Services;

/// <summary>One key press with its modifiers. A gesture is one step, or two for a chord such as "Ctrl+K Ctrl+O".</summary>
public readonly record struct KeyStep(Key Key, KeyModifiers Mods)
{
    public bool IsFunctionKey => Key is >= Key.F1 and <= Key.F24;
}

/// <summary>
/// Loads a keymap profile (Keymaps/&lt;profile&gt;.json: command id → gesture text) and turns the gesture text into <see cref="KeyStep"/>s
/// (ported from the WPF KeymapService). Gestures that cannot be parsed and gestures shared by several commands are collected so
/// the UI can report them instead of silently doing nothing.
/// </summary>
public sealed class KeymapService
{
    public static KeymapService Instance { get; } = new();

    public const string DefaultProfile = "xoeris-default";

    private readonly Dictionary<string, string> _gestures = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _unparsed = new(), _conflicts = new();

    public string Profile { get; private set; } = DefaultProfile;
    /// <summary>Command id → gesture text as written in the profile ("" when the command has no shortcut).</summary>
    public IReadOnlyDictionary<string, string> Gestures => _gestures;
    public IReadOnlyList<string> Unparsed => _unparsed;
    /// <summary>"Ctrl+K → id1, id2" lines for every gesture bound to more than one command.</summary>
    public IReadOnlyList<string> Conflicts => _conflicts;

    public const string OverridesKey = "keybindings.overrides";

    /// <summary>The user's own bindings (command id → gesture, "" meaning unbound), stored in settings and layered over the profile.</summary>
    public static Dictionary<string, string> LoadOverrides()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(SettingsService.GetString(OverridesKey, "{}")) ?? new(); }
        catch { return new(); }
    }

    public static void SetOverride(string id, string gesture)
    {
        var o = LoadOverrides();
        o[id] = gesture;
        SettingsService.Set(OverridesKey, JsonSerializer.Serialize(o));
    }

    public static void ClearOverride(string id)
    {
        var o = LoadOverrides();
        if (o.Remove(id)) SettingsService.Set(OverridesKey, JsonSerializer.Serialize(o));
    }

    public static IReadOnlyList<string> AvailableProfiles()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Keymaps");
        var found = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList() : new List<string>();
        return found.Count > 0 ? found : new List<string> { DefaultProfile, "vscode-compat" };
    }

    public void Load(string profile)
    {
        Profile = profile;
        _gestures.Clear(); _unparsed.Clear(); _conflicts.Clear();
        var path = Path.Combine(AppContext.BaseDirectory, "Keymaps", profile + ".json");
        if (!File.Exists(path) && profile != DefaultProfile) { Load(DefaultProfile); return; }
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (dict != null) foreach (var kv in dict) _gestures[kv.Key] = kv.Value ?? "";
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Keymap '{profile}' failed to load: {ex.Message}"); }
        foreach (var kv in LoadOverrides()) _gestures[kv.Key] = kv.Value ?? "";   // the user's edits win over the profile

        var byGesture = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, g) in _gestures)
        {
            if (string.IsNullOrWhiteSpace(g)) continue;
            if (Parse(g) == null) { _unparsed.Add($"{id} ({g})"); continue; }
            var norm = string.Join(' ', Parse(g)!.Select(Format));
            if (!byGesture.TryGetValue(norm, out var list)) byGesture[norm] = list = new List<string>();
            list.Add(id);
        }
        foreach (var (g, ids) in byGesture)
            if (ids.Count > 1) _conflicts.Add($"{g} → {string.Join(", ", ids)}");
    }

    /// <summary>Parses "Ctrl+Shift+F5", "Ctrl+=", "Ctrl++", "Ctrl+K Ctrl+O". Returns null when any part is not understood.</summary>
    public static KeyStep[]? Parse(string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return null;
        var steps = new List<KeyStep>();
        foreach (var part in gesture.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var mods = KeyModifiers.None;
            string keyText = part;
            // A trailing '+' is the key itself ("Ctrl++"), so only split on '+' that is not the last character.
            while (true)
            {
                int plus = keyText.IndexOf('+');
                if (plus <= 0 || plus == keyText.Length - 1 && keyText.Length == 1) break;
                var mod = keyText[..plus];
                var m = mod.ToLowerInvariant() switch
                {
                    "ctrl" or "control" => KeyModifiers.Control,
                    "shift" => KeyModifiers.Shift,
                    "alt" => KeyModifiers.Alt,
                    "win" or "meta" or "cmd" => KeyModifiers.Meta,
                    _ => (KeyModifiers?)null,
                };
                if (m == null) return null;
                mods |= m.Value;
                keyText = keyText[(plus + 1)..];
            }
            var key = ParseKey(keyText);
            if (key == null) return null;
            steps.Add(new KeyStep(key.Value, mods));
        }
        return steps.Count is 1 or 2 ? steps.ToArray() : null;
    }

    private static Key? ParseKey(string t)
    {
        if (t.Length == 1)
        {
            char c = char.ToUpperInvariant(t[0]);
            if (c is >= 'A' and <= 'Z') return (Key)((int)Key.A + (c - 'A'));
            if (c is >= '0' and <= '9') return (Key)((int)Key.D0 + (c - '0'));
            return c switch
            {
                '=' or '+' => Key.OemPlus, '-' => Key.OemMinus, '.' => Key.OemPeriod, ',' => Key.OemComma, '/' => Key.OemQuestion,
                ';' => Key.OemSemicolon, '\'' => Key.OemQuotes, '[' => Key.OemOpenBrackets, ']' => Key.OemCloseBrackets,
                '\\' => Key.OemPipe, '`' => Key.OemTilde, _ => null,
            };
        }
        return Enum.TryParse<Key>(t, true, out var k) ? k : null;
    }

    public static string Format(KeyStep s)
    {
        var parts = new List<string>();
        if (s.Mods.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (s.Mods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (s.Mods.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (s.Mods.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(s.Key switch
        {
            Key.OemPlus => "=", Key.OemMinus => "-", Key.OemPeriod => ".", Key.OemComma => ",", Key.OemQuestion => "/",
            Key.OemSemicolon => ";", Key.OemQuotes => "'", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
            Key.OemPipe => "\\", Key.OemTilde => "`", >= Key.D0 and <= Key.D9 => ((int)s.Key - (int)Key.D0).ToString(),
            _ => s.Key.ToString(),
        });
        return string.Join('+', parts);
    }
}
