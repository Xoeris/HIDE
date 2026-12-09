using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Ingestion
{
    /// <summary>
    /// One paragraph of a DOCX, flattened for both the viewer and the engine.
    /// The viewer maps these onto FlowDocument blocks; the engine segments their text.
    /// </summary>
    public sealed record DocxParagraph(
        int Index,
        string Text,
        string? StyleId,
        int OutlineLevel,
        bool IsListItem,
        IReadOnlyList<DocxRun> Runs);

    /// <summary>A formatting run inside a paragraph. Enough to render a readable preview, not full fidelity.</summary>
    public sealed record DocxRun(string Text, bool Bold, bool Italic, bool Underline, double? FontSize);

    /// <summary>
    /// DOCX text and paragraph-index extraction via in-house OpenXML reader using BCL
    /// System.IO.Compression.ZipArchive and System.Xml.Linq.
    /// </summary>
    public sealed class DocxIngestor : IDocumentIngestor
    {
        private static readonly string[] Extensions = { ".docx" };
        private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        private readonly SentenceSegmenter _segmenter;

        public DocxIngestor(SentenceSegmenter? segmenter = null)
        {
            _segmenter = segmenter ?? new SentenceSegmenter();
        }

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public bool CanIngest(string path)
            => !string.IsNullOrEmpty(path) &&
               string.Equals(Path.GetExtension(path), ".docx", StringComparison.OrdinalIgnoreCase);

        public IngestedDocument Ingest(string path)
        {
            IReadOnlyList<DocxParagraph> docxParagraphs = ExtractParagraphs(path);

            var sentences = new List<DocumentSegment>();
            var paragraphs = new List<DocumentSegment>();

            foreach (DocxParagraph paragraph in docxParagraphs)
            {
                int index = paragraph.Index;

                // Each paragraph is segmented on its own so a sentence's ParagraphIndex is
                // unambiguous - that index is what the viewer scrolls to on click-through.
                SegmentBuilder.AddFrom(
                    paragraph.Text,
                    offset => DocumentLocation.InParagraph(index, offset),
                    _segmenter,
                    sentences,
                    paragraphs);
            }

            return new IngestedDocument(path, sentences, paragraphs);
        }

        /// <summary>
        /// Flattens the document body into paragraphs with run formatting. This is the parse the
        /// DOCX viewer renders from, so there is exactly one read per file.
        /// </summary>
        public static IReadOnlyList<DocxParagraph> ExtractParagraphs(string path)
        {
            if (!File.Exists(path))
                throw new DocumentIngestionException(path, "DOCX not found: " + path);

            var results = new List<DocxParagraph>();

            try
            {
                using var fileStream = File.OpenRead(path);
                using var archive = new ZipArchive(fileStream, ZipArchiveMode.Read);

                ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "word/document.xml", StringComparison.OrdinalIgnoreCase));

                if (entry == null)
                    throw new DocumentIngestionException(path, "DOCX has no word/document.xml entry.");

                XDocument document;
                using (var entryStream = entry.Open())
                {
                    document = XDocument.Load(entryStream);
                }

                XElement? body = document.Root?.Element(W + "body");
                if (body == null)
                    throw new DocumentIngestionException(path, "DOCX has no document body.");

                int index = 0;

                // Descendants rather than direct children: paragraphs nested inside tables and
                // text boxes carry real content and would otherwise be silently dropped.
                foreach (XElement paragraph in body.Descendants(W + "p"))
                {
                    XElement? properties = paragraph.Element(W + "pPr");
                    string? styleId = properties?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;

                    var runs = new List<DocxRun>();
                    var text = new StringBuilder();

                    foreach (XElement run in paragraph.Descendants(W + "r"))
                    {
                        XElement? runProperties = run.Element(W + "rPr");

                        bool bold = IsFormattingActive(runProperties?.Element(W + "b"));
                        bool italic = IsFormattingActive(runProperties?.Element(W + "i"));

                        XElement? underlineEl = runProperties?.Element(W + "u");
                        bool underline = false;
                        if (underlineEl != null)
                        {
                            string? uVal = underlineEl.Attribute(W + "val")?.Value;
                            underline = uVal == null || !string.Equals(uVal, "none", StringComparison.OrdinalIgnoreCase);
                        }

                        double? fontSize = null;
                        string? halfPoints = runProperties?.Element(W + "sz")?.Attribute(W + "val")?.Value;
                        if (!string.IsNullOrEmpty(halfPoints) &&
                            double.TryParse(halfPoints, System.Globalization.NumberStyles.Number,
                                System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                        {
                            // OpenXML stores size in half-points.
                            fontSize = parsed / 2.0;
                        }

                        var runText = new StringBuilder();
                        foreach (XElement child in run.Elements())
                        {
                            if (child.Name == W + "t")
                            {
                                runText.Append(child.Value);
                            }
                            else if (child.Name == W + "tab")
                            {
                                runText.Append('\t');
                            }
                            else if (child.Name == W + "br" || child.Name == W + "cr")
                            {
                                runText.Append('\n');
                            }
                        }

                        if (runText.Length == 0) continue;

                        runs.Add(new DocxRun(runText.ToString(), bold, italic, underline, fontSize));
                        text.Append(runText);
                    }

                    int outlineLevel = 0;
                    if (!string.IsNullOrEmpty(styleId) &&
                        styleId!.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(styleId.Substring("Heading".Length), out int level))
                    {
                        outlineLevel = level;
                    }

                    bool isListItem = properties?.Element(W + "numPr") != null;

                    results.Add(new DocxParagraph(
                        index++, text.ToString(), styleId, outlineLevel, isListItem, runs));
                }
            }
            catch (DocumentIngestionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new DocumentIngestionException(
                    path, "Failed to read DOCX '" + Path.GetFileName(path) + "': " + ex.Message, ex);
            }

            return results;
        }

        private static bool IsFormattingActive(XElement? element)
        {
            if (element == null) return false;
            string? val = element.Attribute(W + "val")?.Value;
            if (val == null) return true; // e.g. <w:b/> without val is active
            return !string.Equals(val, "0", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(val, "off", StringComparison.OrdinalIgnoreCase);
        }
    }
}
