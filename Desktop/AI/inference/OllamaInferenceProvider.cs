using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using HIDE.AI.ModelManager;

namespace HIDE.AI.Inference
{
    public class OllamaInferenceProvider : IInferenceProvider
    {
        private readonly HttpClient _httpClient;
        private string _modelName = "llama3";
        private bool _isLoaded;

        public OllamaInferenceProvider()
        {
            _httpClient = new HttpClient();
            _httpClient.Timeout = TimeSpan.FromMinutes(5);
        }

        /// <summary>Server URL from Settings → Models (models.ollamaUrl).</summary>
        public static string BaseUrl => HIDE.Services.SettingsService.GetString("models.ollamaUrl", "http://localhost:11434").Trim().TrimEnd('/');

        public static async Task<bool> CheckEndpointAsync(string? baseUrl = null)
        {
            try
            {
                using var client = new HttpClient();
                var response = await client.GetAsync($"{baseUrl ?? BaseUrl}/");
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<List<string>> GetAvailableModelsAsync(string? baseUrl = null)
        {
            using var client = new HttpClient();
            var response = await client.GetAsync($"{baseUrl ?? BaseUrl}/api/tags");
            response.EnsureSuccessStatusCode();
            
            var json = await response.Content.ReadAsStringAsync();
            var data = JsonSerializer.Deserialize<OllamaTagsResponse>(json);
            
            var modelNames = new List<string>();
            if (data?.models != null)
            {
                foreach (var model in data.models)
                {
                    modelNames.Add(model.name);
                }
            }
            return modelNames;
        }

        public Task LoadModelAsync(ModelMetadata model, CancellationToken ct = default)
        {
            _modelName = model.Name;
            _isLoaded = true;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Ollama manages its own context window. We return 32,768 as a conservative upper
        /// bound so <see cref="EffortProfile.ClampTo"/> never over-clips a generation budget
        /// on this provider.
        /// </summary>
        public int ResolvedContextTokens => HIDE.Services.SettingsService.GetInt("models.contextTokens", 1000000);

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            IReadOnlyList<Agent.ChatMessage> history,
            string systemPrompt,
            InferenceOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var messages = new List<object>();
            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                messages.Add(new { role = "system", content = systemPrompt });
            }

            foreach (var msg in history)
            {
                messages.Add(new { role = msg.Role, content = msg.Content });
            }

            var stops = new List<string> { "Observation:", "Observation :", "Result:", "Result :" };
            if (options.StopSequences != null)
            {
                foreach (var s in options.StopSequences)
                    if (!string.IsNullOrWhiteSpace(s) && !stops.Contains(s)) stops.Add(s);
            }
            var requestBody = new
            {
                model = _modelName,
                messages = messages,
                stream = true,
                stop = stops.ToArray(),
                options = new
                {
                    temperature = options.Temperature,
                    top_p = options.TopP,
                    num_predict = options.MaxTokens,
                    stop = stops.ToArray()
                }
            };

            var content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");

            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/chat");
            request.Content = content;

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new System.IO.StreamReader(stream);

            // ReadLineAsync until null; EndOfStream would block the UI thread on a synchronous read between chunks.
            string? line;
            while (!ct.IsCancellationRequested && (line = await reader.ReadLineAsync(ct)) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                var chunk = JsonSerializer.Deserialize<OllamaChatResponse>(line);
                if (chunk != null && chunk.message != null)
                {
                    yield return chunk.message.content;
                    if (chunk.done) break;
                }
            }
        }

        public async Task<string> GenerateAsync(IReadOnlyList<Agent.ChatMessage> history, string systemPrompt, InferenceOptions options, CancellationToken ct = default)
        {
            var sb = new StringBuilder();
            await foreach (var token in GenerateStreamAsync(history, systemPrompt, options, ct))
            {
                sb.Append(token);
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            _httpClient.Dispose();
        }

        private class OllamaChatResponse
        {
            public OllamaChatMessage? message { get; set; }
            public bool done { get; set; }
        }

        private class OllamaChatMessage
        {
            public string role { get; set; } = "";
            public string content { get; set; } = "";
        }

        private class OllamaTagsResponse
        {
            public List<OllamaModelInfo> models { get; set; } = new();
        }

        private class OllamaModelInfo
        {
            public string name { get; set; } = "";
        }
    }
}
