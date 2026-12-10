using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HIDE.Extensibility
{
    public class SidebarPanelManifestEntry
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("icon")]
        public string Icon { get; set; } = string.Empty;

        [JsonPropertyName("side")]
        public string Side { get; set; } = "left";
    }

    public class ExtensionCommandManifestEntry
    {
        [JsonPropertyName("command")]
        public string Command { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("icon")]
        public string Icon { get; set; } = string.Empty;
    }

    public class ExtensionContributes
    {
        [JsonPropertyName("sidebarPanels")]
        public List<SidebarPanelManifestEntry> SidebarPanels { get; set; } = new();

        [JsonPropertyName("commands")]
        public List<ExtensionCommandManifestEntry> Commands { get; set; } = new();
    }

    public class ExtensionManifest
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("main")]
        public string Main { get; set; } = string.Empty;

        [JsonPropertyName("icon")]
        public string Icon { get; set; } = string.Empty;

        [JsonPropertyName("iconUrl")]
        public string IconUrl { get; set; } = string.Empty;

        [JsonPropertyName("contributes")]
        public ExtensionContributes Contributes { get; set; } = new();

        public static ExtensionManifest? LoadFromFile(string manifestPath)
        {
            if (!File.Exists(manifestPath)) return null;

            try
            {
                string json = File.ReadAllText(manifestPath);
                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                var manifest = JsonSerializer.Deserialize<ExtensionManifest>(json, options);
                if (manifest == null) return null;

                string? dir = Path.GetDirectoryName(manifestPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    ResolveManifestFromPackageJson(dir, manifest);
                }

                return manifest;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to parse extension manifest {manifestPath}: {ex.Message}");
                return null;
            }
        }

        private static void ResolveManifestFromPackageJson(string dir, ExtensionManifest manifest)
        {
            string pkgJsonPath = Path.Combine(dir, "package.json");
            if (!File.Exists(pkgJsonPath)) return;

            try
            {
                var nlsDict = LoadNlsDictionary(dir);
                using var doc = JsonDocument.Parse(File.ReadAllText(pkgJsonPath));
                var root = doc.RootElement;

                // If displayName is empty or contains %token%, resolve it
                if (root.TryGetProperty("displayName", out var dnProp))
                {
                    string rawDn = dnProp.GetString() ?? "";
                    manifest.DisplayName = ResolveNlsToken(rawDn, nlsDict, manifest.DisplayName);
                }

                if (root.TryGetProperty("description", out var descProp))
                {
                    string rawDesc = descProp.GetString() ?? "";
                    manifest.Description = ResolveNlsToken(rawDesc, nlsDict, manifest.Description);
                }

                if (root.TryGetProperty("contributes", out var contribProp))
                {
                    // Parse contributes.viewsContainers.activitybar
                    if (contribProp.TryGetProperty("viewsContainers", out var vcProp) &&
                        vcProp.TryGetProperty("activitybar", out var abProp) &&
                        abProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var container in abProp.EnumerateArray())
                        {
                            string id = container.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                            string title = container.TryGetProperty("title", out var tProp) ? tProp.GetString() ?? "" : "";
                            string icon = container.TryGetProperty("icon", out var iProp) ? iProp.GetString() ?? "" : "";

                            title = ResolveNlsToken(title, nlsDict, string.IsNullOrEmpty(manifest.DisplayName) ? manifest.Name : manifest.DisplayName);

                            if (!string.IsNullOrEmpty(id) && !manifest.Contributes.SidebarPanels.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)))
                            {
                                manifest.Contributes.SidebarPanels.Add(new SidebarPanelManifestEntry
                                {
                                    Id = id,
                                    DisplayName = title,
                                    Icon = icon,
                                    Side = "left"
                                });
                            }
                        }
                    }

                    // Parse contributes.commands
                    if (contribProp.TryGetProperty("commands", out var cmdsProp) && cmdsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var cmd in cmdsProp.EnumerateArray())
                        {
                            string cmdId = cmd.TryGetProperty("command", out var cProp) ? cProp.GetString() ?? "" : "";
                            string cmdTitle = cmd.TryGetProperty("title", out var tProp) ? tProp.GetString() ?? "" : "";
                            string cmdCat = cmd.TryGetProperty("category", out var catProp) ? catProp.GetString() ?? "" : "";
                            string cmdIcon = cmd.TryGetProperty("icon", out var icProp) ? icProp.GetString() ?? "" : "";

                            cmdTitle = ResolveNlsToken(cmdTitle, nlsDict, cmdId);
                            cmdCat = ResolveNlsToken(cmdCat, nlsDict, manifest.DisplayName);

                            if (!string.IsNullOrEmpty(cmdId) && !manifest.Contributes.Commands.Any(c => string.Equals(c.Command, cmdId, StringComparison.OrdinalIgnoreCase)))
                            {
                                manifest.Contributes.Commands.Add(new ExtensionCommandManifestEntry
                                {
                                    Command = cmdId,
                                    Title = cmdTitle,
                                    Category = cmdCat,
                                    Icon = cmdIcon
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ExtensionManifest] Failed to resolve package.json contributes: {ex.Message}");
            }
        }

        private static Dictionary<string, string> LoadNlsDictionary(string dir)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string nlsPath = Path.Combine(dir, "package.nls.json");
            if (!File.Exists(nlsPath)) return dict;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(nlsPath));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.GetString() ?? "";
                }
            }
            catch { }

            return dict;
        }

        private static string ResolveNlsToken(string raw, Dictionary<string, string> nls, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            if (raw.StartsWith('%') && raw.EndsWith('%') && raw.Length > 2)
            {
                string key = raw.Substring(1, raw.Length - 2);
                if (nls.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
            return raw;
        }
    }
}
