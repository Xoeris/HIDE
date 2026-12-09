using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace HIDE.Services
{
    /// <summary>
    /// Writes edited paragraph texts back into a DOCX without touching anything else.
    /// <para>
    /// Only <c>w:t</c> contents change: paragraph properties (styles, numbering, spacing,
    /// alignment), run properties (bold/italic/underline/size), tables, images, headers,
    /// footnotes and every other body element are preserved byte-for-byte. A paragraph's new
    /// text is redistributed across the runs that already carried text, proportionally to
    /// their original lengths, so aggregate text is always exact while formatting boundaries
    /// stay where they were. Line breaks become <c>w:br/</c>, tabs become <c>w:tab/</c>.
    /// </para>
    /// <para>
    /// Paragraphs are matched by ordinal over <c>Body.Descendants(W + "p")</c> — the
    /// same walk <c>DocxIngestor.ExtractParagraphs</c> uses — so slot <c>i</c> is paragraph
    /// <c>i</c> the viewer showed. Paragraphs with no text-bearing runs (drawings-only, pure
    /// field codes) are left untouched, never blanked.
    /// </para>
    /// </summary>
    public static class DocxTextSaver
    {
        private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        public enum SaveOutcome
        {
            Saved,
            /// File on disk no longer has the expected paragraph count (edited elsewhere).
            StructureChangedOnDisk,
            FileLocked,
            Failed,
        }

        public sealed record SaveResult(SaveOutcome Outcome, string? ErrorMessage = null);

        /// <param name="path">The .docx file to update in place.</param>
        /// <param name="slotTexts">
        /// New text per paragraph slot, in ingestor order. Must contain exactly
        /// <paramref name="expectedSlotCount"/> entries.
        /// </param>
        public static SaveResult ApplyTexts(string path, IReadOnlyList<string> slotTexts, int expectedSlotCount)
        {
            if (slotTexts.Count != expectedSlotCount)
                return new SaveResult(SaveOutcome.Failed,
                    $"Internal error: {slotTexts.Count} edited paragraphs for {expectedSlotCount} document slots.");

            try
            {
                using (var fileStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Update))
                {
                    ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(e.FullName, "word/document.xml", StringComparison.OrdinalIgnoreCase));
                    if (entry == null)
                        return new SaveResult(SaveOutcome.Failed, "DOCX has no document body.");

                    XDocument document;
                    using (var entryStream = entry.Open())
                    {
                        document = XDocument.Load(entryStream);
                    }

                    XElement? body = document.Root?.Element(W + "body");
                    if (body == null)
                        return new SaveResult(SaveOutcome.Failed, "DOCX has no document body.");

                    List<XElement> paras = body.Descendants(W + "p").ToList();
                    if (paras.Count != expectedSlotCount)
                        return new SaveResult(SaveOutcome.StructureChangedOnDisk,
                            $"The file now has {paras.Count} paragraphs but {expectedSlotCount} were loaded. " +
                            "It changed on disk since opening — reload before saving.");

                    for (int i = 0; i < paras.Count; i++)
                        SetParagraphText(paras[i], slotTexts[i] ?? "");

                    // Overwrite the entry with updated XML
                    entry.Delete();
                    ZipArchiveEntry newEntry = archive.CreateEntry("word/document.xml", CompressionLevel.Optimal);
                    using (var writeStream = newEntry.Open())
                    {
                        document.Save(writeStream);
                    }
                }

                return new SaveResult(SaveOutcome.Saved);
            }
            catch (IOException)
            {
                return new SaveResult(SaveOutcome.FileLocked,
                    "The file is locked — close it in Word (or whatever holds it) and save again.");
            }
            catch (Exception ex)
            {
                return new SaveResult(SaveOutcome.Failed, "Could not save: " + ex.Message);
            }
        }

        /// Runs that carried text under the ingestor's filter (w:t / tab / break).
        /// Mirrors DocxIngestor exactly: runs whose text content is empty are NOT targets,
        /// so a drawings-only paragraph keeps its (empty) runs rather than gaining text.
        private static List<XElement> TextBearingRuns(XElement paragraph)
        {
            var targets = new List<XElement>();
            foreach (XElement run in paragraph.Descendants(W + "r"))
            {
                var sb = new StringBuilder();
                foreach (XElement child in run.Elements())
                {
                    if (child.Name == W + "t") sb.Append(child.Value);
                    else if (child.Name == W + "tab") sb.Append('\t');
                    else if (child.Name == W + "br" || child.Name == W + "cr") sb.Append('\n');
                }
                if (sb.Length > 0) targets.Add(run);
            }
            return targets;
        }

        private static string RunText(XElement run)
        {
            var sb = new StringBuilder();
            foreach (XElement child in run.Elements())
            {
                if (child.Name == W + "t") sb.Append(child.Value);
                else if (child.Name == W + "tab") sb.Append('\t');
                else if (child.Name == W + "br" || child.Name == W + "cr") sb.Append('\n');
            }
            return sb.ToString();
        }

        private static void SetParagraphText(XElement paragraph, string newText)
        {
            List<XElement> targets = TextBearingRuns(paragraph);
            if (targets.Count == 0) return;   // drawings-only etc: hands off

            List<string> originals = targets.Select(RunText).ToList();
            int total = originals.Sum(s => s.Length);
            if (total == 0) return;

            // Proportional redistribution; the last run absorbs rounding so the
            // concatenation is always exactly newText.
            int consumed = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                string slice = (i == targets.Count - 1)
                    ? newText.Substring(consumed)
                    : newText.Substring(consumed, (int)Math.Floor((double)originals[i].Length * newText.Length / total));
                consumed += slice.Length;
                ReplaceRunText(targets[i], slice);
            }
        }

        /// Replaces a run's text children with w:t parts split on breaks/tabs.
        /// Run properties (rPr) are untouched, so formatting survives.
        private static void ReplaceRunText(XElement run, string text)
        {
            // Drop old text nodes (w:t, w:tab, w:br, w:cr); keep rPr and everything else.
            var childrenToRemove = run.Elements()
                .Where(c => c.Name == W + "t" || c.Name == W + "tab" || c.Name == W + "br" || c.Name == W + "cr")
                .ToList();
            foreach (var child in childrenToRemove)
                child.Remove();

            if (text.Length == 0) return;

            // Split keeping delimiters: even indices are text, odd are the delimiter char.
            string[] parts = text.Split(new[] { '\n', '\t' });
            var delimiters = new List<char>();
            foreach (char c in text) if (c == '\n' || c == '\t') delimiters.Add(c);

            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length > 0)
                {
                    var t = new XElement(W + "t", parts[i]);
                    if (parts[i][0] == ' ' || parts[i][parts[i].Length - 1] == ' ' ||
                        parts[i][0] == '\t' || parts[i][parts[i].Length - 1] == '\t')
                    {
                        t.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                    }
                    run.Add(t);
                }
                if (i < delimiters.Count)
                {
                    run.Add(delimiters[i] == '\n' ? new XElement(W + "br") : new XElement(W + "tab"));
                }
            }
        }
    }
}
