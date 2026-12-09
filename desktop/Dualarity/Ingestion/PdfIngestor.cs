using System;
using System.Collections.Generic;
using System.IO;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace HIDE.Dualarity.Ingestion
{
    /// <summary>
    /// PDF text and location extraction via PdfPig.
    /// <para>
    /// PdfPig is used rather than iText7 because iText7 is AGPL, which would force HIDE's own
    /// source open on distribution. PdfPig is Apache-2.0. PdfPig deliberately does not
    /// rasterize - page images for the viewer come from Docnet.Core in the WPF layer, while this
    /// class owns text and page numbers.
    /// </para>
    /// </summary>
    public sealed class PdfIngestor : IDocumentIngestor
    {
        private static readonly string[] Extensions = { ".pdf" };

        private readonly SentenceSegmenter _segmenter;

        public PdfIngestor(SentenceSegmenter? segmenter = null)
        {
            _segmenter = segmenter ?? new SentenceSegmenter();
        }

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public bool CanIngest(string path)
            => !string.IsNullOrEmpty(path) &&
               string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase);

        public IngestedDocument Ingest(string path)
        {
            if (!File.Exists(path))
                throw new DocumentIngestionException(path, "PDF not found: " + path);

            var sentences = new List<DocumentSegment>();
            var paragraphs = new List<DocumentSegment>();
            int pageCount;

            try
            {
                using PdfDocument document = PdfDocument.Open(path);
                pageCount = document.NumberOfPages;

                foreach (Page page in document.GetPages())
                {
                    int pageNumber = page.Number;

                    // ContentOrderTextExtractor follows the PDF's content stream order, which
                    // reads far better than raw glyph order on multi-column layouts. It can
                    // still fail on unusual content streams, so page.Text is the fallback -
                    // degraded ordering beats losing the page entirely.
                    string text;
                    try
                    {
                        text = ContentOrderTextExtractor.GetText(page);
                    }
                    catch
                    {
                        text = page.Text;
                    }

                    SegmentBuilder.AddFrom(
                        text,
                        offset => DocumentLocation.OnPage(pageNumber, offset),
                        _segmenter,
                        sentences,
                        paragraphs);
                }
            }
            catch (DocumentIngestionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new DocumentIngestionException(
                    path, "Failed to read PDF '" + Path.GetFileName(path) + "': " + ex.Message, ex);
            }

            return new IngestedDocument(path, sentences, paragraphs) { PageCount = pageCount };
        }

        /// <summary>
        /// Per-page plain text, in page order. This is what the PDF viewer binds to for its
        /// text layer, so the viewer and the engine share one parse of the file.
        /// </summary>
        public static IReadOnlyList<string> ExtractPageTexts(string path)
        {
            var pages = new List<string>();

            try
            {
                using PdfDocument document = PdfDocument.Open(path);
                foreach (Page page in document.GetPages())
                {
                    try { pages.Add(ContentOrderTextExtractor.GetText(page)); }
                    catch { pages.Add(page.Text); }
                }
            }
            catch (Exception ex)
            {
                throw new DocumentIngestionException(
                    path, "Failed to read PDF '" + Path.GetFileName(path) + "': " + ex.Message, ex);
            }

            return pages;
        }
    }
}
