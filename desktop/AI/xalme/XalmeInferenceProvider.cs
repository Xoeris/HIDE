using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HIDE.AI.Inference;
using HIDE.AI.ModelManager;

namespace HIDE.AI.Xalme
{
    /// <summary>
    /// Pure C++ Native Inference Provider for .xesc models.
    /// Operates fully in-process via HIDEEditorCore.dll with zero Python dependencies.
    /// </summary>
    public class XalmeInferenceProvider : IInferenceProvider
    {
        private ModelMetadata? _currentModel;
        private bool _isLoaded;
        private IntPtr _ctx = IntPtr.Zero;
        private readonly object _lock = new object();
        private CancellationTokenSource? _activeGenCts;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void TokenCallback(string token);

        [DllImport("HIDEEditorXesc.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr BridgeAI_XescInit(string modelPath);

        [DllImport("HIDEEditorXesc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr BridgeAI_XescInitFromMemory(byte[] data, UIntPtr size);

        [DllImport("HIDEEditorXesc.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern void BridgeAI_XescGenerate(
            IntPtr ctx,
            string prompt,
            [MarshalAs(UnmanagedType.FunctionPtr)] TokenCallback callback,
            int maxTokens,
            float temperature,
            float topP);

        [DllImport("HIDEEditorXesc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void BridgeAI_XescFree(IntPtr ctx);

        public bool IsLoaded => _isLoaded;
        public ModelMetadata? CurrentModel => _currentModel;

        /// <summary>
        /// XESC native models are compact; we cap at 8,192 tokens so
        /// <see cref="EffortProfile.ClampTo"/> protects them from over-large budgets.
        /// </summary>
        public int ResolvedContextTokens => 8192;

        public async Task LoadModelAsync(ModelMetadata model, CancellationToken ct = default)
        {
            if (model.Format != ModelFormat.XESC && !model.Path.EndsWith(".xesc", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Model is not an XESC native container.");

            Dispose();

            await Task.Run(() =>
            {
                lock (_lock)
                {
                    try
                    {
                        byte[] unencryptedContainer = XescDecryptor.Unpack(model.Path);
                        _ctx = BridgeAI_XescInitFromMemory(unencryptedContainer, (UIntPtr)unencryptedContainer.Length);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[XalmeInferenceProvider] Memory unpack fallback: {ex.Message}");
                    }

                    if (_ctx == IntPtr.Zero)
                    {
                        _ctx = BridgeAI_XescInit(model.Path);
                    }

                    if (_ctx == IntPtr.Zero)
                    {
                        throw new Exception($"Native C++ XESC loader failed for: {model.Path}");
                    }

                    _currentModel = model;
                    _isLoaded = true;
                }
            }, ct);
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
                sb.AppendLine(systemPrompt.Trim());
                sb.AppendLine();
            }

            int start = Math.Max(0, history.Count - 6);
            for (int i = start; i < history.Count; i++)
            {
                var msg = history[i];
                string roleName = msg.Role == "user" ? "User" : "Assistant";
                string content = msg.Content.Trim();
                if (content.Length > 300) content = content.Substring(0, 300);
                sb.AppendLine($"{roleName}: {content}");
            }

            sb.Append("Assistant: ");
            string prompt = sb.ToString();

            IntPtr localCtx;
            lock (_lock)
            {
                if (!_isLoaded || _ctx == IntPtr.Zero)
                    throw new InvalidOperationException("No model loaded or native context is null.");
                localCtx = _ctx;
            }

            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });

            TokenCallback callback = token =>
            {
                if (!string.IsNullOrEmpty(token))
                {
                    channel.Writer.TryWrite(token);
                }
            };

            var maxTokens = options.MaxTokens > 0 ? options.MaxTokens : 512;
            var temperature = options.Temperature <= 0 ? 0.7f : options.Temperature;
            var topP = options.TopP > 0 ? options.TopP : 0.9f;

            var generationTask = Task.Run(() =>
            {
                try
                {
                    lock (_lock)
                    {
                        if (_ctx != IntPtr.Zero && _ctx == localCtx)
                        {
                            BridgeAI_XescGenerate(localCtx, prompt, callback, maxTokens, temperature, topP);
                        }
                    }
                }
                catch (Exception ex)
                {
                    channel.Writer.TryWrite($"\n[Native Error]: {ex.Message}");
                }
                finally
                {
                    channel.Writer.Complete();
                }
            }, ct);

            while (await channel.Reader.WaitToReadAsync(ct))
            {
                while (channel.Reader.TryRead(out var token))
                {
                    yield return token;
                }
            }

            await generationTask;
        }

        public async Task<string> GenerateAsync(IReadOnlyList<Agent.ChatMessage> history, string systemPrompt, InferenceOptions options, CancellationToken ct = default)
        {
            var sb = new System.Text.StringBuilder();
            await foreach (var token in GenerateStreamAsync(history, systemPrompt, options, ct))
            {
                sb.Append(token);
                if (ct.IsCancellationRequested) break;
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_ctx != IntPtr.Zero)
                {
                    BridgeAI_XescFree(_ctx);
                    _ctx = IntPtr.Zero;
                }
                _isLoaded = false;
                _currentModel = null;
            }
        }
    }
}
