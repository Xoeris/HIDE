using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HIDE.AI.ModelManager;

namespace HIDE.AI.Inference
{
    public interface IInferenceProvider : IDisposable
    {
        Task LoadModelAsync(ModelMetadata model, CancellationToken ct = default);
        IAsyncEnumerable<string> GenerateStreamAsync(IReadOnlyList<Agent.ChatMessage> history, string systemPrompt, InferenceOptions options, CancellationToken ct = default);
        Task<string> GenerateAsync(IReadOnlyList<Agent.ChatMessage> history, string systemPrompt, InferenceOptions options, CancellationToken ct = default);

        /// <summary>
        /// The token capacity of the currently loaded model, as reported by the provider
        /// (e.g., from the GGUF header). Used by <see cref="EffortProfile.ClampTo"/> to ensure
        /// the requested generation budget never overruns the model's context window.
        /// Returns a safe default (4096) when no model is loaded.
        /// </summary>
        int ResolvedContextTokens { get; }
    }

    /// <summary>
    /// Kept for backward compatibility. New code should resolve an <see cref="EffortProfile"/>
    /// instead of switching on this enum.
    /// </summary>
    public enum EffortLevel
    {
        Disabled,
        Pro,
        Max
    }

    public class InferenceOptions
    {
        public int MaxTokens { get; set; } = 2048;
        public float Temperature { get; set; } = 0.7f;
        public float TopP { get; set; } = 0.95f;
        public List<string>? StopSequences { get; set; }
        public int GpuLayers { get; set; } = -1; // -1 for auto
        public EffortLevel Effort { get; set; } = EffortLevel.Pro;

        /// <summary>
        /// The resolved <see cref="EffortProfile"/> that produced this options object.
        /// Null when options were constructed without a profile (legacy path).
        /// </summary>
        public EffortProfile? Profile { get; set; }

        /// <summary>
        /// Compatibility shim. Prefer constructing options from an <see cref="EffortProfile"/>
        /// directly via <see cref="FromProfile"/>.
        /// </summary>
        public static InferenceOptions FromEffort(EffortLevel effort)
        {
            return effort switch
            {
                EffortLevel.Disabled => new InferenceOptions
                {
                    MaxTokens = 1024,
                    Temperature = 0.2f,
                    TopP = 0.90f,
                    Effort = EffortLevel.Disabled
                },
                EffortLevel.Max => new InferenceOptions
                {
                    MaxTokens = 4096,
                    Temperature = 0.5f,
                    TopP = 0.98f,
                    Effort = EffortLevel.Max
                },
                _ => new InferenceOptions
                {
                    MaxTokens = 2048,
                    Temperature = 0.35f,
                    TopP = 0.95f,
                    Effort = EffortLevel.Pro
                }
            };
        }

        /// <summary>
        /// Construct options directly from an <see cref="EffortProfile"/>. This is the
        /// primary construction path for all new code — it keeps options in sync with
        /// the profile without any additional switch-on-enum in the engine.
        /// </summary>
        public static InferenceOptions FromProfile(EffortProfile profile)
        {
            return new InferenceOptions
            {
                MaxTokens   = profile.MaxTokens,
                Temperature = profile.Temperature,
                TopP        = profile.TopP,
                Effort      = profile.Mode == EffortMode.Max ? EffortLevel.Max : EffortLevel.Pro,
                Profile     = profile
            };
        }
    }
}
