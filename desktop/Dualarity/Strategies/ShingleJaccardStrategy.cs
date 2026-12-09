using System;
using System.Collections.Generic;
using HIDE.Dualarity.Index;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Strategies
{
    /// <summary>
    /// Near-verbatim detection via k-word shingling with Jaccard dualarity, refined by a
    /// normalized Levenshtein distance on the top candidates.
    /// <para>
    /// This is the strategy that behaves like a real plagiarism detector on partial matches.
    /// Whole-sentence comparison misses a copied clause embedded in an otherwise original
    /// sentence; shingling finds it, because a run of k consecutive words is either shared or it
    /// is not. k=5 is the default because it is long enough that an accidental collision between
    /// unrelated texts is rare, and short enough to survive a word being changed nearby.
    /// </para>
    /// <para>
    /// Jaccard alone under-scores the case where only one or two words were changed across a
    /// short sentence, because every shingle overlapping the changed word is destroyed. The
    /// Levenshtein refinement catches precisely that, and the final score is the max of the two
    /// so neither method's blind spot dominates.
    /// </para>
    /// </summary>
    public sealed class ShingleJaccardStrategy : IDualarityStrategy
    {
        private readonly int _k;
        private readonly InvertedIndex _index = new InvertedIndex();
        private readonly List<int> _indexToCorpusId = new List<int>();

        private DualarityCorpus? _corpus;

        /// <param name="k">Shingle width in words. The brief's useful range is 5-8; values outside 3-12 are rejected.</param>
        public ShingleJaccardStrategy(int k = 5)
        {
            if (k < 3 || k > 12)
                throw new ArgumentOutOfRangeException(nameof(k), k, "Shingle width must be between 3 and 12 words.");
            _k = k;
        }

        public string Name => "Shingle Jaccard (k=" + _k.ToString() + ")";

        /// <summary>Matches scoring below this are not reported.</summary>
        public double MinScore { get; set; } = 0.30;

        /// <summary>
        /// How many Jaccard candidates get the (more expensive) Levenshtein refinement.
        /// Refining everything would defeat the point of the index.
        /// </summary>
        public int RefineTopCandidates { get; set; } = 25;

        /// <summary>Candidates whose Jaccard is at least this are refined even beyond the top-N cut.</summary>
        public double AlwaysRefineAbove { get; set; } = 0.20;

        public int ShingleWidth => _k;

        public void Build(DualarityCorpus corpus)
        {
            _corpus = corpus ?? throw new ArgumentNullException(nameof(corpus));
            _indexToCorpusId.Clear();

            foreach (DocumentSegment segment in corpus.Segments)
            {
                List<string> tokens = Tokenizer.Tokenize(segment.NormalizedText);
                HashSet<ulong> shingles = Tokenizer.ShingleHashes(tokens, _k);

                // A segment shorter than k words cannot be shingled. It is still added, with an
                // empty feature set, so index ids stay aligned with corpus ids - silently
                // skipping it here would misalign every subsequent lookup.
                int indexId = _index.Add(shingles);
                _indexToCorpusId.Add(segment.CorpusId);

                if (indexId != _indexToCorpusId.Count - 1)
                    throw new InvalidOperationException("Index id drifted from corpus ordering.");
            }

            _index.Seal();
        }

        public IReadOnlyList<DualarityMatch> Match(DocumentSegment query, int topN)
        {
            if (_corpus == null) throw new InvalidOperationException("Build must be called before Match.");
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (topN <= 0) return Array.Empty<DualarityMatch>();

            List<string> queryTokens = Tokenizer.Tokenize(query.NormalizedText);
            HashSet<ulong> queryShingles = Tokenizer.ShingleHashes(queryTokens, _k);
            if (queryShingles.Count == 0) return Array.Empty<DualarityMatch>();

            Dictionary<int, double> jaccard = _index.GetJaccardScores(queryShingles);
            if (jaccard.Count == 0) return Array.Empty<DualarityMatch>();

            // Rank by Jaccard first so the Levenshtein pass only touches plausible candidates.
            var ranked = new List<KeyValuePair<int, double>>(jaccard);
            ranked.Sort(static (a, b) => b.Value.CompareTo(a.Value));

            var matches = new List<DualarityMatch>();
            int refineBudget = RefineTopCandidates;

            for (int i = 0; i < ranked.Count; i++)
            {
                int indexId = ranked[i].Key;
                double score = ranked[i].Value;

                bool shouldRefine = refineBudget > 0 || score >= AlwaysRefineAbove;
                if (shouldRefine)
                {
                    if (refineBudget > 0) refineBudget--;

                    DocumentSegment candidate = _corpus[_indexToCorpusId[indexId]];
                    List<string> candidateTokens = Tokenizer.Tokenize(candidate.NormalizedText);
                    double levenshtein = WordLevenshteinDualarity(queryTokens, candidateTokens);
                    if (levenshtein > score) score = levenshtein;
                }
                else if (score < MinScore)
                {
                    // Ranked descending, so once an unrefined candidate falls below the
                    // threshold nothing after it can clear it either.
                    break;
                }

                if (score < MinScore) continue;

                DocumentSegment reference = _corpus[_indexToCorpusId[indexId]];
                matches.Add(new DualarityMatch(
                    reference, reference.SourcePath, reference.Location, score, Name));
            }

            matches.Sort(static (a, b) => b.Score.CompareTo(a.Score));
            if (matches.Count > topN) matches.RemoveRange(topN, matches.Count - topN);
            return matches;
        }

        /// <summary>
        /// Word-level Levenshtein dualarity, normalized to 0-1 as
        /// <c>1 - distance / max(len)</c>.
        /// <para>
        /// Two rolling rows rather than a full matrix, so memory is O(min(n,m)) instead of
        /// O(n*m). Comparing whole words rather than characters is deliberate: it means a
        /// substituted synonym costs exactly 1, the same as an inserted word, which matches how
        /// a human would judge "a few words changed".
        /// </para>
        /// </summary>
        public static double WordLevenshteinDualarity(IReadOnlyList<string> a, IReadOnlyList<string> b)
        {
            if (a.Count == 0 && b.Count == 0) return 1.0;
            if (a.Count == 0 || b.Count == 0) return 0.0;

            // Keep the inner loop over the shorter list.
            if (b.Count < a.Count) (a, b) = (b, a);

            int n = a.Count;
            int m = b.Count;

            var previous = new int[n + 1];
            var current = new int[n + 1];

            for (int i = 0; i <= n; i++) previous[i] = i;

            for (int j = 1; j <= m; j++)
            {
                current[0] = j;
                int rowMinimum = current[0];

                for (int i = 1; i <= n; i++)
                {
                    int substitutionCost = string.Equals(a[i - 1], b[j - 1], StringComparison.Ordinal) ? 0 : 1;

                    int deletion = previous[i] + 1;
                    int insertion = current[i - 1] + 1;
                    int substitution = previous[i - 1] + substitutionCost;

                    int best = deletion < insertion ? deletion : insertion;
                    if (substitution < best) best = substitution;

                    current[i] = best;
                    if (best < rowMinimum) rowMinimum = best;
                }

                // Early exit: no later row can bring the distance below the best value on this
                // row, so once even the optimistic case is at least the maximum possible
                // distance, the normalized dualarity is already zero.
                if (rowMinimum >= m) return 0.0;

                Array.Copy(current, previous, n + 1);
            }

            // The loop copies current into previous at the end of every iteration, so after a
            // full run previous holds the final row.
            int distance = previous[n];
            double dualarity = 1.0 - (double)distance / m;
            return dualarity < 0.0 ? 0.0 : dualarity;
        }

        /// <summary>
        /// Jaccard between two arbitrary strings at this strategy's k. Exposed for tests and for
        /// the brute-force baseline that proves the index returns the same answers.
        /// </summary>
        public double JaccardBetween(string a, string b)
        {
            HashSet<ulong> sa = Tokenizer.ShingleHashes(Tokenizer.Tokenize(a), _k);
            HashSet<ulong> sb = Tokenizer.ShingleHashes(Tokenizer.Tokenize(b), _k);
            if (sa.Count == 0 || sb.Count == 0) return 0.0;

            int intersection = 0;
            HashSet<ulong> smaller = sa.Count <= sb.Count ? sa : sb;
            HashSet<ulong> larger = ReferenceEquals(smaller, sa) ? sb : sa;

            foreach (ulong shingle in smaller)
                if (larger.Contains(shingle)) intersection++;

            int union = sa.Count + sb.Count - intersection;
            return union == 0 ? 0.0 : (double)intersection / union;
        }
    }
}
