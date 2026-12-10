using System;
using System.Collections.Generic;

namespace HIDE.Dualarity.Index
{
    /// <summary>
    /// Inverted index from a 64-bit feature key (a shingle hash, or a term id) to the corpus
    /// segments containing it.
    /// <para>
    /// This is what keeps the engine off the O(n^2) all-pairs path. A query probes the
    /// dictionary once per query feature and accumulates per-candidate overlap counts, so the
    /// cost is O(m + postings touched) where m is the number of query features - independent of
    /// corpus size except through how long the individual postings lists are. For the target
    /// scale (20-50 documents of 50-150 pages, roughly 1-2M shingles) this is a few
    /// milliseconds per query against tens of millions of naive comparisons.
    /// </para>
    /// </summary>
    public sealed class InvertedIndex
    {
        private readonly Dictionary<ulong, List<int>> _postings;
        private readonly List<int> _featureCounts;
        private bool _sealed;

        /// <summary>
        /// Postings lists longer than this fraction of the corpus are ignored at query time.
        /// A shingle appearing in more than a few percent of all segments is boilerplate -
        /// a running header, a citation stub, a stock phrase - and carries no evidence of
        /// copying. Skipping them is the same reasoning as stopword pruning, and it is what
        /// bounds worst-case query latency: without it a single ubiquitous shingle would drag
        /// the whole corpus into the candidate set and reintroduce the O(n) scan.
        /// </summary>
        public double MaxPostingsFanout { get; set; } = 0.05;

        /// <summary>Fanout pruning is disabled below this corpus size, where every posting is still informative.</summary>
        public int MinSegmentsForFanoutPruning { get; set; } = 200;

        public InvertedIndex()
        {
            _postings = new Dictionary<ulong, List<int>>();
            _featureCounts = new List<int>();
        }

        /// <summary>Number of segments added.</summary>
        public int SegmentCount => _featureCounts.Count;

        /// <summary>Number of distinct features indexed.</summary>
        public int FeatureCount => _postings.Count;

        /// <summary>How many features segment <paramref name="segmentId"/> contributed. The |B| of a Jaccard denominator.</summary>
        public int FeatureCountFor(int segmentId) => _featureCounts[segmentId];

        /// <summary>
        /// Adds one segment's feature set and returns its assigned id. Ids are sequential from
        /// zero, which lets callers index parallel arrays of segment metadata.
        /// </summary>
        public int Add(IReadOnlyCollection<ulong> features)
        {
            if (_sealed) throw new InvalidOperationException("Index is sealed; cannot add more segments.");

            int id = _featureCounts.Count;
            _featureCounts.Add(features.Count);

            foreach (ulong feature in features)
            {
                if (!_postings.TryGetValue(feature, out List<int>? list))
                {
                    list = new List<int>(1);
                    _postings[feature] = list;
                }
                list.Add(id);
            }

            return id;
        }

        /// <summary>Trims postings capacity once building is finished. Optional, but meaningful at corpus scale.</summary>
        public void Seal()
        {
            if (_sealed) return;
            foreach (List<int> list in _postings.Values) list.TrimExcess();
            _sealed = true;
        }

        /// <summary>
        /// For each candidate segment sharing at least one feature with <paramref name="queryFeatures"/>,
        /// how many features it shares. This is the |A intersect B| of every candidate in one pass.
        /// </summary>
        public Dictionary<int, int> GetOverlapCounts(IReadOnlyCollection<ulong> queryFeatures)
        {
            var overlaps = new Dictionary<int, int>();
            if (queryFeatures.Count == 0) return overlaps;

            int fanoutLimit = SegmentCount >= MinSegmentsForFanoutPruning
                ? (int)Math.Max(1, SegmentCount * MaxPostingsFanout)
                : int.MaxValue;

            foreach (ulong feature in queryFeatures)
            {
                if (!_postings.TryGetValue(feature, out List<int>? postings)) continue;
                if (postings.Count > fanoutLimit) continue;

                for (int i = 0; i < postings.Count; i++)
                {
                    int segmentId = postings[i];
                    overlaps.TryGetValue(segmentId, out int count);
                    overlaps[segmentId] = count + 1;
                }
            }

            return overlaps;
        }

        /// <summary>
        /// Jaccard dualarity against every candidate: |A n B| / (|A| + |B| - |A n B|).
        /// Both set sizes are already known, so no set is ever materialized.
        /// </summary>
        public Dictionary<int, double> GetJaccardScores(IReadOnlyCollection<ulong> queryFeatures)
        {
            var scores = new Dictionary<int, double>();
            int queryCount = queryFeatures.Count;
            if (queryCount == 0) return scores;

            foreach (KeyValuePair<int, int> pair in GetOverlapCounts(queryFeatures))
            {
                int intersection = pair.Value;
                int union = queryCount + _featureCounts[pair.Key] - intersection;
                if (union > 0) scores[pair.Key] = (double)intersection / union;
            }

            return scores;
        }

        /// <summary>
        /// Document frequency of a feature: how many segments contain it. Used by the TF-IDF
        /// strategy for its idf term, so both strategies share one index structure.
        /// </summary>
        public int DocumentFrequency(ulong feature)
            => _postings.TryGetValue(feature, out List<int>? list) ? list.Count : 0;

        /// <summary>Raw postings for a feature, or an empty list. Exposed for the brute-force baseline test.</summary>
        public IReadOnlyList<int> Postings(ulong feature)
            => _postings.TryGetValue(feature, out List<int>? list) ? list : Array.Empty<int>();
    }
}
