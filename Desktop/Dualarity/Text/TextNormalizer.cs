using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HIDE.Dualarity.Text
{
    /// <summary>
    /// Cleans extracted text before segmentation. PDF extraction in particular produces
    /// ligatures, hard-wrapped lines and hyphen-split words that would otherwise make two
    /// identical passages score as different.
    /// </summary>
    public static class TextNormalizer
    {
        // A word split across a line break: "evalu-\nation" -> "evaluation".
        // Restricted to lowercase-hyphen-newline-lowercase on purpose: an uppercase
        // continuation is far more likely a proper noun or a range ("Smith-\nJones",
        // "2010-\n2015") where the hyphen is real and must survive.
        private static readonly Regex SoftHyphenBreak =
            new Regex(@"(\p{Ll})[\u2010\u2011-]\r?\n[ \t]*(\p{Ll})", RegexOptions.Compiled);

        // Any remaining line break that is not a paragraph break becomes a single space.
        private static readonly Regex SingleNewline =
            new Regex(@"(?<!\n)\r?\n(?!\r?\n)", RegexOptions.Compiled);

        private static readonly Regex ParagraphBreak =
            new Regex(@"(\r?\n[ \t]*){2,}", RegexOptions.Compiled);

        // A line break before a list marker ("1.", "2)", "- ", bullet glyphs) is structural, not
        // a wrapped line. Folding it into a space would run the items together and, worse, hide
        // the line start that the segmenter's list-numbering rule needs in order to recognise
        // "2." as a marker rather than as the end of a sentence.
        private static readonly Regex ListItemStart =
            new Regex(@"\n(?=[ \t]*(?:\d{1,3}[.)]\s|[a-zA-Z][.)]\s|[-*•·●▪]\s))",
                RegexOptions.Compiled);

        private static readonly Regex HorizontalWhitespace =
            new Regex(@"[ \t\u00A0\u2000-\u200A\u202F\u205F\u3000]+", RegexOptions.Compiled);

        /// <summary>
        /// Full normalization used before segmentation. Paragraph breaks are preserved as a
        /// single "\n\n" because the segmenter treats them as unconditional sentence boundaries.
        /// </summary>
        public static string Normalize(string? input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            string s = input!.Replace("\r\n", "\n").Replace('\r', '\n');

            // Strip zero-width and BOM characters that PDF extraction likes to emit.
            s = s.Replace("\uFEFF", string.Empty)
                 .Replace("\u200B", string.Empty)
                 .Replace("\u200C", string.Empty)
                 .Replace("\u200D", string.Empty)
                 .Replace("\u00AD", string.Empty); // soft hyphen

            // FormKC folds ligatures (fi -> fi), full-width forms and compatibility
            // variants into their canonical spellings.
            s = s.Normalize(NormalizationForm.FormKC);

            s = UnifyPunctuation(s);
            s = SoftHyphenBreak.Replace(s, "$1$2");

            // Collapse paragraph breaks to a canonical marker, fold remaining single
            // newlines into spaces, then restore the markers.
            s = ParagraphBreak.Replace(s, "\u0001");
            s = ListItemStart.Replace(s, "\u0001");
            s = SingleNewline.Replace(s, " ");
            s = s.Replace("\u0001", "\n\n");

            s = HorizontalWhitespace.Replace(s, " ");

            var sb = new StringBuilder(s.Length);
            foreach (string line in s.Split('\n'))
                sb.Append(line.Trim()).Append('\n');

            return sb.ToString().Trim('\n');
        }

        /// <summary>
        /// Maps typographic punctuation onto ASCII so that a smart-quoted copy of a passage
        /// and a straight-quoted one produce identical tokens.
        /// </summary>
        public static string UnifyPunctuation(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\u2018': case '\u2019': case '\u201A': case '\u201B':
                    case '\u2032': case '\u00B4': case '`':
                        sb.Append('\''); break;
                    case '\u201C': case '\u201D': case '\u201E': case '\u201F':
                    case '\u2033': case '\u00AB': case '\u00BB':
                        sb.Append('"'); break;
                    case '\u2013': case '\u2014': case '\u2015':
                    case '\u2010': case '\u2011': case '\u2212':
                        sb.Append('-'); break;
                    case '\u2026':
                        sb.Append("..."); break;
                    default:
                        sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Aggressive form used for scoring only: lowercased, punctuation stripped, whitespace
        /// collapsed. Never shown to the user — the diff pane uses the verbatim text.
        /// </summary>
        public static string NormalizeForComparison(string? input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            string s = input!.Normalize(NormalizationForm.FormKC);
            var sb = new StringBuilder(s.Length);
            bool lastWasSpace = true;

            foreach (char c in s)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                    lastWasSpace = false;
                }
                else if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }

            return sb.ToString().Trim();
        }
    }
}
