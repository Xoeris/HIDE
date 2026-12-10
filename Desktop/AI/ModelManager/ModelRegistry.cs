using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Linq;
using HIDE.AI.Xalme;

namespace HIDE.AI.ModelManager
{
    public class ModelRegistry
    {
        private readonly string _basePath;
        private readonly string _registryPath;
        private readonly string _modelsDir;
        private readonly Dictionary<string, ModelMetadata> _models = new();

        /// <summary>The managed folder model files are imported/downloaded into and scanned from.</summary>
        public string ModelsDir => _modelsDir;

        public ModelRegistry(string basePath)
        {
            _basePath = basePath;
            _registryPath = Path.Combine(basePath, "models.json");
            _modelsDir = Path.Combine(basePath, "models");

            if (!Directory.Exists(_modelsDir))
            {
                Directory.CreateDirectory(_modelsDir);
            }

            LoadRegistry();
        }

        private bool IsInsideModelsDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            try
            {
                string fullPath = Path.GetFullPath(path);
                string fullModelsDir = Path.GetFullPath(_modelsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return fullPath.StartsWith(fullModelsDir, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private void LoadRegistry()
        {
            if (File.Exists(_registryPath))
            {
                try
                {
                    string json = File.ReadAllText(_registryPath);
                    var modelsList = JsonSerializer.Deserialize<List<ModelMetadata>>(json);
                    if (modelsList != null)
                    {
                        foreach (var model in modelsList)
                        {
                            if (File.Exists(model.Path) && IsInsideModelsDir(model.Path))
                            {
                                if (GgufFormat.TryReadHeader(model.Path, out var gh) && gh != null)
                                {
                                    model.Format = ModelFormat.GGUF;
                                    if (!string.IsNullOrWhiteSpace(gh.Quantization))
                                        model.Quantization = gh.Quantization;
                                }
                                _models[model.Id] = model;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to load model registry: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Paths dropped by the last <see cref="ScanLocalModels"/> call specifically because
        /// they live outside the managed models folder (not because they went missing).
        /// Surfaced in the UI so externally-placed files don't silently "disappear".
        /// </summary>
        public IReadOnlyList<string> LastPrunedOutsideModelsDir => _lastPrunedOutside;
        private readonly List<string> _lastPrunedOutside = new();

        public void ScanLocalModels()
        {
            bool changed = false;

            // Remove any models from registry whose files no longer exist OR are not in models dir
            var invalidKeys = _models.Where(kv => !File.Exists(kv.Value.Path) && !Directory.Exists(kv.Value.Path) || !IsInsideModelsDir(kv.Value.Path))
                                     .Select(kv => kv.Key).ToList();
            _lastPrunedOutside.Clear();
            foreach (var key in invalidKeys)
            {
                // Distinguish "file still exists, just outside the managed folder" (worth
                // telling the user about) from genuinely missing files (quiet prune).
                // NOTE: IsInsideModelsDir returns false for missing files too, so the
                // existence check must come first.
                if (_models.TryGetValue(key, out var pruned)
                    && (File.Exists(pruned.Path) || Directory.Exists(pruned.Path))
                    && !IsInsideModelsDir(pruned.Path))
                {
                    _lastPrunedOutside.Add(pruned.Path);
                }
                _models.Remove(key);
                changed = true;
            }

            if (Directory.Exists(_modelsDir))
            {
                // ── 1. Discover all model files (GGUF, XESC, Safetensors, ONNX, PyTorch, Unsloth, Universal) ───
                var allFiles = Directory.GetFiles(_modelsDir, "*.*", SearchOption.AllDirectories);

                foreach (var file in allFiles)
                {
                    if (!File.Exists(file)) continue;

                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    // Skip system / metadata files
                    if (ext == ".json" || ext == ".txt" || ext == ".md" || ext == ".gitattributes" || ext == ".tmp")
                        continue;

                    string id = Path.GetFileName(file).ToLowerInvariant();
                    string name = Path.GetFileNameWithoutExtension(file);
                    string? arch = null;
                    string? quantization = null;
                    ModelFormat format = ModelFormat.Universal;

                    long fileSize = 0;
                    try { fileSize = new FileInfo(file).Length; } catch { }
                    if (fileSize < 1024) continue; // Skip empty/stub files

                    // A. Check GGUF header
                    if (GgufFormat.TryReadHeader(file, out var ggufHeader) && ggufHeader != null)
                    {
                        format = ModelFormat.GGUF;
                        // The header name is often generic (e.g. "Hf_Format" from a conversion script); keep the file name when it says more.
                        if (!string.IsNullOrWhiteSpace(ggufHeader.Name) && NamesRelated(ggufHeader.Name, name))
                            name = ggufHeader.Name;
                        arch = ggufHeader.Architecture;
                        quantization = ggufHeader.Quantization ?? "GGUF";
                    }
                    // B. Check XESC header
                    else if (XescFormat.TryReadHeader(file, out var xescHeader) && xescHeader != null)
                    {
                        format = ModelFormat.XESC;
                        if (!string.IsNullOrWhiteSpace(xescHeader.Name))
                            name = xescHeader.Name;
                        quantization = !string.IsNullOrWhiteSpace(xescHeader.Version)
                            ? $"XESC v{xescHeader.FormatVersion} ({xescHeader.Version})"
                            : "XESC";
                    }
                    // C. Check HuggingFace / Transformers Safetensors
                    else if (ext == ".safetensors")
                    {
                        format = ModelFormat.Safetensors;
                        quantization = "Safetensors (HuggingFace)";
                    }
                    // D. Check ONNX
                    else if (ext == ".onnx")
                    {
                        format = ModelFormat.ONNX;
                        quantization = "ONNX";
                    }
                    // E. Check PyTorch (.pt, .pth, .bin)
                    else if (ext == ".pt" || ext == ".pth" || ext == ".bin")
                    {
                        format = ModelFormat.PyTorch;
                        quantization = "PyTorch Weights";
                    }
                    // F. Check Unsloth / GGUF by filename
                    else if (file.Contains("gguf", StringComparison.OrdinalIgnoreCase) || file.Contains("unsloth", StringComparison.OrdinalIgnoreCase))
                    {
                        format = ModelFormat.GGUF;
                        quantization = "GGUF";
                    }
                    else
                    {
                        format = ModelFormat.Universal;
                        quantization = "Universal AI Model";
                    }

                    if (_models.TryGetValue(id, out var existing))
                    {
                        existing.Format = format;
                        if (existing.Source == ModelSource.Local && !string.IsNullOrWhiteSpace(name)) existing.Name = name;   // picks up naming fixes for models registered by an older scan
                        if (!string.IsNullOrWhiteSpace(arch)) existing.Architecture = arch;
                        if (!string.IsNullOrWhiteSpace(quantization)) existing.Quantization = quantization;
                        // Re-classify on every scan so renames/updates are reflected without restart
                        ClassifyModelCapabilities(existing);
                    }
                    else
                    {
                        var metadata = new ModelMetadata
                        {
                            Id = id,
                            Name = name,
                            Path = file,
                            Format = format,
                            Size = fileSize,
                            Architecture = arch,
                            Quantization = quantization,
                            DateAdded = DateTime.Now,
                            Source = ModelSource.Local
                        };
                        ClassifyModelCapabilities(metadata);
                        _models[id] = metadata;
                        changed = true;
                        Console.WriteLine($"Auto-registered AI model: {metadata.Name} (Format: {format}, Arch: {arch ?? "Auto"})");
                    }
                }

                // ── 2. Discover HuggingFace Directory Models (folders with config.json) ───
                var subDirs = Directory.GetDirectories(_modelsDir, "*", SearchOption.AllDirectories);
                foreach (var dir in subDirs)
                {
                    string configJson = Path.Combine(dir, "config.json");
                    if (File.Exists(configJson))
                    {
                        string id = Path.GetFileName(dir).ToLowerInvariant();
                        if (!_models.ContainsKey(id))
                        {
                            string dirName = Path.GetFileName(dir);
                            string archName = "Transformer";
                            try
                            {
                                string content = File.ReadAllText(configJson);
                                using var doc = JsonDocument.Parse(content);
                                if (doc.RootElement.TryGetProperty("model_type", out var mt))
                                    archName = mt.GetString() ?? archName;
                                else if (doc.RootElement.TryGetProperty("architectures", out var archs) && archs.GetArrayLength() > 0)
                                    archName = archs[0].GetString() ?? archName;
                            }
                            catch { }

                            long dirSize = 0;
                            try
                            {
                                foreach (var f in Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories))
                                    dirSize += new FileInfo(f).Length;
                            }
                            catch { }

                            var metadata = new ModelMetadata
                            {
                                Id = id,
                                Name = dirName,
                                Path = dir,
                                Format = ModelFormat.HuggingFace,
                                Size = dirSize,
                                Architecture = archName,
                                Quantization = "HuggingFace Repo",
                                DateAdded = DateTime.Now,
                                Source = ModelSource.Local
                            };
                            _models[id] = metadata;
                            changed = true;
                            Console.WriteLine($"Auto-registered HuggingFace directory model: {metadata.Name} (Arch: {archName})");
                        }
                    }
                }
            }

            if (changed)
            {
                SaveRegistry();
            }
        }

        /// <summary>
        /// Classifies whether a model natively supports thinking/reasoning tokens based
        /// on its filename and architecture string. Conservative: unknown models default
        /// to false (safe — they get emulated CoT rather than a silently broken native toggle).
        /// Always logs its classification decision to aid debugging of misclassified models.
        /// </summary>
        private static void ClassifyModelCapabilities(ModelMetadata model)
        {
            // Keywords strongly associated with native reasoning/thinking token training
            // (extended step-by-step internal monologue, not just instruction-following).
            // Sources: QwQ, DeepSeek-R1/R2, Qwen3-thinking, Skywork-o1 lineage naming.
            string haystack = $"{model.Name} {model.Id} {model.Architecture ?? ""}"
                              .ToLowerInvariant();

            bool nativeThinking =
                haystack.Contains("thinking") ||
                haystack.Contains("reason") ||
                haystack.Contains("-r1") ||
                haystack.Contains("-r2") ||
                haystack.Contains("_r1") ||
                haystack.Contains("_r2") ||
                haystack.Contains("qwq") ||
                haystack.Contains("deepseek-r") ||
                haystack.Contains("skywork-o") ||
                haystack.Contains("-o1") ||
                haystack.Contains("-cot");

            // Effort tiers (token budget / temperature delta) work for all local models
            model.SupportsEffortTiers = true;
            model.SupportsThinking   = nativeThinking;

            System.Diagnostics.Debug.WriteLine(
                $"[Assistant CAPABILITY] Model '{model.Name}' ({model.Id}): " +
                $"SupportsThinking={nativeThinking}, SupportsEffortTiers=true" +
                (nativeThinking ? " [native reasoning detected]" : " [no native reasoning — emulated CoT available]"));
        }

        private void SaveRegistry()
        {
            try
            {
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(_models.Values.ToList(), options);
                File.WriteAllText(_registryPath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to save model registry: {ex.Message}");
            }
        }

        public void RegisterModel(ModelMetadata model)
        {
            if (File.Exists(model.Path) && IsInsideModelsDir(model.Path))
            {
                _models[model.Id] = model;
                SaveRegistry();
            }
        }

        private static string Norm(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        /// <summary>True when the two names share a meaningful part (one contains the other once punctuation is ignored).</summary>
        private static bool NamesRelated(string headerName, string fileStem)
        {
            string a = Norm(headerName), b = Norm(fileStem);
            return a.Length > 0 && b.Length > 0 && (b.Contains(a) || a.Contains(b));
        }

        public ModelMetadata? GetModel(string id)
        {
            return _models.TryGetValue(id, out var model) && File.Exists(model.Path) && IsInsideModelsDir(model.Path) ? model : null;
        }

        public List<ModelMetadata> ListModels()
        {
            return _models.Values.Where(m => File.Exists(m.Path) && IsInsideModelsDir(m.Path)).ToList();
        }

        public void RemoveModel(string id)
        {
            if (_models.Remove(id))
            {
                SaveRegistry();
            }
        }

        public bool ValidateModel(string id)
        {
            if (_models.TryGetValue(id, out var model))
            {
                return File.Exists(model.Path) && IsInsideModelsDir(model.Path);
            }
            return false;
        }
    }
}
