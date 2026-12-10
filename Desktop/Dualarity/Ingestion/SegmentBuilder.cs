using System;
using System.Collections.Generic;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Ingestion
{
    /// <summary>
    /// Turns a block of raw text plus a location factory into sentence and paragraph segments.
    /// Shared by every ingestor so the normalize-then-segment pipeline is identical regardless
    /// of source format - a passage copied from a PDF into a DOCX must produce the same
    /// segments from both, or it will not match itself.
    /// </summary>
    internal static class SegmentBuilder
    {
        /// <summary>
        /// Segments one unit of source text (a PDF page, or a DOCX paragraph).
        /// </summary>
        /// <param name="rawText">Text as extracted, before normalization.</param>
        /// <param name="locate">Maps a character offset within the normalized text to a location.</param>
        /// <param name="segmenter">Shared segmenter instance.</param>
        /// <param name="sentences">Collected sentence segments (appended to).</param>
        /// <param name="paragraphs">Collected paragraph segments (appended to).</param>
        public static void AddFrom(
            string? rawText,
            Func<int, DocumentLocation> locate,
            SentenceSegmenter segmenter,
            List<DocumentSegment> sentences,
            List<DocumentSegment> paragraphs)
        {
            string normalized = TextNormalizer.Normalize(rawText);
            if (normalized.Length == 0) return;

            foreach (TextSpan span in segmenter.Segment(normalized))
            {
                string comparable = TextNormalizer.NormalizeForComparison(span.Text);
                if (comparable.Length == 0) continue;

                sentences.Add(new DocumentSegment(
                    span.Text, comparable, locate(span.Start), SegmentGranularity.Sentence));
            }

            // Paragraphs are the blank-line-delimited blocks of the same normalized text, so a
            // paragraph-granularity run sees exactly the text its sentences came from.
            int offset = 0;
            foreach (string block in normalized.Split(new[] { "\n\n" }, StringSplitOptions.None))
            {
                string trimmed = block.Trim();
                if (trimmed.Length > 0)
                {
                    string comparable = TextNormalizer.NormalizeForComparison(trimmed);
                    if (comparable.Length > 0)
                    {
                        paragraphs.Add(new DocumentSegment(
                            trimmed, comparable, locate(offset), SegmentGranularity.Paragraph));
                    }
                }
                offset += block.Length + 2;
            }
        }
    }
}
