using System;
using System.Collections.Generic;

namespace HIDE.Dualarity.Text
{
    /// <summary>
    /// Word tokenizer shared by every strategy, so TF-IDF and shingling always agree on what
    /// a word is. Splitting this out matters: if the two strategies tokenized differently,
    /// their scores would not be comparable and the combined score would be meaningless.
    /// </summary>
    public static class Tokenizer
    {
        /// <summary>
        /// Very common words carry no evidential weight for plagiarism detection and would
        /// otherwise dominate the TF-IDF vectors. Kept deliberately short - an aggressive
        /// stoplist hurts shingle matching, which relies on exact word runs.
        /// </summary>
        private static readonly HashSet<string> Stopwords = new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "an", "the", "and", "or", "but", "if", "of", "to", "in", "on", "at", "by",
            "for", "with", "as", "is", "are", "was", "were", "be", "been", "being", "that",
            "this", "these", "those", "it", "its", "from", "not", "no", "nor", "so", "than",
            "then", "there", "their", "they", "we", "our", "you", "your", "he", "she", "his",
            "her", "has", "have", "had", "do", "does", "did", "can", "could", "will", "would",
            "shall", "should", "may", "might", "must", "into", "about", "which", "who", "whom"
        };

        /// <summary>
        /// Splits on any non-alphanumeric character and lowercases. Punctuation, quotes and
        /// hyphens all become boundaries, which is what makes a smart-quoted passage tokenize
        /// identically to a straight-quoted one.
        /// </summary>
        public static List<string> Tokenize(string? text)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(text)) return tokens;

            string s = text!;
            int start = -1;

            for (int i = 0; i <= s.Length; i++)
            {
                bool isWord = i < s.Length && char.IsLetterOrDigit(s[i]);

                if (isWord)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    tokens.Add(s.Substring(start, i - start).ToLowerInvariant());
                    start = -1;
                }
            }

            return tokens;
        }

        /// <summary>Tokenizes and drops stopwords. Used for TF-IDF, not for shingling.</summary>
        public static List<string> TokenizeContent(string? text)
        {
            var all = Tokenize(text);
            var kept = new List<string>(all.Count);
            foreach (string t in all)
                if (!Stopwords.Contains(t)) kept.Add(t);
            return kept;
        }

        public static bool IsStopword(string token) => Stopwords.Contains(token);

        /// <summary>
        /// FNV-1a over the k tokens starting at <paramref name="offset"/>, joined by a single
        /// space. Hashing the shingle rather than storing the string keeps the index to 8 bytes
        /// per entry, which is what makes a multi-million-shingle corpus fit in memory.
        /// </summary>
        public static ulong HashShingle(IReadOnlyList<string> tokens, int offset, int k)
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;

            ulong hash = offsetBasis;
            for (int i = 0; i < k; i++)
            {
                string token = tokens[offset + i];
                for (int c = 0; c < token.Length; c++)
                {
                    hash ^= token[c];
                    hash *= prime;
                }
                // Separator, so ["ab","c"] and ["a","bc"] hash differently.
                hash ^= 0x20;
                hash *= prime;
            }
            return hash;
        }

        /// <summary>
        /// Distinct k-shingle hashes for a token list. Returns an empty set when the text is
        /// shorter than k - such a segment cannot participate in shingle matching at all,
        /// which is why short sentences fall through to the TF-IDF strategy.
        /// </summary>
        public static HashSet<ulong> ShingleHashes(IReadOnlyList<string> tokens, int k)
        {
            var set = new HashSet<ulong>();
            if (tokens.Count < k) return set;

            for (int i = 0; i + k <= tokens.Count; i++)
                set.Add(HashShingle(tokens, i, k));

            return set;
        }
    }
}
