using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace HIDE.AI.RAG
{
    public class WorkspaceIndexer
    {
        private readonly string _indexPath;

        public WorkspaceIndexer(string workspacePath)
        {
            _indexPath = Path.Combine(workspacePath, ".hide", "ai", "index");
            if (!Directory.Exists(_indexPath)) Directory.CreateDirectory(_indexPath);
        }

        public async Task IndexWorkspaceAsync(string rootPath)
        {
            // 1. Scan files
            var files = Directory.GetFiles(rootPath, "*.*", SearchOption.AllDirectories);

            foreach (var file in files)
            {
                if (ShouldIgnore(file)) continue;

                // 2. Chunk file
                var chunks = ChunkFile(file);

                // 3. Generate Embeddings & Store in LanceDB
                // Note: This would typically use a local ONNX model (BGE/MiniLM)
                // and the LanceDB .NET wrapper.
                await StoreChunksAsync(file, chunks);
            }
        }

        private bool ShouldIgnore(string path)
        {
            string ext = Path.GetExtension(path).ToLower();
            string[] ignoredExts = { ".exe", ".dll", ".bin", ".png", ".jpg", ".zip" };
            string[] ignoredDirs = { ".git", ".hide", "bin", "obj" };

            foreach (var dir in ignoredDirs) if (path.Contains(Path.DirectorySeparatorChar + dir + Path.DirectorySeparatorChar)) return true;
            foreach (var ex in ignoredExts) if (ext == ex) return true;

            return false;
        }

        private List<CodeChunk> ChunkFile(string path)
        {
            var chunks = new List<CodeChunk>();
            string content = File.ReadAllText(path);

            // Simple line-based chunking for now
            // Production version would use Tree-sitter for semantic boundaries
            int chunkSize = 500; // chars
            for (int i = 0; i < content.Length; i += chunkSize)
            {
                int length = Math.Min(chunkSize, content.Length - i);
                chunks.Add(new CodeChunk
                {
                    Content = content.Substring(i, length),
                    FilePath = path,
                    StartIndex = i
                });
            }
            return chunks;
        }

        private async Task StoreChunksAsync(string filePath, List<CodeChunk> chunks)
        {
            // Integration with LanceDB would go here
            await Task.CompletedTask;
        }
    }

    public class CodeChunk
    {
        public string Content { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public int StartIndex { get; set; }
    }
}
