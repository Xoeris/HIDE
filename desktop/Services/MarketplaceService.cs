using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using HIDE.Models;

namespace HIDE.Services;

/// <summary>
/// Extension catalog + install/uninstall (ported from the WPF MarketplaceService). Queries the VS Code gallery, installs a
/// VSIX by unpacking it into %APPDATA%\HIDE\extensions\&lt;id&gt;. Headless: the window maps results onto the UI thread.
/// </summary>
public sealed class MarketplaceService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static string ExtensionsDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "extensions");

    /// <summary>Extension ids that are installed on disk (directory name == marketplace id).</summary>
    public static Dictionary<string, string> InstalledVersions()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(ExtensionsDir)) return map;
        foreach (var dir in Directory.GetDirectories(ExtensionsDir))
        {
            if (File.Exists(Path.Combine(dir, ".uninstalled"))) continue;
            map[Path.GetFileName(dir)] = ReadManifest(dir).version;
        }
        return map;
    }

    private static (string name, string version, string description) ReadManifest(string dir)
    {
        foreach (var file in new[] { "package.json", "extension.json" })
        {
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                string Get(string k) => doc.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var name = Get("displayName"); if (name.Length == 0 || name.StartsWith('%')) name = Get("name");
                var desc = Get("description"); if (desc.StartsWith('%')) desc = "";
                return (name, Get("version") is { Length: > 0 } ver ? ver : "1.0.0", desc);
            }
            catch { }
        }
        return (Path.GetFileName(dir), "1.0.0", "");
    }

    public async Task<List<MarketplaceItem>> SearchAsync(string? query, string? category, bool installedOnly)
    {
        var installed = InstalledVersions();
        var items = new List<MarketplaceItem>();

        if (!installedOnly)
        {
            try { items.AddRange(await QueryGalleryAsync(query, category)); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Marketplace query failed: " + ex.Message); }
        }

        foreach (var it in items) Apply(it, installed);

        // Installed extensions that the search did not return (or the whole list for the Installed tab).
        foreach (var (id, ver) in installed)
        {
            if (items.Any(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase))) continue;
            var (name, _, desc) = ReadManifest(Path.Combine(ExtensionsDir, id));
            if (!string.IsNullOrWhiteSpace(query) &&
                !(name + " " + id).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var it = new MarketplaceItem { Id = id, Name = id, DisplayName = name, Version = ver, Author = "Installed", Description = desc, Category = "Installed" };
            Apply(it, installed);
            items.Add(it);
        }

        return installedOnly ? items.Where(i => i.IsInstalled).ToList() : items;
    }

    public static void Apply(MarketplaceItem it, Dictionary<string, string> installed)
    {
        bool has = installed.TryGetValue(it.Id, out var localVer);
        it.InstalledVersion = has ? localVer : null;
        it.IsInstalled = has;
        it.CanInstall = !has;
        it.ActionText = "Install";
        if (has && IsNewer(it.Version, localVer)) { it.IsInstalled = true; it.StatusMessage = $"Update available: v{it.Version}"; }
    }

    private static bool IsNewer(string remote, string? local) =>
        Version.TryParse(remote, out var r) && Version.TryParse(local, out var l) && r > l;

    private static async Task<List<MarketplaceItem>> QueryGalleryAsync(string? query, string? category, int pageSize = 30)
    {
        var criteria = new List<object> { new { filterType = 8, value = "Microsoft.VisualStudio.Code" } };
        if (!string.IsNullOrWhiteSpace(query)) criteria.Add(new { filterType = 10, value = query.Trim() });
        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("All", StringComparison.OrdinalIgnoreCase))
            criteria.Add(new { filterType = 5, value = category.Trim() });

        var payload = new
        {
            filters = new[] { new { criteria = criteria.ToArray(), pageNumber = 1, pageSize, sortBy = string.IsNullOrWhiteSpace(query) ? 4 : 0, sortOrder = 0 } },
            assetTypes = Array.Empty<string>(),
            flags = 914,
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery");
        req.Headers.Accept.ParseAdd("application/json;api-version=3.0-preview.1");
        req.Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

        var list = new List<MarketplaceItem>();
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0) return list;
        if (!results[0].TryGetProperty("extensions", out var exts)) return list;

        foreach (var ext in exts.EnumerateArray())
        {
            try
            {
                string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                string name = S(ext, "extensionName");
                string publisher = "", publisherDisplay = "";
                if (ext.TryGetProperty("publisher", out var pub)) { publisher = S(pub, "publisherName"); publisherDisplay = S(pub, "displayName"); }

                string version = "1.0.0"; string? icon = null, download = null;
                if (ext.TryGetProperty("versions", out var vers) && vers.GetArrayLength() > 0)
                {
                    var v0 = vers[0];
                    version = S(v0, "version") is { Length: > 0 } vs ? vs : version;
                    if (v0.TryGetProperty("files", out var files))
                        foreach (var f in files.EnumerateArray())
                        {
                            var src = S(f, "source");
                            switch (S(f, "assetType"))
                            {
                                case "Microsoft.VisualStudio.Services.Icons.Default": icon = src; break;
                                case "Microsoft.VisualStudio.Services.VSIXPackage": download = src; break;
                            }
                        }
                }

                string cat = ext.TryGetProperty("categories", out var cats) && cats.GetArrayLength() > 0 ? cats[0].GetString() ?? "Tools" : "Tools";
                long installs = 0;
                if (ext.TryGetProperty("statistics", out var stats))
                    foreach (var s in stats.EnumerateArray())
                        if (S(s, "statisticName").Equals("install", StringComparison.OrdinalIgnoreCase)) installs = (long)s.GetProperty("value").GetDouble();

                list.Add(new MarketplaceItem
                {
                    Id = $"{publisher}.{name}", Name = name,
                    DisplayName = S(ext, "displayName") is { Length: > 0 } dn ? dn : name,
                    Author = publisherDisplay.Length > 0 ? publisherDisplay : publisher,
                    Description = S(ext, "shortDescription"), Version = version, Category = cat,
                    IconUrl = icon, DownloadUrl = download, InstallCount = installs,
                });
            }
            catch { }
        }
        return list;
    }

    /// <summary>Downloads the VSIX and unpacks its "extension/" folder. Progress is reported as a status string.</summary>
    public async Task InstallAsync(MarketplaceItem item, Action<string> progress)
    {
        if (string.IsNullOrEmpty(item.DownloadUrl) || !Uri.TryCreate(item.DownloadUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException("This extension has no download package.");

        string target = SafeDir(item.Id);
        string tmp = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vsix");
        try
        {
            progress("Downloading package…");
            using (var resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(tmp);
                await resp.Content.CopyToAsync(fs);
            }

            progress("Extracting files…");
            await Task.Run(() =>
            {
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.CreateDirectory(target);
                string root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
                using var zip = ZipFile.OpenRead(tmp);
                foreach (var entry in zip.Entries)
                {
                    string rel = entry.FullName.Replace('\\', '/');
                    if (!rel.StartsWith("extension/", StringComparison.OrdinalIgnoreCase)) continue;
                    rel = rel["extension/".Length..];
                    if (rel.Length == 0 || rel.EndsWith('/')) continue;
                    string dest = Path.GetFullPath(Path.Combine(target, rel));
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // zip-slip guard
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, true);
                }
            });
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public Task UninstallAsync(MarketplaceItem item) => Task.Run(() =>
    {
        string target = SafeDir(item.Id);
        if (!Directory.Exists(target)) return;
        try { Directory.Delete(target, true); }
        catch (IOException)
        {
            // A locked file: mark it so the next start finishes the deletion instead of showing it as installed.
            File.WriteAllText(Path.Combine(target, ".uninstalled"), DateTime.UtcNow.ToString("o"));
            throw;
        }
    });

    /// <summary>Removes directories that a previous uninstall could not delete.</summary>
    public static void CleanupPending()
    {
        if (!Directory.Exists(ExtensionsDir)) return;
        foreach (var dir in Directory.GetDirectories(ExtensionsDir))
            if (File.Exists(Path.Combine(dir, ".uninstalled")))
                try { Directory.Delete(dir, true); } catch { }
    }

    private static string SafeDir(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("Invalid extension id.");
        return Path.Combine(ExtensionsDir, id);
    }
}
