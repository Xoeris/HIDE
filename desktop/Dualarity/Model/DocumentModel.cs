using System;
using System.Collections.Generic;

namespace HIDE.Dualarity.Model
{
    /// <summary>
    /// Where a piece of text sits inside its source document.
    /// <para>
    /// This is deliberately the same type the HIDE viewers navigate by: a dualarity result
    /// carries one of these, and the panel hands it straight to
    /// <c>PdfDocumentViewModel.GoToPage</c> / <c>DocxDocumentViewModel.GoToParagraph</c>.
    /// That is what makes a result row a live navigation target instead of a label.
    /// </para>
    /// </summary>
    /// <param name="PageNumber">1-based page, for PDFs. Null for DOCX/TXT.</param>
    /// <param name="ParagraphIndex">0-based paragraph, for DOCX/TXT. Null for PDF.</param>
    /// <param name="CharOffset">Character offset of the segment within its page/paragraph.</param>
    public readonly record struct DocumentLocation(int? PageNumber, int? ParagraphIndex, int CharOffset)
    {
        public static DocumentLocation OnPage(int pageNumber, int charOffset = 0)
            => new DocumentLocation(pageNumber, null, charOffset);

        public static DocumentLocation InParagraph(int paragraphIndex, int charOffset = 0)
            => new DocumentLocation(null, paragraphIndex, charOffset);

        public override string ToString()
        {
            if (PageNumber.HasValue) return "p. " + PageNumber.Value.ToString();
            if (ParagraphIndex.HasValue) return "¶ " + (ParagraphIndex.Value + 1).ToString();
            return "offset " + CharOffset.ToString();
        }
    }

    /// <summary>Granularity at which a document was split for comparison.</summary>
    public enum SegmentGranularity
    {
        Sentence,
        Paragraph
    }

    /// <summary>
    /// One comparable unit of text (a sentence or a paragraph) plus where it came from.
    /// <paramref name="NormalizedText"/> is what the engine actually scores;
    /// <paramref name="Text"/> is preserved verbatim for display in the diff pane.
    /// </summary>
    public sealed record DocumentSegment(
        string Text,
        string NormalizedText,
        DocumentLocation Location,
        SegmentGranularity Granularity)
    {
        /// <summary>Index assigned when the segment is added to a corpus. -1 until then.</summary>
        public int CorpusId { get; internal set; } = -1;

        /// <summary>Path of the document this came from. Set by the corpus.</summary>
        public string SourcePath { get; internal set; } = string.Empty;
    }

    /// <summary>The full result of parsing one file. Produced once, consumed by both the viewer and the engine.</summary>
    public sealed record IngestedDocument(
        string Path,
        IReadOnlyList<DocumentSegment> Sentences,
        IReadOnlyList<DocumentSegment> Paragraphs)
    {
        /// <summary>Total pages, for PDFs. Null for formats without pagination.</summary>
        public int? PageCount { get; init; }

        public IReadOnlyList<DocumentSegment> SegmentsFor(SegmentGranularity granularity)
            => granularity == SegmentGranularity.Paragraph ? Paragraphs : Sentences;
    }
}
