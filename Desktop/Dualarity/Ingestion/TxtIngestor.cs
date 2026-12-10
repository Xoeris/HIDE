using System;
using System.Collections.Generic;
using System.IO;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Ingestion
{
    /// <summary>
    /// Plain-text ingestion. Needs no third-party parser, so it also serves as the reference
    /// implementation the other ingestors are checked against in tests.
    /// </summary>
    public sealed class TxtIngestor : IDocumentIngestor
    {
        private static readonly string[] Extensions =
        {
            ".txt", ".md", ".markdown", ".rst", ".tex", ".log", ".csv"
        };

        private readonly SentenceSegmenter _segmenter;

        public TxtIngestor(SentenceSegmenter? segmenter = null)
        {
            _segmenter = segmenter ?? new SentenceSegmenter();
        }

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public bool CanIngest(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string extension = Path.GetExtension(path);
            foreach (string supported in Extensions)
                if (string.Equals(extension, supported, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public IngestedDocument Ingest(string path)
        {
            if (!File.Exists(path))
                throw new DocumentIngestionException(path, "File not found: " + path);

            string raw;
            try
            {
                // FileShare.ReadWrite so an open editor buffer does not block ingestion.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                raw = reader.ReadToEnd();
            }
            catch (Exception ex)
            {
                throw new DocumentIngestionException(
                    path, "Failed to read '" + Path.GetFileName(path) + "': " + ex.Message, ex);
            }

            var sentences = new List<DocumentSegment>();
            var paragraphs = new List<DocumentSegment>();

            // Plain text has no intrinsic pagination, so locations are paragraph-indexed. The
            // blocks are split before normalization so the index matches what the editor shows.
            string normalized = TextNormalizer.Normalize(raw);
            string[] blocks = normalized.Split(new[] { "\n\n" }, StringSplitOptions.None);

            for (int index = 0; index < blocks.Length; index++)
            {
                int paragraphIndex = index;
                SegmentBuilder.AddFrom(
                    blocks[index],
                    offset => DocumentLocation.InParagraph(paragraphIndex, offset),
                    _segmenter,
                    sentences,
                    paragraphs);
            }

            return new IngestedDocument(path, sentences, paragraphs);
        }
    }
}
