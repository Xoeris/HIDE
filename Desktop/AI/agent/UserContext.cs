using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HIDE.Services;

namespace HIDE.AI.Agent
{
    public sealed record SkillInfo(string Name, string Description, string Path, bool FromWorkspace);

    public sealed record LocalSlashResult(bool Handled, string? Response, string? ExpandedPrompt);

    /// <summary>
    /// What the developer has told Assistant to remember or know how to do, driven by Settings → Memories / Skills / Commands:
    /// <list type="bullet">
    /// <item><b>Memories</b> — short facts in <c>%APPDATA%\HIDE\memories.json</c>, added with <c>/learn</c> and shown to the model on every turn.</item>
    /// <item><b>Skills</b> — Markdown files (<c>SKILL.md</c> or any <c>*.md</c>) the model is told about and can read when a task matches.</item>
    /// <item><b>Custom commands</b> — entries in <c>commands.aliases</c> that have a <c>prompt</c> template become slash commands.</item>
    /// </list>
    /// </summary>
    public static class UserContext
    {
        private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static string MemoriesPath { get; } = System.IO.Path.Combine(AppData, "HIDE", "memories.json");
        public static string GlobalSkillsDir { get; } = System.IO.Path.Combine(AppData, "HIDE", "skills");

        private const int MaxMemoriesInPrompt = 40, MaxSectionChars = 6000;

        // ---- memories ------------------------------------------------------------

        public static bool MemoriesEnabled => SettingsService.GetBool("memories.enabled", true);

        public static List<string> ReadMemories()
        {
            var list = new List<string>();
            try
            {
                if (!File.Exists(MemoriesPath)) return list;
                if (JsonNode.Parse(File.ReadAllText(MemoriesPath)) is JsonArray arr)
                    foreach (var n in arr)
                    {
                        // Entries are plain strings or { "text": "..." } objects (both are accepted so a hand-edited file keeps working).
                        string? t = n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?["text"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(t)) list.Add(t.Trim());
                    }
            }
            catch { }
            return list;
        }

        public static void AddMemory(string text)
        {
            var all = ReadMemories();
            if (all.Any(m => string.Equals(m, text, StringComparison.OrdinalIgnoreCase))) return;
            all.Add(text.Trim());
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(MemoriesPath)!);
            File.WriteAllText(MemoriesPath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }

        // ---- skills --------------------------------------------------------------

        public static bool SkillsEnabled => SettingsService.GetBool("skills.enabled", true);

        public static List<SkillInfo> DiscoverSkills(string? workspace)
        {
            var found = new List<SkillInfo>();
            if (!SkillsEnabled) return found;
            Scan(GlobalSkillsDir, false, found);
            if (SettingsService.GetBool("skills.autoDiscover", true) && !string.IsNullOrEmpty(workspace))
                Scan(System.IO.Path.Combine(workspace, ".hide", "skills"), true, found);
            return found;
        }

        private static void Scan(string dir, bool workspace, List<SkillInfo> into)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories).Take(200))
                {
                    var (name, desc) = ReadHeader(file);
                    if (into.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;   // a workspace skill never shadows a global one silently
                    into.Add(new SkillInfo(name, desc, file, workspace));
                }
            }
            catch { }
        }

        /// <summary>Reads <c>name:</c>/<c>description:</c> from YAML-style front matter; falls back to the folder/file name and first line.</summary>
        private static (string name, string description) ReadHeader(string file)
        {
            string fallback = string.Equals(System.IO.Path.GetFileName(file), "SKILL.md", StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file)) ?? "skill"
                : System.IO.Path.GetFileNameWithoutExtension(file);
            string name = fallback, desc = "";
            try
            {
                var lines = File.ReadLines(file).Take(40).ToList();
                bool fm = lines.Count > 0 && lines[0].Trim() == "---";
                foreach (var raw in fm ? lines.Skip(1).TakeWhile(l => l.Trim() != "---") : Enumerable.Empty<string>())
                {
                    int c = raw.IndexOf(':');
                    if (c <= 0) continue;
                    string k = raw[..c].Trim().ToLowerInvariant(), v = raw[(c + 1)..].Trim().Trim('"', '\'');
                    if (k == "name" && v.Length > 0) name = v;
                    else if (k == "description") desc = v;
                }
                if (desc.Length == 0)
                    desc = lines.Skip(fm ? lines.FindIndex(1, l => l.Trim() == "---") + 1 : 0).FirstOrDefault(l => l.Trim().Length > 0 && !l.StartsWith("---"))?.Trim().TrimStart('#', ' ') ?? "";
            }
            catch { }
            return (name, desc.Length > 200 ? desc[..200] : desc);
        }

        // ---- prompt section ------------------------------------------------------

        /// <summary>The block appended to Assistant's system prompt, or "" when there is nothing to say.</summary>
        public static string BuildPromptSection(string? workspace)
        {
            var sb = new StringBuilder();

            if (MemoriesEnabled)
            {
                var mem = ReadMemories();
                if (mem.Count > 0)
                {
                    sb.AppendLine("## Memories (facts the developer asked you to remember; treat them as true unless the user contradicts them)");
                    foreach (var m in mem.Skip(Math.Max(0, mem.Count - MaxMemoriesInPrompt))) sb.AppendLine("- " + m);
                    sb.AppendLine();
                }
            }

            var skills = DiscoverSkills(workspace);
            if (skills.Count > 0)
            {
                sb.AppendLine("## Available Skills (playbooks the developer wrote; when the task matches one, read its file with the read tool and follow it)");
                foreach (var s in skills) sb.AppendLine($"- {s.Name}: {s.Description} [{s.Path}]");
                sb.AppendLine();
            }

            return sb.Length > MaxSectionChars ? sb.ToString(0, MaxSectionChars) + "\n" : sb.ToString();
        }

        // ---- slash commands ------------------------------------------------------

        public static bool SlashEnabled => SettingsService.GetBool("commands.slashEnabled", true);

        /// <summary>
        /// Handles the commands that belong to these settings (/learn, /memories, /skills) and expands custom commands from
        /// <c>commands.aliases</c>. Anything else is left for the regular slash processor.
        /// </summary>
        public static LocalSlashResult HandleSlash(string input, string? workspace)
        {
            string trimmed = input.Trim();
            var parts = trimmed.Split(new[] { ' ' }, 2);
            string cmd = parts[0].ToLowerInvariant(), arg = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "/learn":
                    if (!MemoriesEnabled) return new(true, "Memories are turned off (Settings → Memories).", null);
                    if (arg.Length == 0) return new(true, "Usage: /learn <something to remember>", null);
                    AddMemory(arg);
                    return new(true, $"Remembered: {arg}", null);
                case "/memories":
                {
                    if (!MemoriesEnabled) return new(true, "Memories are turned off (Settings → Memories).", null);
                    var mem = ReadMemories();
                    return new(true, mem.Count == 0 ? "No memories saved yet. Use /learn <text> to add one."
                        : "Memories:\n" + string.Join("\n", mem.Select((m, i) => $"{i + 1}. {m}")), null);
                }
                case "/skills":
                {
                    if (!SkillsEnabled) return new(true, "Skills are turned off (Settings → Skills).", null);
                    var skills = DiscoverSkills(workspace);
                    return new(true, skills.Count == 0
                        ? $"No skills found. Put a SKILL.md (or any .md) under {GlobalSkillsDir}" + (workspace != null ? " or .hide/skills in this workspace." : ".")
                        : "Skills:\n" + string.Join("\n", skills.Select(s => $"- {s.Name}: {s.Description}")), null);
                }
            }

            foreach (var (name, template) in CustomCommands())
                if (name.Equals(cmd, StringComparison.OrdinalIgnoreCase))
                    return new(false, null, template.Contains("{args}") ? template.Replace("{args}", arg) : (arg.Length > 0 ? template + "\n\n" + arg : template));

            return new(false, null, null);
        }

        /// <summary>Entries of <c>commands.aliases</c> that carry a <c>prompt</c> template: [{ "command": "/review", "prompt": "Review {args}" }].</summary>
        private static IEnumerable<(string name, string template)> CustomCommands()
        {
            string raw = SettingsService.GetString("commands.aliases", "");
            if (string.IsNullOrWhiteSpace(raw)) yield break;
            JsonNode? root;
            try { root = JsonNode.Parse(raw); } catch { yield break; }
            if (root is not JsonArray arr) yield break;
            foreach (var n in arr)
            {
                string? c = n?["command"]?.GetValue<string>(), p = n?["prompt"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(c) && !string.IsNullOrWhiteSpace(p)) yield return (c!.Trim(), p!);
            }
        }
    }
}
