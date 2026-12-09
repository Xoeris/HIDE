using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using HIDE.Dualarity.Model;

namespace HIDE.Dualarity.Report
{
    /// <summary>
    /// Turnitin-style exclusion filters, applied at report time — not analysis time — so
    /// toggling them recomputes instantly without re-running the comparison.
    /// All default off, preserving the pre-report behaviour exactly.
    /// </summary>
    public sealed record ReportOptions(
        bool ExcludeBibliography = false,
        bool ExcludeQuotes = false,
        int MinMatchWords = 0);

    /// <summary>One source's share of the similarity index, largest first.</summary>
    public sealed record SourceContribution(
        string SourcePath,
        string SourceName,
        int MatchedWords,
        double PercentOfTotal,
        int MatchCount);

    /// <summary>
    /// The document-level verdict: Turnitin's similarity index is matched words over total
    /// words, broken down per source. Excluded words leave the denominator — like Turnitin,
    /// filtered-out material counts neither for nor against the document.
    /// </summary>
    public sealed record SimilarityReport(
        double OverallPercent,
        int MatchedWords,
        int TotalWords,
        int ExcludedWords,
        int ExcludedSegments,
        int SegmentCount,
        int MatchedSegmentCount,
        IReadOnlyList<SourceContribution> Sources,
        ReportOptions AppliedOptions);

    /// <summary>
    /// Per-segment exclusion decisions over one main document and one set of options.
    /// The panel uses it to hide excluded rows; <see cref="SimilarityReportBuilder"/> uses
    /// it to roll up the numbers. One instance per rebuild — the bibliography cutoff is
    /// located once, not once per row.
    /// </summary>
    public sealed class ReportEvaluator
    {
        private readonly DocumentLocation? _cutoff;
        private readonly ReportOptions _options;

        private ReportEvaluator(IngestedDocument? main, ReportOptions options)
        {
            _options = options;
            _cutoff = options.ExcludeBibliography
                ? SimilarityReportBuilder.FindBibliographyCutoff(main)
                : null;
        }

        public static ReportEvaluator Create(IngestedDocument? main, ReportOptions? options = null) =>
            new ReportEvaluator(main, options ?? new ReportOptions());

        public static int CountWords(string? text) => WordCounter.Count(text);

        public bool IsExcluded(DocumentSegment segment)
        {
            int words = WordCounter.Count(segment.NormalizedText);
            if (words == 0) return true;
            if (words < _options.MinMatchWords) return true;
            if (_options.ExcludeQuotes && SimilarityReportBuilder.IsQuoted(segment.Text)) return true;
            if (_cutoff.HasValue &&
                SimilarityReportBuilder.IsAtOrAfterBibliography(segment.Location, _cutoff.Value))
                return true;
            return false;
        }
    }

    /// <summary>Pure Turnitin-style rollup over per-segment results. No I/O, no UI.</summary>
    public static class SimilarityReportBuilder
    {
        // A bibliography heading: the whole line, nothing but the heading, six words max.
        // Indonesian variants included — HIDE theses are frequently in Bahasa Indonesia.
        private static readonly Regex BibliographyHeading = new Regex(
            @"^(references|bibliography|bibliographies|works?\s+cited|daftar\s+pustaka|referensi|literature|cited\s+literature|bibliographie|referencias|referências)\b[\s.:]*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Builds the report. <paramref name="main"/> supplies the sentence list used to
        /// locate the bibliography heading; pass null when it is unavailable (the
        /// bibliography filter then excludes nothing, honestly).
        /// </summary>
        public static SimilarityReport Build(
            IReadOnlyList<DualarityResult> results,
            IngestedDocument? main,
            ReportOptions? options = null)
        {
            ReportOptions opts = options ?? new ReportOptions();
            ReportEvaluator evaluator = ReportEvaluator.Create(main, opts);

            int total = 0, matched = 0, excludedWords = 0, excludedSegments = 0, matchedSegments = 0;
            var perSource = new Dictionary<string, (int Words, int Count)>(StringComparer.OrdinalIgnoreCase);

            foreach (DualarityResult result in results)
            {
                int words = WordCounter.Count(result.QuerySegment.NormalizedText);
                if (words == 0) continue;

                if (evaluator.IsExcluded(result.QuerySegment))
                {
                    excludedWords += words;
                    excludedSegments++;
                    continue;
                }

                total += words;

                if (result.BestMatch == null) continue;
                if (words < opts.MinMatchWords) continue;

                matched += words;
                matchedSegments++;

                string source = result.BestMatch.SourcePath ?? string.Empty;
                if (perSource.TryGetValue(source, out var entry))
                    perSource[source] = (entry.Words + words, entry.Count + 1);
                else
                    perSource[source] = (words, 1);
            }

            var sources = new List<SourceContribution>(perSource.Count);
            foreach (var kv in perSource)
            {
                sources.Add(new SourceContribution(
                    kv.Key,
                    string.IsNullOrEmpty(kv.Key) ? "(unknown)" : Path.GetFileName(kv.Key),
                    kv.Value.Words,
                    total == 0 ? 0.0 : Math.Round(kv.Value.Words * 100.0 / total, 1),
                    kv.Value.Count));
            }
            sources.Sort(static (a, b) => b.MatchedWords.CompareTo(a.MatchedWords));

            return new SimilarityReport(
                total == 0 ? 0.0 : Math.Round(matched * 100.0 / total, 1),
                matched, total, excludedWords, excludedSegments,
                results.Count, matchedSegments, sources, opts);
        }

        private static bool IsExcluded(
            DocumentSegment segment, int words, DocumentLocation? cutoff, ReportOptions opts)
        {
            if (words < opts.MinMatchWords) return true;
            if (opts.ExcludeQuotes && IsQuoted(segment.Text)) return true;
            if (cutoff.HasValue && IsAtOrAfterBibliography(segment.Location, cutoff.Value)) return true;
            return false;
        }

        /// <summary>
        /// Fully-quoted sentences ("...") are quoted material. Normalization already folds
        /// smart quotes to ASCII, so two checks cover the styles Word produces.
        /// </summary>
        internal static bool IsQuoted(string text)
        {
            string t = (text ?? string.Empty).Trim();
            if (t.Length < 2) return false;
            char first = t[0], last = t[t.Length - 1];
            return (first == '"' && last == '"') || (first == '\'' && last == '\'');
        }

        /// <summary>
        /// The last heading-like bibliography line in the main document. Last, not first:
        /// references conventionally close the document, and a mid-text "see references"
        /// must not nuke everything after it.
        /// </summary>
        internal static DocumentLocation? FindBibliographyCutoff(IngestedDocument? main)
        {
            if (main == null) return null;
            DocumentLocation? found = null;
            foreach (DocumentSegment sentence in main.Sentences)
            {
                string t = (sentence.Text ?? string.Empty).Trim();
                if (t.Length == 0 || WordCounter.Count(sentence.NormalizedText) > 6) continue;
                if (BibliographyHeading.IsMatch(t)) found = sentence.Location;
            }
            return found;
        }

        internal static bool IsAtOrAfterBibliography(DocumentLocation location, DocumentLocation cutoff)
        {
            // Paragraph-indexed documents (DOCX/TXT): direct ordinal compare.
            if (location.ParagraphIndex.HasValue && cutoff.ParagraphIndex.HasValue)
                return location.ParagraphIndex.Value >= cutoff.ParagraphIndex.Value;

            // Page-located documents (PDF): later page, or same page past the heading offset.
            if (location.PageNumber.HasValue && cutoff.PageNumber.HasValue)
            {
                if (location.PageNumber.Value != cutoff.PageNumber.Value)
                    return location.PageNumber.Value > cutoff.PageNumber.Value;
                return location.CharOffset >= cutoff.CharOffset;
            }

            // Mixed or missing locations: cannot place it — include rather than silently drop.
            return false;
        }
    }

    /// <summary>Word counting shared by the analyzer and the report so they agree.</summary>
    internal static class WordCounter
    {
        internal static int Count(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int count = 0;
            bool inWord = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c)) { inWord = false; }
                else if (!inWord) { inWord = true; count++; }
            }
            return count;
        }
    }
}
