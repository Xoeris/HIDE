using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HIDE.AI.ModelManager;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

namespace HIDE.AI.Inference
{
    /// <summary>
    /// Pure in-process GGUF inference provider backed by LLamaSharp & llama.cpp CPU/GPU backend.
    /// Runs any GGUF model (Qwen, Llama, DeepSeek, Mistral, Gemma, Phi) offline with zero external processes.
    /// </summary>
    public class LlamaInferenceProvider : IInferenceProvider
    {
        private bool _isLoaded;
        private ModelMetadata? _currentModel;
        private LLamaWeights? _weights;
        private ModelParams? _modelParams;
        private readonly object _lock = new object();
        private static readonly StringBuilder _nativeLogs = new StringBuilder();
        private static readonly object _logLock = new object();
        private static readonly SemaphoreSlim _decodeGate = new SemaphoreSlim(2, 2); // §1: hard cap decode concurrency to avoid NoKvSlot pool exhaustion

        static LlamaInferenceProvider()
        {
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var appDir = AppContext.BaseDirectory;

                var searchDirs = new[]
                {
                    baseDir,
                    appDir,
                    Path.Combine(baseDir, "runtimes", "win-x64", "native"),
                    Path.Combine(baseDir, "runtimes", "win-x64", "native", "avx2"),
                    Path.Combine(baseDir, "runtimes", "win-x64", "native", "avx"),
                    Path.Combine(appDir, "runtimes", "win-x64", "native"),
                    Path.Combine(appDir, "runtimes", "win-x64", "native", "avx2"),
                    Path.Combine(appDir, "runtimes", "win-x64", "native", "avx"),
                };

                foreach (var dir in searchDirs)
                {
                    if (Directory.Exists(dir))
                    {
                        NativeLibraryConfig.All.WithSearchDirectory(dir);
                    }
                }

                NativeLibraryConfig.All
                    .WithAutoFallback(true)
                    .WithLogCallback((level, message) =>
                    {
                        if (level == LLamaLogLevel.Error || level == LLamaLogLevel.Warning)
                        {
                            if (!message.Contains("vulkan", StringComparison.OrdinalIgnoreCase) &&
                                !message.Contains("cuda", StringComparison.OrdinalIgnoreCase) &&
                                !message.Contains("ggml-base.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                lock (_logLock)
                                {
                                    if (_nativeLogs.Length > 4096) _nativeLogs.Clear();
                                    _nativeLogs.AppendLine($"[{level}] {message.Trim()}");
                                }
                            }
                        }
                        Console.WriteLine($"[llama.cpp] {level}: {message}");
                    });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LlamaInferenceProvider] Warning initializing NativeLibraryConfig: {ex.Message}");
            }
        }

        public bool IsLoaded => _isLoaded;
        public ModelMetadata? CurrentModel => _currentModel;

        /// <summary>
        /// The token capacity of the loaded GGUF model, read from the model header at load time
        /// and already capped at 32,768 (LlamaSharp upper bound). Returns 4096 when no model is
        /// loaded so callers always receive a safe, usable value.
        /// </summary>
        public int ResolvedContextTokens
        {
            get
            {
                lock (_lock)
                {
                    if (!_isLoaded || _modelParams == null) return 4096;
                    return (int)_modelParams.ContextSize;
                }
            }
        }

        public async Task LoadModelAsync(ModelMetadata model, CancellationToken ct = default)
        {
            if (!File.Exists(model.Path))
                throw new FileNotFoundException($"Model file not found: {model.Path}");

            // Validate the container BEFORE native code touches it: a truncated
            // download has no GGUF magic, and handing it to llama.cpp can kill
            // the process natively instead of throwing (looks like a crash on
            // the first Edit that triggers generation).
            GgufHeader? ggufHeader = null;
            try { GgufFormat.TryReadHeader(model.Path, out ggufHeader); } catch { ggufHeader = null; }
            if (ggufHeader == null)
                throw new InvalidDataException($"Not a valid GGUF model file (bad magic/header): {model.Path}. Re-download the weights.");

            // Context/rope overrides from the GGUF header itself (Issue B). Falls back
            // to 4096 / model defaults when the metadata is absent (older exports).
            uint contextSize = 4096;
            float? ropeFreqBase = null;
            float? ropeFreqScale = null;
            try
            {
                if (ggufHeader.ContextLength.HasValue && ggufHeader.ContextLength.Value > 0)
                    contextSize = ggufHeader.ContextLength.Value > 32768 ? 32768 : ggufHeader.ContextLength.Value;
                ropeFreqBase = ggufHeader.RopeFreqBase;
                ropeFreqScale = ggufHeader.RopeFreqScale;
            }
            catch { }
            // Settings → Models → Context window is the ceiling (smaller windows load faster and use less RAM).
            {
                int cap = HIDE.Services.SettingsService.GetInt("models.contextTokens", 1000000);
                // the default ceiling is 1M; a local model is still bounded by its own header, or by 32K when it has none (a 1M KV cache would not fit)
                if (cap >= 512) contextSize = ggufHeader.ContextLength.HasValue ? Math.Min(contextSize, (uint)cap) : (uint)Math.Min(cap, 32768);
            }
            Console.WriteLine($"[LlamaInferenceProvider] Loading '{model.Name}' context={contextSize} " +
                $"ropeFreqBase={(ropeFreqBase.HasValue ? ropeFreqBase.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "model")} " +
                $"ropeFreqScale={(ropeFreqScale.HasValue ? ropeFreqScale.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "model")}");

            // Drain in-flight decodes BEFORE freeing weights. Disposing _weights
            // while a StatelessExecutor is decoding from it is a native
            // use-after-free: the process dies instantly with no managed
            // exception (looks like a "crash on Edit" when a model switch or
            // reload lands mid-generation). _decodeGate has 2 slots, so drain
            // both; released in finally even on cancellation.
            int drained = 0;
            try
            {
                for (int i = 0; i < 2; i++) { await _decodeGate.WaitAsync(ct); drained++; }

                await Task.Run(() =>
                {
                    lock (_lock)
                    {
                        Dispose();
                        string lastError = "";
                        lock (_logLock) _nativeLogs.Clear();

                    // Attempt 1: Standard loading with mmap
                    try
                    {
                        var parameters = new ModelParams(model.Path)
                        {
                            ContextSize = contextSize,
                            RopeFrequencyBase = ropeFreqBase,
                            RopeFrequencyScale = ropeFreqScale,
                            GpuLayerCount = 0,
                            UseMemorymap = true,
                            UseMemoryLock = false
                        };

                        _weights = LLamaWeights.LoadFromFile(parameters);
                        _modelParams = parameters;
                        _currentModel = model;
                        _isLoaded = true;
                        return;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex.Message;
                    }

                    // Attempt 2: Fallback without mmap
                    try
                    {
                        var parameters = new ModelParams(model.Path)
                        {
                            ContextSize = contextSize,
                            RopeFrequencyBase = ropeFreqBase,
                            RopeFrequencyScale = ropeFreqScale,
                            GpuLayerCount = 0,
                            UseMemorymap = false,
                            UseMemoryLock = false
                        };

                        _weights = LLamaWeights.LoadFromFile(parameters);
                        _modelParams = parameters;
                        _currentModel = model;
                        _isLoaded = true;
                        return;
                    }
                    catch (Exception ex)
                    {
                        Dispose();
                        string nativeDiag;
                        lock (_logLock) nativeDiag = _nativeLogs.ToString();
                        string msg = !string.IsNullOrWhiteSpace(nativeDiag) ? nativeDiag : (ex.Message + " " + lastError);
                        throw new Exception($"Failed to load GGUF model ({model.Name}): {msg.Trim()}", ex);
                    }
                    }
                }, ct);
            }
            finally
            {
                if (drained > 0) _decodeGate.Release(drained);
            }
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            IReadOnlyList<Agent.ChatMessage> history,
            string systemPrompt,
            InferenceOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var sb = new System.Text.StringBuilder();
            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                sb.AppendLine("<|im_start|>system");
                sb.AppendLine(systemPrompt.Trim());
                sb.AppendLine("<|im_end|>");
            }

            int start = Math.Max(0, history.Count - 8);
            for (int i = start; i < history.Count; i++)
            {
                var msg = history[i];
                // §0: Preserve distinct tool role - never let model think it generated tool output
                string role = msg.Role switch
                {
                    "user" => "user",
                    "tool" => "user", // tool results are user-visible observations, but flagged distinctly
                    "system" => "system",
                    _ => "assistant"
                };
                string content = msg.Content.Trim();
                // For tool messages, ensure they are clearly marked as system-injected observation
                if (msg.Role == "tool" && !content.StartsWith("Observation:", StringComparison.OrdinalIgnoreCase))
                    content = $"Observation: {content}";
                sb.AppendLine($"<|im_start|>{role}");
                sb.AppendLine(content);
                sb.AppendLine("<|im_end|>");
            }

            sb.Append("<|im_start|>assistant\n");
            string prompt = sb.ToString();

            LLamaWeights weights;
            ModelParams modelParams;

            lock (_lock)
            {
                if (!_isLoaded || _weights == null || _modelParams == null)
                    throw new InvalidOperationException("No GGUF model loaded.");
                weights = _weights;
                modelParams = _modelParams;
            }

            bool gateAcquired = false;
            try
            {
                await _decodeGate.WaitAsync(ct);
                gateAcquired = true;
                // NOTE: StatelessExecutor is not IDisposable in this LLamaSharp
                // version — its native context frees via finalizer. Do NOT wrap
                // in using (CS1674); the decode gate bounds concurrent contexts.
                var executor = new StatelessExecutor(weights, modelParams);

            var sampling = new DefaultSamplingPipeline
            {
                Temperature = options.Temperature > 0 ? options.Temperature : 0.7f,
                TopP = options.TopP > 0 ? options.TopP : 0.9f
            };

            var baseStops = new List<string>
            {
                "User:",
                "\nUser:",
                "Assistant:",
                "\nAssistant:",
                "<|im_end|>",
                "<|endoftext|>",
                "<|im_start|>"
            };
            if (options.StopSequences != null)
            {
                foreach (var s in options.StopSequences)
                {
                    if (!string.IsNullOrWhiteSpace(s) && !baseStops.Contains(s))
                        baseStops.Add(s);
                }
            }
            // §2: Always hard-stop before a hallucinated Observation to enforce harness grounding
            foreach (var guard in new[] { "Observation:", "Observation :", "Result:", "Result :" })
                if (!baseStops.Contains(guard)) baseStops.Add(guard);

            var inferenceParams = new InferenceParams
            {
                MaxTokens = options.MaxTokens > 0 ? options.MaxTokens : 512,
                SamplingPipeline = sampling,
                AntiPrompts = baseStops
            };

            IAsyncEnumerable<string>? stream = null;
            string? initError = null;
            try
            {
                stream = executor.InferAsync(prompt, inferenceParams, ct);
            }
            catch (Exception ex)
            {
                initError = $"\n[GGUF Inference Error]: {ex.Message}";
            }

            if (initError != null)
            {
                if (initError.Contains("NoKvSlot", StringComparison.OrdinalIgnoreCase) || initError.Contains("llama_decode", StringComparison.OrdinalIgnoreCase))
                {
                    yield return "\n[SYSTEM] Assistant's local model ran out of memory mid-task and had to restart its context — please retry. ";
                }
                else
                {
                    yield return initError;
                }
                yield break;
            }

            if (stream != null)
            {
                await foreach (var token in stream.WithCancellation(ct))
                {
                    if (!string.IsNullOrEmpty(token))
                    {
                        // §1: Map raw backend error to plain language per terminal-state contract
                        if (token.Contains("NoKvSlot", StringComparison.OrdinalIgnoreCase) || token.Contains("llama_decode failed", StringComparison.OrdinalIgnoreCase))
                        {
                            yield return "\n[SYSTEM] Assistant's local model ran out of memory mid-task and had to restart its context — retrying now. ";
                            break;
                        }
                        if (token.Contains("<|im_end|>") || token.Contains("<|endoftext|>"))
                        {
                            string cleaned = token.Replace("<|im_end|>", "").Replace("<|endoftext|>", "");
                            if (!string.IsNullOrWhiteSpace(cleaned)) yield return cleaned;
                            break;
                        }

                        if (token.Trim() == "User:" || token.Trim() == "Assistant:" || token.Trim() == "<|im_start|>")
                        {
                            break;
                        }

                        yield return token;
                    }
                }
            }
            }
            finally
            {
                if (gateAcquired) _decodeGate.Release();
            }
        }

        public async Task<string> GenerateAsync(IReadOnlyList<Agent.ChatMessage> history, string systemPrompt, InferenceOptions options, CancellationToken ct = default)
        {
            var result = new System.Text.StringBuilder();
            await foreach (var token in GenerateStreamAsync(history, systemPrompt, options, ct))
            {
                result.Append(token);
                if (ct.IsCancellationRequested) break;
            }
            return result.ToString();
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _isLoaded = false;
                _currentModel = null;
                _weights?.Dispose();
                _weights = null;
                _modelParams = null;
            }
        }
    }
}
