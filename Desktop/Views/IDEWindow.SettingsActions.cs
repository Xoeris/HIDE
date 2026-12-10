using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>The buttons on the Settings pages: open a file or folder, test a connection, rebuild the index, clear a cache.</summary>
public partial class IDEWindow
{
    private static string AppDataDir(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE" }.Concat(parts).ToArray());

    private const string DefaultMcpJson = "{\n  \"mcpServers\": {\n    \"filesystem\": {\n      \"command\": \"npx\",\n      \"args\": [\"-y\", \"@modelcontextprotocol/server-filesystem\", \".\"]\n    }\n  }\n}";

    private async Task<string?> RunSettingsActionAsync(string id)
    {
        switch (id)
        {
            case "settings.openJson":
                CloseShell(); OpenSettingsFile(); return null;

            case "keybindings.openJson":
            {
                string path = AppDataDir("keybindings.json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path)) File.WriteAllText(path, "[\n  // HIDE Custom Keybindings\n]\n");
                CloseShell(); OpenDocument(path, preview: false); return null;
            }

            case "mcp.reset":
                SettingsService.Set("mcp.configJson", DefaultMcpJson);
                _settingsView?.Select("MCP");   // rebuild the page so the text box shows the default
                return "Default MCP configuration restored.";

            case "ollama.test":
            {
                string url = SettingsService.GetString("models.ollamaUrl", "http://localhost:11434").Trim();
                if (url.Length == 0) url = "http://localhost:11434";
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                    using var resp = await http.GetAsync(url.TrimEnd('/') + "/api/tags");
                    if (!resp.IsSuccessStatusCode) return $"Offline — the endpoint answered {(int)resp.StatusCode}.";
                    int n = 0;
                    try { using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()); if (doc.RootElement.TryGetProperty("models", out var m)) n = m.GetArrayLength(); } catch { }
                    StatusText.Text = $"Ollama service verified at {url}";
                    return $"Online — {n} model{(n == 1 ? "" : "s")} available.";
                }
                catch (Exception ex) { StatusText.Text = $"Could not reach Ollama at {url}"; return "Offline — " + ex.Message; }
            }

            case "browser.clearCache":
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HIDE", "EBWebView");
                try
                {
                    if (!Directory.Exists(dir)) return "The browser cache is already empty.";
                    Directory.Delete(dir, true);
                    return "Browser cache cleared.";
                }
                catch (Exception ex) { return "Could not clear the cache while the browser is in use: " + ex.Message; }
            }

            case "index.rebuild":
                if (_workspacePath == null) return "Open a folder first.";
                StartIndexing();
                return "Rebuilding the index in the background…";

            case "docs.openFolder": return OpenFolderIn(AppDataDir("docs"));
            case "skills.openFolder":
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config", "plugins");
                return OpenFolderIn(Directory.Exists(dir) ? dir : AppDataDir("skills"));
            }

            case "memories.clear":
            {
                string file = AppDataDir("memories.json");
                if (!File.Exists(file)) return "There are no learned memories.";
                if (!await ConfirmAsync("Clear every learned memory? Assistant will forget these facts.", "Clear Memories", "Clear")) return null;
                try { File.Delete(file); return "Persistent memories cleared."; }
                catch (Exception ex) { return "Failed clearing memories: " + ex.Message; }
            }
        }
        return null;
    }

    private static string? OpenFolderIn(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            return null;
        }
        catch (Exception ex) { return "Could not open the folder: " + ex.Message; }
    }
}
