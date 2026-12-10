using System;
using System.Collections.Generic;
using System.Linq;

namespace HIDE.Dualarity.Text
{
    /// <summary>A slice of the source string, with its offset preserved for location metadata.</summary>
    public readonly record struct TextSpan(int Start, int Length, string Text)
    {
        public int End => Start + Length;
    }

    public sealed class SentenceSegmenterOptions
    {
        /// <summary>Domain abbreviations that must never be treated as a sentence end.</summary>
        public IReadOnlyCollection<string> ExtraAbbreviations { get; init; } = Array.Empty<string>();

        /// <summary>Spans shorter than this (in characters) are merged into the previous sentence.</summary>
        public int MinSentenceLength { get; init; } = 2;

        public static SentenceSegmenterOptions Default { get; } = new SentenceSegmenterOptions();
    }

    /// <summary>
    /// Rule-based sentence boundary detector.
    /// <para>
    /// A single forward scan finds candidate terminators (. ! ?) and then applies a battery of
    /// veto rules. A rule scanner is used rather than an NLP model because the failure modes
    /// here are enumerable and each one is directly unit-testable; accuracy on academic prose
    /// with citations matters more than general-purpose coverage.
    /// </para>
    /// <para>The vetoes, in the order they are cheapest to evaluate:</para>
    /// <list type="number">
    ///   <item>Inside brackets - a period at () or [] depth greater than 0 is part of a citation.</item>
    ///   <item>Decimals and versions - a digit on both sides (3.14, 2.0.1).</item>
    ///   <item>URLs, emails and filenames - letter-dot-letter with no whitespace.</item>
    ///   <item>List numbering - digits followed by a dot at the start of a line.</item>
    ///   <item>Single-letter initials - J. R. R. Tolkien.</item>
    ///   <item>Abbreviations - a gazetteer, split by whether the term can legitimately end a sentence.</item>
    ///   <item>Next-character class - a real sentence starts with an uppercase letter, digit,
    ///         quote or opening bracket.</item>
    /// </list>
    /// </summary>
    public sealed class SentenceSegmenter
    {
        /// <summary>
        /// Abbreviations that essentially never end a sentence. A period directly after one of
        /// these is always part of the same sentence.
        /// </summary>
        private static readonly HashSet<string> NeverEndsSentence = new HashSet<string>(StringComparer.Ordinal)
        {
            "Dr", "Mr", "Mrs", "Ms", "Prof", "Rev", "Hon", "Sgt", "Capt", "Lt", "Col", "Gen",
            "Fig", "fig", "Eq", "eq", "Tab", "tab", "Ref", "ref", "Sec", "sec", "Ch", "ch",
            "cf", "vs", "viz", "resp", "approx", "ca", "ibid", "op", "cit", "et", "al",
            "pp", "p", "vol", "Vol", "no", "No", "nos", "ed", "Ed", "eds", "trans",
            "St", "Mt", "Ave", "Blvd", "Rd", "Dept", "Univ", "Inst",
            "i.e", "e.g", "a.k.a", "w.r.t",
            "Jan", "Feb", "Mar", "Apr", "Jun", "Jul", "Aug", "Sep", "Sept", "Oct", "Nov", "Dec",
            "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"
        };

        /// <summary>
        /// Abbreviations that can legitimately end a sentence ("...distributed by Acme Inc.").
        /// These only veto when a citation follows, which is the one case where the sentence
        /// provably continues.
        /// </summary>
        private static readonly HashSet<string> MayEndSentence = new HashSet<string>(StringComparer.Ordinal)
        {
            "etc", "Inc", "Ltd", "Co", "Corp", "Jr", "Sr", "PhD", "MD", "MSc", "BSc", "LLC", "GmbH"
        };

        private readonly SentenceSegmenterOptions _options;
        private readonly HashSet<string> _neverEnds;

        /// <summary>
        /// Start offset of a letterless fragment waiting to be prepended to the next real
        /// sentence, or -1. Reset per <see cref="Segment"/> call, which is why this class is not
        /// safe to share across threads.
        /// </summary>
        private int _pendingPrefixStart = -1;

        public SentenceSegmenter() : this(SentenceSegmenterOptions.Default) { }

        public SentenceSegmenter(SentenceSegmenterOptions options)
        {
            _options = options ?? SentenceSegmenterOptions.Default;
            _neverEnds = new HashSet<string>(NeverEndsSentence, StringComparer.Ordinal);
            foreach (string extra in _options.ExtraAbbreviations)
            {
                string trimmed = extra.TrimEnd('.');
                if (trimmed.Length > 0) _neverEnds.Add(trimmed);
            }
        }

        /// <summary>Splits normalized text into sentence spans. Offsets index into <paramref name="text"/>.</summary>
        public IReadOnlyList<TextSpan> Segment(string? text)
        {
            var results = new List<TextSpan>();
            if (string.IsNullOrWhiteSpace(text)) return results;

            string s = text!;
            int segmentStart = 0;
            int roundDepth = 0;
            int squareDepth = 0;
            _pendingPrefixStart = -1;

            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];

                if (c == '(') { roundDepth++; continue; }
                if (c == ')') { if (roundDepth > 0) roundDepth--; continue; }
                if (c == '[') { squareDepth++; continue; }
                if (c == ']') { if (squareDepth > 0) squareDepth--; continue; }

                // A blank line is an unconditional boundary regardless of punctuation:
                // headings and list items frequently carry no terminator at all.
                if (c == '\n')
                {
                    bool isParagraphBreak = i + 1 < s.Length && s[i + 1] == '\n';
                    if (isParagraphBreak)
                    {
                        AddSpan(results, s, segmentStart, i);
                        while (i + 1 < s.Length && s[i + 1] == '\n') i++;
                        segmentStart = i + 1;
                        roundDepth = 0;
                        squareDepth = 0;
                    }
                    continue;
                }

                if (c != '.' && c != '!' && c != '?') continue;

                if (!IsBoundary(s, i, roundDepth, squareDepth)) continue;

                // Absorb trailing terminators ("?!", "...") and closing quotes/brackets so
                // they stay with the sentence they belong to.
                int end = i;
                while (end + 1 < s.Length && (s[end + 1] == '.' || s[end + 1] == '!' || s[end + 1] == '?'))
                    end++;
                while (end + 1 < s.Length && (s[end + 1] == '"' || s[end + 1] == '\'' ||
                                              s[end + 1] == ')' || s[end + 1] == ']'))
                    end++;

                AddSpan(results, s, segmentStart, end + 1);
                segmentStart = end + 1;
                i = end;
            }

            if (segmentStart < s.Length) AddSpan(results, s, segmentStart, s.Length);
            return results;
        }

        private void AddSpan(List<TextSpan> results, string s, int start, int endExclusive)
        {
            if (endExclusive <= start) return;

            int a = start;
            int b = endExclusive;
            while (a < b && char.IsWhiteSpace(s[a])) a++;
            while (b > a && char.IsWhiteSpace(s[b - 1])) b--;
            if (b <= a) return;

            string piece = s.Substring(a, b - a);

            // A fragment with no letters at all is not a sentence - it is a list marker ("2."),
            // a stray page number, or an orphaned bullet. Hold it as a prefix so it rejoins the
            // text it introduces, rather than emitting it as a corpus segment that would match
            // every other list marker in every other document.
            if (!HasLetter(piece))
            {
                _pendingPrefixStart = _pendingPrefixStart < 0 ? a : _pendingPrefixStart;
                return;
            }

            int spanStart = a;
            if (_pendingPrefixStart >= 0)
            {
                spanStart = _pendingPrefixStart;
                _pendingPrefixStart = -1;
                piece = s.Substring(spanStart, b - spanStart);
            }

            // Still too short to be meaningful: merge into the previous span instead of adding noise.
            if (piece.Length < _options.MinSentenceLength && results.Count > 0)
            {
                TextSpan prev = results[results.Count - 1];
                results[results.Count - 1] = new TextSpan(
                    prev.Start, b - prev.Start, s.Substring(prev.Start, b - prev.Start));
                return;
            }

            results.Add(new TextSpan(spanStart, b - spanStart, piece));
        }

        private bool IsBoundary(string s, int i, int roundDepth, int squareDepth)
        {
            char c = s[i];

            // (1) Inside a citation or parenthetical: "(Smith, 2016. p. 4)" is one sentence.
            if (roundDepth > 0 || squareDepth > 0) return false;

            // '!' and '?' are unambiguous outside brackets, subject only to the next-char test.
            if (c == '.')
            {
                char prev = i > 0 ? s[i - 1] : '\0';
                char next = i + 1 < s.Length ? s[i + 1] : '\0';

                // (2) Decimals and dotted versions.
                if (char.IsDigit(prev) && char.IsDigit(next)) return false;

                // (3) URLs, emails, filenames: letter-dot-letter with no whitespace between.
                if (char.IsLetterOrDigit(prev) && char.IsLetter(next)) return false;

                int tokenStart = i;
                while (tokenStart > 0 && !char.IsWhiteSpace(s[tokenStart - 1]) &&
                       s[tokenStart - 1] != '(' && s[tokenStart - 1] != '[' &&
                       s[tokenStart - 1] != '"' && s[tokenStart - 1] != '\'')
                    tokenStart--;

                string token = s.Substring(tokenStart, i - tokenStart);

                // (4) Ordered-list numbering at the start of a line: "1." / "2.".
                if (token.Length > 0 && token.All(char.IsDigit) && IsAtLineStart(s, tokenStart))
                    return false;

                // (5) Single-letter initials: "J. R. R. Tolkien".
                if (token.Length == 1 && char.IsUpper(token[0])) return false;

                // (6) Abbreviation gazetteer.
                string bare = token.TrimEnd('.');
                if (bare.Length > 0)
                {
                    if (_neverEnds.Contains(bare)) return false;

                    // An abbreviation that *can* end a sentence only continues it when a
                    // citation follows - "et al. (2016)", "Acme Inc. [3]".
                    if (MayEndSentence.Contains(bare))
                    {
                        char nextNonSpace = NextNonSpace(s, i + 1);
                        if (nextNonSpace == '(' || nextNonSpace == '[') return false;
                    }
                }
            }

            // (7) A genuine sentence start: uppercase, digit, quote, or opening bracket.
            //     End of input is always a boundary.
            int j = i + 1;
            while (j < s.Length && (s[j] == '.' || s[j] == '!' || s[j] == '?' || s[j] == '"' ||
                                    s[j] == '\'' || s[j] == ')' || s[j] == ']'))
                j++;

            char after = NextNonSpace(s, j);
            if (after == '\0') return true;

            return char.IsUpper(after) || char.IsDigit(after) ||
                   after == '"' || after == '\'' || after == '(' || after == '[';
        }

        private static bool HasLetter(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (char.IsLetter(s[i])) return true;
            return false;
        }

        private static bool IsAtLineStart(string s, int index)
        {
            for (int k = index - 1; k >= 0; k--)
            {
                if (s[k] == '\n') return true;
                if (!char.IsWhiteSpace(s[k])) return false;
            }
            return true;
        }

        private static char NextNonSpace(string s, int from)
        {
            for (int k = from; k < s.Length; k++)
                if (!char.IsWhiteSpace(s[k])) return s[k];
            return '\0';
        }
    }
}
