using System;
using System.Collections.Generic;
using System.IO;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Ingestion
{
    /// <summary>
    /// Resolves a file to its ingestor. One lookup table rather than an if-chain at every call
    /// site, so adding a format means registering an ingestor and nothing else.
    /// </summary>
    public sealed class DocumentIngestorRegistry
    {
        private readonly List<IDocumentIngestor> _ingestors = new List<IDocumentIngestor>();
        private readonly Dictionary<string, IDocumentIngestor> _byExtension =
            new Dictionary<string, IDocumentIngestor>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Registry with the built-in PDF, DOCX and plain-text ingestors, sharing one segmenter.</summary>
        public static DocumentIngestorRegistry CreateDefault(SentenceSegmenter? segmenter = null)
        {
            SentenceSegmenter shared = segmenter ?? new SentenceSegmenter();
            var registry = new DocumentIngestorRegistry();
            registry.Register(new PdfIngestor(shared));
            registry.Register(new DocxIngestor(shared));
            registry.Register(new TxtIngestor(shared));
            return registry;
        }

        public void Register(IDocumentIngestor ingestor)
        {
            if (ingestor == null) throw new ArgumentNullException(nameof(ingestor));

            _ingestors.Add(ingestor);
            foreach (string extension in ingestor.SupportedExtensions)
                _byExtension[extension] = ingestor;
        }

        public IReadOnlyCollection<string> SupportedExtensions => _byExtension.Keys;

        public bool CanIngest(string path)
            => !string.IsNullOrEmpty(path) && _byExtension.ContainsKey(Path.GetExtension(path));

        public IDocumentIngestor? Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            return _byExtension.TryGetValue(Path.GetExtension(path), out IDocumentIngestor? ingestor)
                ? ingestor
                : null;
        }

        public IngestedDocument Ingest(string path)
        {
            IDocumentIngestor? ingestor = Resolve(path);
            if (ingestor == null)
            {
                throw new DocumentIngestionException(
                    path, "No ingestor registered for '" + Path.GetExtension(path) + "'.");
            }
            return ingestor.Ingest(path);
        }
    }
}
