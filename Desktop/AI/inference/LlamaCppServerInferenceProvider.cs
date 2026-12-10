using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HIDE.AI.ModelManager;
using HIDE.AI.Xalme;

namespace HIDE.AI.Inference
{
    /// <summary>
    /// Runs a GGUF model through a standalone llama-server subprocess instead of the LLamaSharp
    /// native binding used by <see cref="LlamaInferenceProvider"/>. Exists specifically for models
    /// whose GGUF architecture is newer than the llama.cpp snapshot LLamaSharp bundles - LLamaSharp
    /// only updates on its own release cadence, but a user can drop a fresher llama-server binary
    /// in at any time (see <see cref="XalmePaths.FindLlamaServerBinary"/>), so this provider is
    /// registered as the second attempt after <see cref="LlamaInferenceProvider"/> fails to load.
    /// </summary>
    public class LlamaCppServerInferenceProvider : IInferenceProvider
    {
        private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(5) };
        private Process? _process;
        private string _baseUrl = "";
        private string _modelName = "";
        private int _resolvedContextTokens;
        private bool _isLoaded;
        private readonly object _lock = new();

        public bool IsLoaded { get { lock (_lock) return _isLoaded; } }

        /// <summary>Safe default while no model is loaded yet - mirrors LlamaInferenceProvider's own fallback so display code can treat both the same way.</summary>
        public int ResolvedContextTokens { get { lock (_lock) return _isLoaded ? _resolvedContextTokens : 4096; } }

        public async Task LoadModelAsync(ModelMetadata model, CancellationToken ct = default)
        {
            string? binary = XalmePaths.FindLlamaServerBinary();
            if (binary == null)
                throw new InvalidOperationException(
                    "llama-server binary not found. Place llama-server(.exe) next to HIDE.exe (or in a Binaries\\ subfolder), " +
                    "put it on PATH, or set the LLAMA_SERVER_BIN environment variable to its full path.");

            if (!System.IO.File.Exists(model.Path))
                throw new System.IO.FileNotFoundException($"Model file not found: {model.Path}");

            StopProcess();

            uint contextSize = 4096;
            try
            {
                if (GgufFormat.TryReadHeader(model.Path, out var header) && header?.ContextLength is > 0)
                    contextSize = header.ContextLength.Value > 32768 ? 32768 : header.ContextLength.Value;
            }
            catch { }
            int cap = HIDE.Services.SettingsService.GetInt("models.contextTokens", 1000000);
            if (cap >= 512) contextSize = (uint)Math.Min(contextSize, (uint)cap);

            int port = GetFreeTcpPort();
            _baseUrl = $"http://127.0.0.1:{port}";
            _modelName = model.Name;

            var psi = new ProcessStartInfo
            {
                FileName = binary,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(model.Path);
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString());
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(contextSize.ToString());
            psi.ArgumentList.Add("-ngl");
            psi.ArgumentList.Add("999"); // offload everything the GPU/driver will take; llama-server falls back to CPU layers automatically when it won't fit

            var stderrTail = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine($"[llama-server] {e.Data}"); };
            process.ErrorDataReceived += (sender, e) =>
            {
                if (e.Data == null) return;
                Console.WriteLine($"[llama-server] {e.Data}");
                stderrTail.Enqueue(e.Data);
                while (stderrTail.Count > 20 && stderrTail.TryDequeue(out var discarded)) { _ = discarded; }
            };

            try { process.Start(); }
            catch (Exception ex) { throw new InvalidOperationException($"Failed to start llama-server: {ex.Message}", ex); }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;

            // Poll /health instead of a fixed delay: load time ranges from ~1s (small quant, warm disk cache)
            // to well over a minute (large model, cold disk), and a fixed wait would be wrong either way.
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (DateTime.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    string detail = string.Join(Environment.NewLine, stderrTail);
                    throw new InvalidOperationException(
                        $"llama-server exited during startup (code {process.ExitCode}).{(detail.Length > 0 ? Environment.NewLine + detail : "")}");
                }
                try
                {
                    using var resp = await _httpClient.GetAsync($"{_baseUrl}/health", ct);
                    if (resp.IsSuccessStatusCode) { lock (_lock) { _isLoaded = true; _resolvedContextTokens = (int)contextSize; } return; }
                }
                catch { /* server not accepting connections yet */ }
                await Task.Delay(500, ct);
            }

            StopProcess();
            throw new TimeoutException("Timed out waiting for llama-server to become ready.");
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private void StopProcess()
        {
            lock (_lock) _isLoaded = false;
            var process = _process;
            _process = null;
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { process.Dispose(); } catch { }
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            IReadOnlyList<Agent.ChatMessage> history,
            string systemPrompt,
            InferenceOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var messages = new List<object>();
            if (!string.IsNullOrWhiteSpace(systemPrompt))
                messages.Add(new { role = "system", content = systemPrompt });

            string? lastRole = null;
            var lastContent = new StringBuilder();
            void Flush() { if (lastRole != null) messages.Add(new { role = lastRole, content = lastContent.ToString() }); lastRole = null; lastContent.Clear(); }
            foreach (var msg in history)
            {
                string role = msg.Role is "user" or "assistant" or "system" ? msg.Role : "user";
                string text = msg.Role is "user" or "assistant" or "system" ? msg.Content : "[Tool result]" + Environment.NewLine + msg.Content;
                if (lastRole == role) lastContent.Append(Environment.NewLine).Append(Environment.NewLine).Append(text);
                else { Flush(); lastRole = role; lastContent.Append(text); }
            }
            Flush();

            var requestBody = new
            {
                model = _modelName,
                messages,
                stream = true,
                temperature = options.Temperature,
                top_p = options.TopP,
                max_tokens = options.MaxTokens
            };

            using var content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions") { Content = content };
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                string body = "";
                try { body = await response.Content.ReadAsStringAsync(ct); } catch { }
                throw new HttpRequestException($"llama-server answered {(int)response.StatusCode} {response.ReasonPhrase}. {body}".Trim());
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new System.IO.StreamReader(stream);
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct);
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
                if (chunk.Length > 0) yield return chunk;
            }
        }

        public async Task<string> GenerateAsync(
            IReadOnlyList<Agent.ChatMessage> history,
            string systemPrompt,
            InferenceOptions options,
            CancellationToken ct = default)
        {
            var sb = new StringBuilder();
            await foreach (var chunk in GenerateStreamAsync(history, systemPrompt, options, ct))
                sb.Append(chunk);
            return sb.ToString();
        }

        public void Dispose()
        {
            StopProcess();
            _httpClient.Dispose();
        }
    }
}
