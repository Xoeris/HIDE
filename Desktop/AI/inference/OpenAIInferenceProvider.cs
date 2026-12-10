using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HIDE.AI.ModelManager;

namespace HIDE.AI.Inference
{
    public class OpenAIInferenceProvider : IInferenceProvider
    {
        private readonly HttpClient _httpClient;
        private string _baseUrl = "";
        private string _apiKey = "";
        private string _modelName = "";

        public OpenAIInferenceProvider()
        {
            _httpClient = new HttpClient();
            _httpClient.Timeout = TimeSpan.FromMinutes(5);
        }

        public void Initialize(string baseUrl, string apiKey)
        {
            _baseUrl = (baseUrl ?? "").Trim();
            _apiKey = (apiKey ?? "").Trim();
            // the header follows the provider: switching to one without a key must not keep sending the previous provider's key
            _httpClient.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(_apiKey) ? null : new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        public static async Task<bool> CheckEndpointAsync(string baseUrl, string apiKey)
        {
            try
            {
                using var client = new HttpClient();
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                string endpoint = baseUrl.TrimEnd('/') + "/models";
                var response = await client.GetAsync(endpoint);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<List<string>> GetAvailableModelsAsync(string baseUrl, string apiKey)
        {
            try
            {
                using var client = new HttpClient();
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }

                string endpoint = baseUrl.TrimEnd('/') + "/models";
                var response = await client.GetAsync(endpoint);
                response.EnsureSuccessStatusCode();
                
                var json = await response.Content.ReadAsStringAsync();
                
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                
                var modelNames = new List<string>();
                if (root.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var model in dataElement.EnumerateArray())
                    {
                        if (model.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                        {
                            modelNames.Add(idElement.GetString() ?? "");
                        }
                    }
                }
                return modelNames;
            }
            catch
            {
                return new List<string>();
            }
        }

        public Task LoadModelAsync(ModelMetadata model, CancellationToken ct = default)
        {
            _modelName = model.Name;
            return Task.CompletedTask;
        }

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

            // The agent records tool observations as role "tool". OpenAI-compatible routers in front of Claude turn that into a tool_result block
            // and reject the request ("tool_result.tool_use_id: Field required") because Assistant's tools are text-based, not native tool calls.
            // So an observation goes out as a plain user turn, and neighbouring turns of the same role are merged (some routers refuse repeats).
            string? lastRole = null;
            var lastContent = new StringBuilder();
            void Flush() { if (lastRole != null) messages.Add(new { role = lastRole, content = lastContent.ToString() }); lastRole = null; lastContent.Clear(); }
            foreach (var msg in history)
            {
                string role = msg.Role is "user" or "assistant" or "system" ? msg.Role : "user";
                string text = msg.Role is "user" or "assistant" or "system" ? msg.Content : "[Tool result]" + System.Environment.NewLine + msg.Content;
                if (lastRole == role) lastContent.Append(System.Environment.NewLine).Append(System.Environment.NewLine).Append(text);
                else { Flush(); lastRole = role; lastContent.Append(text); }
            }
            Flush();

            var requestBody = new
            {
                model = _modelName,
                messages = messages,
                stream = true,
                temperature = options.Temperature,
                top_p = options.TopP,
                max_tokens = options.MaxTokens
            };

            string jsonBody = JsonSerializer.Serialize(requestBody);
            string endpoint = _baseUrl.TrimEnd('/') + "/chat/completions";

            // Routers and hosted APIs fail transiently: an empty 200 body, a 429/5xx, a dropped connection. A request that produced no
            // output yet is safe to repeat, so retry those a few times with a growing pause instead of failing the whole task.
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                bool lastAttempt = attempt == maxAttempts;
                using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };

                HttpResponseMessage? response = null;
                try
                {
                    response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!lastAttempt && IsTransient(response.StatusCode)) { response.Dispose(); response = null; }
                    else if (!response.IsSuccessStatusCode)
                    {
                        // keep the server's own explanation: a bare "400" tells the user nothing
                        string body = "";
                        try { body = await response.Content.ReadAsStringAsync(ct); } catch { }
                        if (body.Length > 400) body = body.Substring(0, 400);
                        throw new HttpRequestException($"The model service answered {(int)response.StatusCode} {response.ReasonPhrase}. {body}".Trim(), null, response.StatusCode);
                    }
                }
                catch (HttpRequestException) when (!lastAttempt && !ct.IsCancellationRequested) { response?.Dispose(); response = null; }
                catch (TaskCanceledException) when (!lastAttempt && !ct.IsCancellationRequested) { response?.Dispose(); response = null; }   // HttpClient timeout

                if (response == null) { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct); continue; }

                bool gotAny = false, broke = false;
                using (response)
                {
                    using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var reader = new System.IO.StreamReader(stream);

                    // ReadLineAsync until null. StreamReader.EndOfStream would block the calling (UI) thread on a synchronous read
                    // whenever the next token has not arrived yet, freezing the window for the whole wait.
                    while (!ct.IsCancellationRequested)
                    {
                        string? line;
                        try { line = await reader.ReadLineAsync(ct); }
                        catch (System.IO.IOException) when (!gotAny && !lastAttempt) { broke = true; break; }
                        if (line == null) break;
                        if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: ")) continue;

                        var data = line.Substring(6).Trim();
                        if (data == "[DONE]") break;

                        JsonDocument doc;
                        try { doc = JsonDocument.Parse(data); } catch { continue; }

                        string chunk = "";
                        using (doc)
                        {
                            var root = doc.RootElement;
                            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                                && choices[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var text))
                                chunk = text.GetString() ?? "";
                        }
                        if (chunk.Length > 0) { gotAny = true; yield return chunk; }
                    }
                }

                if (gotAny || ct.IsCancellationRequested || lastAttempt) yield break;
                // nothing came back (empty body or a dropped stream): pause and ask again
                _ = broke;
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
            }
        }

        private static bool IsTransient(System.Net.HttpStatusCode code) =>
            code == System.Net.HttpStatusCode.RequestTimeout || code == System.Net.HttpStatusCode.TooManyRequests || (int)code >= 500;

        public async Task<string> GenerateAsync(
            IReadOnlyList<Agent.ChatMessage> history,
            string systemPrompt,
            InferenceOptions options,
            CancellationToken ct = default)
        {
            var sb = new StringBuilder();
            await foreach (var chunk in GenerateStreamAsync(history, systemPrompt, options, ct))
            {
                sb.Append(chunk);
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            _httpClient?.Dispose();
        }
    }
}
