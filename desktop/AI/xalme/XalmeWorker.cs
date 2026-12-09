using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace HIDE.AI.Xalme
{
    /// <summary>
    /// Raised when the Xalme worker reports an in-band error response.
    /// </summary>
    public class XalmeWorkerException : Exception
    {
        public string? RequestType { get; }
        public XalmeWorkerException(string message, string? requestType = null) : base(message)
        {
            RequestType = requestType;
        }
    }

    /// <summary>
    /// Shared JSON-lines bridge to the Python "xalme_worker.py" process that
    /// hosts the real Xalme-XE engine (xalme_xe) and Xalme Models (.xesc).
    ///
    /// One worker process is kept alive for the whole IDE session so the
    /// PyTorch runtime and any loaded model are reused across chats, exactly
    /// like the singleton xxe_bridge inside the Xalme CLI.
    ///
    /// Protocol is strictly sequential (one outstanding streaming request),
    /// guarded by a semaphore; cancellation mid-generation sends
    /// {"type":"cancel"} and drains until the worker acknowledges completion,
    /// so no stale tokens leak into later requests.
    /// </summary>
    public sealed class XalmeWorker : IDisposable
    {
        public static XalmeWorker Instance { get; } = new XalmeWorker();

        private readonly SemaphoreSlim _protocolLock = new(1, 1);
        private readonly object _stdinLock = new();
        private Process? _process;
        private StreamWriter? _stdin;
        private Channel<string>? _lines;
        private WorkerCapabilities? _caps;
        private bool _disposed;

        public sealed class WorkerCapabilities
        {
            public bool EngineFound { get; set; }
            public string? EnginePath { get; set; }
            public string? PythonVersion { get; set; }
            public string? TorchVersion { get; set; }
            public bool TorchAvailable => !string.IsNullOrEmpty(TorchVersion);
        }

        public WorkerCapabilities? Capabilities => _caps;
        public bool IsRunning => _process != null && !_process.HasExited;

        // ------------------------------------------------------------------
        // Startup / plumbing
        // ------------------------------------------------------------------

        private async Task EnsureStartedAsync(CancellationToken ct)
        {
            if (_lines != null && IsRunning) return;
            ThrowIfDisposed();

            var python = XalmePaths.FindPythonExe() ?? "python";
            var script = XalmePaths.FindWorkerScript()
                ?? throw new InvalidOperationException(
                    "xalme_worker.py not found. Expected next to the app under 'Xalme\\' or in the intern source tree.");

            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = $"-u \"{script}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(script) ?? "."
            };

            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start Python worker ({python}).");

            _process = proc;
            _stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

            _ = Task.Run(() => PumpStdoutAsync(proc, _lines));
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!proc.StandardError.EndOfStream)
                    {
                        var errLine = await proc.StandardError.ReadLineAsync();
                        if (!string.IsNullOrWhiteSpace(errLine))
                            Console.WriteLine("[XalmeWorker] " + errLine);
                    }
                }
                catch { /* process torn down */ }
            });
        }

        private async Task PumpStdoutAsync(Process proc, Channel<string> channel)
        {
            try
            {
                while (!proc.HasExited)
                {
                    var line = await proc.StandardOutput.ReadLineAsync();
                    if (line == null) break;
                    channel.Writer.TryWrite(line);
                }
            }
            catch { /* stream closed on teardown */ }
            finally
            {
                channel.Writer.TryComplete();
            }
        }

        private async Task SendAsync(JsonObject request)
        {
            var stdin = _stdin ?? throw new InvalidOperationException("Worker not started.");
            var line = request.ToJsonString();
            lock (_stdinLock)
            {
                stdin.WriteLine(line);
            }
            await Task.CompletedTask;
        }

        private static JsonObject? TryParseLine(string line)
        {
            try
            {
                return JsonNode.Parse(line) as JsonObject;
            }
            catch
            {
                return null;
            }
        }

        private async Task<JsonObject> RoundTripAsync(JsonObject request, string expectType, CancellationToken ct)
        {
            await EnsureStartedAsync(ct);
            var lines = _lines!;
            await SendAsync(request);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await lines.Reader.ReadAsync(ct);
                var obj = TryParseLine(line);
                var type = obj?["type"]?.GetValue<string>();

                if (type == expectType) return obj!;
                if (type == "error")
                {
                    var reqType = obj!["request"]?.GetValue<string>();
                    var message = obj["message"]?.GetValue<string>() ?? "unknown worker error";
                    throw new XalmeWorkerException(message, reqType);
                }
                // Ignore unrelated lines (e.g. stray token/done from an
                // earlier cancelled generation that slipped past the drain).
            }
        }

        // ------------------------------------------------------------------
        // Public API
        // ------------------------------------------------------------------

        public async Task<WorkerCapabilities> HelloAsync(CancellationToken ct = default)
        {
            if (_caps != null && IsRunning) return _caps;

            await _protocolLock.WaitAsync(ct);
            try
            {
                if (_caps != null && IsRunning) return _caps;
                await EnsureStartedAsync(ct);

                WorkerCapabilities caps;
                try
                {
                    var res = await ReadExpectedAfterSendAsync(new JsonObject { ["type"] = "hello" }, "hello", ct);
                    caps = new WorkerCapabilities
                    {
                        EngineFound = res["engine_found"]?.GetValue<bool>() ?? false,
                        EnginePath = res["engine_path"]?.GetValue<string>(),
                        PythonVersion = res["python"]?.GetValue<string>(),
                        TorchVersion = res["torch"]?.GetValue<string>()
                    };
                    if (res["engine_error"] is JsonValue errVal)
                        Console.WriteLine("[XalmeWorker] engine probe error: " + errVal.GetValue<string>());
                }
                catch (ChannelClosedException)
                {
                    throw new InvalidOperationException("Xalme worker exited during handshake (is Python + torch installed?).");
                }

                _caps = caps;
                return caps;
            }
            finally
            {
                _protocolLock.Release();
            }
        }

        /// <summary>Convenience overload of HelloAsync used before round trips.</summary>
        private async Task<JsonObject> ReadExpectedAfterSendAsync(JsonObject req, string expectType, CancellationToken ct)
        {
            await SendAsync(req);
            while (true)
            {
                var line = await _lines!.Reader.ReadAsync(ct);
                var obj = TryParseLine(line);
                var type = obj?["type"]?.GetValue<string>();
                if (type == expectType) return obj!;
                if (type == "error")
                {
                    throw new XalmeWorkerException(
                        obj!["message"]?.GetValue<string>() ?? "unknown worker error",
                        obj["request"]?.GetValue<string>());
                }
            }
        }

        public async Task LoadModelAsync(string modelPath, CancellationToken ct = default)
        {
            var caps = await HelloAsync(ct);
            if (!caps.EngineFound)
                throw new InvalidOperationException(
                    "Xalme-XE engine (xalme_xe) not found. Set XALME_ENGINE_PATH to applications/Xalme/engine or install torch + engine dependencies.");

            await _protocolLock.WaitAsync(ct);
            try
            {
                var req = new JsonObject
                {
                    ["type"] = "load",
                    ["path"] = modelPath,
                    ["device"] = "auto"
                };
                var engineHint = caps.EnginePath ?? XalmePaths.FindEngineRoot();
                if (!string.IsNullOrEmpty(engineHint)) req["engine_path"] = engineHint;
                await ReadExpectedAfterSendAsync(req, "loaded", ct);
            }
            finally
            {
                _protocolLock.Release();
            }
        }

        public async Task<JsonObject> FetchXemAsync(CancellationToken ct = default)
        {
            await _protocolLock.WaitAsync(ct);
            try
            {
                return await ReadExpectedAfterSendAsync(new JsonObject { ["type"] = "xem" }, "xem", ct);
            }
            finally
            {
                _protocolLock.Release();
            }
        }

        public async Task<string> RenderXtfAsync(string xtfPath, CancellationToken ct = default)
        {
            await _protocolLock.WaitAsync(ct);
            try
            {
                var req = new JsonObject { ["type"] = "render_xtf", ["path"] = xtfPath };
                var res = await ReadExpectedAfterSendAsync(req, "render_xtf", ct);
                return res["markdown"]?.GetValue<string>() ?? "";
            }
            finally
            {
                _protocolLock.Release();
            }
        }

        /// <summary>
        /// Streams generated text tokens for a prompt (CLI-parity sampling:
        /// temperature/top-k/top-p/repetition-penalty passed through).
        /// </summary>
        public async IAsyncEnumerable<string> GenerateStreamAsync(
            string prompt, int maxTokens, float temperature, int topK,
            float topP = 0f, float repetitionPenalty = 1.2f, int noRepeatNgram = 3,
            List<string>? stopSequences = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await _protocolLock.WaitAsync(ct);
            try
            {
                await EnsureStartedAsync(ct);
                var req = new JsonObject
                {
                    ["type"] = "generate",
                    ["prompt"] = prompt,
                    ["max_tokens"] = maxTokens,
                    ["temperature"] = temperature,
                    ["top_k"] = topK
                };
                if (topP > 0) req["top_p"] = topP;
                if (repetitionPenalty != 1.0f) req["repetition_penalty"] = repetitionPenalty;
                if (noRepeatNgram > 0) req["no_repeat_ngram_size"] = noRepeatNgram;
                if (stopSequences != null && stopSequences.Count > 0)
                {
                    var arr = new JsonArray();
                    foreach (var s in stopSequences) arr.Add(JsonValue.Create(s));
                    req["stop"] = arr;
                }
                await SendAsync(req);

                bool cancelled = false;
                using (ct.Register(() => SendCancelBestEffort()))
                {
                    while (true)
                    {
                        string line;
                        try
                        {
                            line = await _lines!.Reader.ReadAsync(ct);
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                            line = await DrainUntilTerminalAsync();
                        }

                        var obj = TryParseLine(line);
                        var type = obj?["type"]?.GetValue<string>();

                        if (type == "token")
                        {
                            var text = obj!["text"]?.GetValue<string>();
                            if (!string.IsNullOrEmpty(text)) yield return text!;
                        }
                        else if (type == "done" || type == "bye")
                        {
                            break;
                        }
                        else if (type == "error")
                        {
                            throw new XalmeWorkerException(
                                obj!["message"]?.GetValue<string>() ?? "generation failed", "generate");
                        }
                        else if (type == "loaded" || type == "hello" || type == "xem")
                        {
                            // Stale response from an earlier interrupted call - skip it.
                        }
                    }
                }

                if (cancelled || ct.IsCancellationRequested)
                    throw new OperationCanceledException(ct);
            }
            finally
            {
                _protocolLock.Release();
            }
        }

        private void SendCancelBestEffort()
        {
            try
            {
                if (IsRunning) SendAsync(new JsonObject { ["type"] = "cancel" }).GetAwaiter().GetResult();
            }
            catch { /* best effort */ }
        }

        private async Task<string> DrainUntilTerminalAsync()
        {
            // After user cancellation: keep consuming until done/error so no
            // stale frames pollute the next request.
            while (true)
            {
                if (!_lines!.Reader.TryPeek(out _) && _lines.Reader.Completion.IsCompleted)
                    return "{\"type\":\"done\"}";
                var line = await _lines.Reader.ReadAsync(CancellationToken.None);
                var obj = TryParseLine(line);
                var type = obj?["type"]?.GetValue<string>();
                if (type == "done" || type == "error") return line;
            }
        }

        // ------------------------------------------------------------------
        // Teardown
        // ------------------------------------------------------------------

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (IsRunning) SendCancelBestEffort();
            }
            catch { }

            try
            {
                if (_process != null && !_process.HasExited)
                {
                    // Give it a moment to exit cleanly after cancel/shutdown,
                    // then hard-kill.
                    if (!_process.WaitForExit(1500))
                        _process.Kill(true);
                }
            }
            catch { }

            try { _stdin?.Dispose(); } catch { }
            _process?.Dispose();
            _process = null;
            _stdin = null;
            _caps = null;
            _lines = null;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(XalmeWorker));
        }
    }
}
