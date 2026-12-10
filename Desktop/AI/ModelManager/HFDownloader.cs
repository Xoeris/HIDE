using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using HIDE.AI.Xalme;

namespace HIDE.AI.ModelManager
{
    public class HFDownloader
    {
        private readonly ModelRegistry _registry;
        private readonly string _downloadDir;
        private readonly HttpClient _httpClient;

        public HFDownloader(ModelRegistry registry, string downloadDir)
        {
            _registry = registry;
            _downloadDir = downloadDir;
            _httpClient = new HttpClient();

            if (!Directory.Exists(_downloadDir))
            {
                Directory.CreateDirectory(_downloadDir);
            }
        }

        public async Task<ModelMetadata> DownloadModelAsync(
            string repoId,
            string filename,
            Action<long, long>? onProgress = null)
        {
            string url = $"https://huggingface.co/{repoId}/resolve/main/{filename}";
            string targetPath = Path.Combine(_downloadDir, filename);

            long existingSize = 0;
            if (File.Exists(targetPath))
            {
                existingSize = new FileInfo(targetPath).Length;
            }

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existingSize > 0)
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existingSize, null);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            if (totalBytes.HasValue) totalBytes += existingSize;

            using var contentStream = await response.Content.ReadAsStreamAsync();
            using var fileStream = new FileStream(targetPath, existingSize > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);

            var buffer = new byte[8192];
            long totalRead = existingSize;
            int read;

            while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await fileStream.WriteAsync(buffer, 0, read);
                totalRead += read;
                onProgress?.Invoke(totalRead, totalBytes ?? -1);
            }

            var metadata = new ModelMetadata
            {
                Id = $"{repoId}-{filename}".ToLowerInvariant(),
                Name = filename,
                Path = targetPath,
                Format = DetectFormat(targetPath, filename),
                Size = totalRead,
                DateAdded = DateTime.Now,
                Source = ModelSource.HuggingFace,
                Repo = repoId
            };

            // If it's a GGUF, read detailed header
            if (GgufFormat.TryReadHeader(targetPath, out var gh) && gh != null)
            {
                metadata.Format = ModelFormat.GGUF;
                if (!string.IsNullOrWhiteSpace(gh.Name)) metadata.Name = gh.Name;
                metadata.Architecture = gh.Architecture;
                metadata.Quantization = gh.Quantization;
            }

            _registry.RegisterModel(metadata);
            return metadata;
        }

        private ModelFormat DetectFormat(string filePath, string filename)
        {
            if (File.Exists(filePath))
            {
                if (GgufFormat.TryReadHeader(filePath, out _)) return ModelFormat.GGUF;
                if (XescFormat.TryReadHeader(filePath, out _)) return ModelFormat.XESC;
            }

            if (filename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || filename.Contains("gguf", StringComparison.OrdinalIgnoreCase)) return ModelFormat.GGUF;
            if (filename.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) return ModelFormat.ONNX;
            if (filename.EndsWith(".xesc", StringComparison.OrdinalIgnoreCase)) return ModelFormat.XESC;
            if (filename.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) return ModelFormat.Safetensors;
            if (filename.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) || filename.EndsWith(".pth", StringComparison.OrdinalIgnoreCase) || filename.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) return ModelFormat.PyTorch;
            if (filename.EndsWith(".tflite", StringComparison.OrdinalIgnoreCase)) return ModelFormat.TFLite;
            return ModelFormat.Universal;
        }
    }
}
