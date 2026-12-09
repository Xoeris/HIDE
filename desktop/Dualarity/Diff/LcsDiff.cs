using System;
using System.Collections.Generic;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Diff
{
    public enum DiffKind
    {
        /// <summary>Present in both sides.</summary>
        Equal,
        /// <summary>Present only on the left (the main document).</summary>
        Removed,
        /// <summary>Present only on the right (the reference document).</summary>
        Added
    }

    /// <summary>A run of consecutive words sharing one <see cref="DiffKind"/>.</summary>
    public sealed record DiffRun(DiffKind Kind, string Text);

    /// <summary>
    /// Word-level diff over the longest common subsequence, used by the panel's side-by-side
    /// detail pane to highlight exactly which words a matched pair shares.
    /// <para>
    /// Lives in the core library rather than the WPF layer specifically so it can be unit-tested
    /// without a UI. The view does nothing but map runs onto coloured inlines.
    /// </para>
    /// </summary>
    public static class LcsDiff
    {
        /// <summary>
        /// Above this word count on either side the full O(n*m) table is skipped and the two
        /// texts are reported as wholly different. Matched sentences are short by construction,
        /// so this only guards against a pathological paragraph-granularity pair locking the UI.
        /// </summary>
        public const int MaxWords = 4000;

        /// <summary>
        /// Diffs two texts at word granularity. Tokens are compared case-insensitively and
        /// without punctuation (so "Word," matches "word") while the returned runs carry the
        /// original spelling, which is what the user needs to see.
        /// </summary>
        public static IReadOnlyList<DiffRun> Compute(string? left, string? right)
        {
            List<string> leftWords = SplitWords(left);
            List<string> rightWords = SplitWords(right);

            if (leftWords.Count == 0 && rightWords.Count == 0)
                return Array.Empty<DiffRun>();

            if (leftWords.Count > MaxWords || rightWords.Count > MaxWords)
            {
                var fallback = new List<DiffRun>();
                if (leftWords.Count > 0) fallback.Add(new DiffRun(DiffKind.Removed, string.Join(" ", leftWords)));
                if (rightWords.Count > 0) fallback.Add(new DiffRun(DiffKind.Added, string.Join(" ", rightWords)));
                return fallback;
            }

            string[] leftKeys = BuildKeys(leftWords);
            string[] rightKeys = BuildKeys(rightWords);

            int n = leftWords.Count;
            int m = rightWords.Count;

            // lengths[i, j] = LCS length of left[i..] and right[j..]. Built backwards so the
            // walk forward below emits runs in reading order.
            var lengths = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    lengths[i, j] = string.Equals(leftKeys[i], rightKeys[j], StringComparison.Ordinal)
                        ? lengths[i + 1, j + 1] + 1
                        : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
                }
            }

            var runs = new List<DiffRun>();
            var pending = new List<string>();
            DiffKind? pendingKind = null;

            void Flush()
            {
                if (pendingKind.HasValue && pending.Count > 0)
                    runs.Add(new DiffRun(pendingKind.Value, string.Join(" ", pending)));
                pending.Clear();
                pendingKind = null;
            }

            void Emit(DiffKind kind, string word)
            {
                if (pendingKind != kind) Flush();
                pendingKind = kind;
                pending.Add(word);
            }

            int x = 0, y = 0;
            while (x < n && y < m)
            {
                if (string.Equals(leftKeys[x], rightKeys[y], StringComparison.Ordinal))
                {
                    Emit(DiffKind.Equal, leftWords[x]);
                    x++;
                    y++;
                }
                else if (lengths[x + 1, y] >= lengths[x, y + 1])
                {
                    Emit(DiffKind.Removed, leftWords[x]);
                    x++;
                }
                else
                {
                    Emit(DiffKind.Added, rightWords[y]);
                    y++;
                }
            }

            while (x < n) { Emit(DiffKind.Removed, leftWords[x]); x++; }
            while (y < m) { Emit(DiffKind.Added, rightWords[y]); y++; }

            Flush();
            return runs;
        }

        /// <summary>
        /// Fraction of words the two texts share, by LCS length. A convenience readout for the
        /// detail pane header; the ranked score always comes from the strategies.
        /// </summary>
        public static double SharedWordRatio(string? left, string? right)
        {
            int equal = 0, total = 0;
            foreach (DiffRun run in Compute(left, right))
            {
                int words = CountWords(run.Text);
                total += words;
                if (run.Kind == DiffKind.Equal) equal += words;
            }
            return total == 0 ? 0.0 : (double)equal / total;
        }

        private static List<string> SplitWords(string? text)
        {
            var words = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return words;

            foreach (string piece in text!.Split(
                         new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                words.Add(piece);
            }
            return words;
        }

        /// <summary>
        /// Comparison keys: lowercased and stripped of punctuation, so alignment is not broken by
        /// a comma. A word that reduces to nothing keeps its original form as the key so it can
        /// still align with an identical symbol on the other side.
        /// </summary>
        private static string[] BuildKeys(List<string> words)
        {
            var keys = new string[words.Count];
            for (int i = 0; i < words.Count; i++)
            {
                string key = TextNormalizer.NormalizeForComparison(words[i]);
                keys[i] = key.Length > 0 ? key : words[i];
            }
            return keys;
        }

        private static int CountWords(string text)
            => text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
