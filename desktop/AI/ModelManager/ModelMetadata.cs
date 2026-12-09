using System;

namespace HIDE.AI.ModelManager
{
    public enum ModelFormat
    {
        GGUF,           // llama.cpp / GGML Universal Format (Qwen, Llama, DeepSeek, Mistral, Gemma, Phi, etc.)
        Safetensors,    // HuggingFace / Transformers Safetensors (.safetensors, .bin)
        ONNX,           // ONNX Runtime / DirectML (.onnx)
        PyTorch,        // PyTorch (.pt, .pth, .bin)
        HuggingFace,    // HuggingFace Hub / Model Directory Repository
        TFLite,         // TensorFlow Lite / Edge AI (.tflite)
        XESC,           // Xalme Model (Xoeris Enhanced System Computing container)
        Universal,      // Universal Auto-detect / Any Core LLM Architecture
        Ollama,         // Ollama Managed Model
        OpenAI          // OpenAI-compatible Remote Model
    }

    public enum ModelSource
    {
        HuggingFace,
        Local,
        Ollama,
        Custom,
        OpenAI
    }

    public class ModelMetadata
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public ModelFormat Format { get; set; } = ModelFormat.Universal;
        public long Size { get; set; }
        public string? Architecture { get; set; }
        public string? Quantization { get; set; }
        public string? Parameters { get; set; }
        public DateTime DateAdded { get; set; }
        public ModelSource Source { get; set; } = ModelSource.Local;
        public string? Repo { get; set; }

        // ── Capability flags ──────────────────────────────────────────────────
        /// <summary>
        /// True when the model natively emits reasoning/thinking tokens (e.g. QwQ,
        /// DeepSeek-R1, Qwen3-thinking variants). Detected at scan time from filename
        /// and architecture keywords. When false, Assistant uses harness-level CoT emulation
        /// instead when "Enable Thinking" is toggled on.
        /// </summary>
        public bool SupportsThinking { get; set; } = false;

        /// <summary>
        /// True when the model supports effort-tier switching (Pro vs Max = different
        /// token budget and temperature). Defaults true for all local llama.cpp models
        /// since the InferenceOptions.FromEffort() mapping always produces a real delta.
        /// </summary>
        public bool SupportsEffortTiers { get; set; } = true;
    }
}
