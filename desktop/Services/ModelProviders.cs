using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HIDE.AI.Inference;
using HIDE.AI.ModelManager;

namespace HIDE.Services;

/// <summary>One OpenAI-compatible endpoint (a router, a hosted API, a local server) Assistant can pull models from.</summary>
public sealed class ModelProvider
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Key { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// The user's list of model providers (Settings → Models, any number of them) and the automatic model retrieval Assistant runs against them:
/// every enabled provider's <c>/models</c> endpoint, plus the local Ollama server, is queried and the results are offered in the model picker.
/// No providers are built in: the list is entirely user-defined.
/// </summary>
public static class ModelProviders
{
    public const string SettingKey = "models.providers";
    public const string OllamaGroup = "Ollama";

    /// <summary>The saved list, as-is. Empty until the user adds their first provider.</summary>
    public static List<ModelProvider> Load()
    {
        return LoadSaved();
    }

    private static List<ModelProvider> LoadSaved()
    {
        var json = SettingsService.GetString(SettingKey, "");
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { return JsonSerializer.Deserialize<List<ModelProvider>>(json) ?? new(); } catch { return new(); }
        }
        // one-time carry-over of the single router the old settings held
        var oldKey = SettingsService.GetString("models.juanRouterKey", "").Trim();
        var oldUrl = SettingsService.GetString("models.juanRouterUrl", "").Trim();
        if (oldKey.Length > 0 && oldUrl.Length > 0) return new() { new ModelProvider { Name = "Router", Url = oldUrl, Key = oldKey } };
        return new();
    }

    public static void Save(IEnumerable<ModelProvider> providers) =>
        SettingsService.Set(SettingKey, JsonSerializer.Serialize(providers.ToList()));

    public static ModelProvider? Find(string name) =>
        Load().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Asks every enabled provider (and Ollama) which models they serve. Providers that are down are skipped, never fatal.</summary>
    public static async Task<List<ModelMetadata>> DiscoverAsync(CancellationToken ct = default)
    {
        var result = new List<ModelMetadata>();
        var tasks = new List<Task<List<ModelMetadata>>>();
        foreach (var p in Load().Where(p => p.Enabled && p.Url.Trim().Length > 0)) tasks.Add(FromProviderAsync(p));
        tasks.Add(FromOllamaAsync());
        foreach (var t in await Task.WhenAll(tasks)) result.AddRange(t);
        return result;
    }

    private static async Task<List<ModelMetadata>> FromProviderAsync(ModelProvider p)
    {
        var list = new List<ModelMetadata>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var client = new HttpClient();
            if (p.Key.Trim().Length > 0) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", p.Key.Trim());
            using var resp = await client.GetAsync(p.Url.Trim().TrimEnd('/') + "/models", cts.Token);
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var m in data.EnumerateArray())
                    if (m.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                        list.Add(new ModelMetadata
                        {
                            Id = $"remote:{p.Name}:{id.GetString()}", Name = id.GetString()!, Format = ModelFormat.OpenAI, Source = ModelSource.OpenAI,
                            Repo = p.Name, Path = "", SupportsEffortTiers = true,
                        });
        }
        catch { }
        return list;
    }

    private static async Task<List<ModelMetadata>> FromOllamaAsync()
    {
        var list = new List<ModelMetadata>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            foreach (var name in await OllamaInferenceProvider.GetAvailableModelsAsync().WaitAsync(cts.Token))
                list.Add(new ModelMetadata { Id = "ollama:" + name, Name = name, Format = ModelFormat.Ollama, Source = ModelSource.Ollama, Repo = OllamaGroup, Path = "" });
        }
        catch { }
        return list;
    }
}
