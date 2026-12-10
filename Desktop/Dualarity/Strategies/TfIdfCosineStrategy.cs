using System;
using System.Collections.Generic;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Text;

namespace HIDE.Dualarity.Strategies
{
    /// <summary>
    /// TF-IDF vectorization with cosine dualarity, at whatever granularity the corpus was
    /// built with (sentence or paragraph).
    /// <para>
    /// Vectors are sparse (<c>Dictionary&lt;int,float&gt;</c> over term ids) and L2-normalized at
    /// build time, so cosine dualarity reduces to a plain dot product. Candidates come from a
    /// term-to-segment inverted index, so a query only scores segments that share at least one
    /// content term with it rather than the whole corpus.
    /// </para>
    /// <para>
    /// This strategy is the one that catches paraphrase and reordering - the bag-of-words model
    /// ignores word order entirely, which is exactly why it is paired with the shingle strategy
    /// that does nothing but word order.
    /// </para>
    /// </summary>
    public sealed class TfIdfCosineStrategy : IDualarityStrategy
    {
        private readonly Dictionary<string, int> _termIds = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<int> _documentFrequency = new List<int>();
        private readonly List<Dictionary<int, float>> _vectors = new List<Dictionary<int, float>>();
        private readonly Dictionary<int, List<int>> _termPostings = new Dictionary<int, List<int>>();

        private DualarityCorpus? _corpus;
        private float[] _idf = Array.Empty<float>();

        public string Name => "TF-IDF cosine";

        /// <summary>Matches scoring below this are not reported at all.</summary>
        public double MinScore { get; set; } = 0.30;

        /// <summary>
        /// Terms appearing in more than this fraction of segments are skipped at query time,
        /// for the same reason the shingle index prunes hot postings: they generate candidates
        /// without discriminating between them.
        /// </summary>
        public double MaxDocumentFrequencyRatio { get; set; } = 0.40;

        public void Build(DualarityCorpus corpus)
        {
            _corpus = corpus ?? throw new ArgumentNullException(nameof(corpus));

            _termIds.Clear();
            _documentFrequency.Clear();
            _vectors.Clear();
            _termPostings.Clear();

            // Pass 1: assign term ids and count document frequency.
            var rawCounts = new List<Dictionary<int, int>>(corpus.Count);

            foreach (DocumentSegment segment in corpus.Segments)
            {
                List<string> tokens = Tokenizer.TokenizeContent(segment.NormalizedText);
                var counts = new Dictionary<int, int>(tokens.Count);

                foreach (string token in tokens)
                {
                    if (!_termIds.TryGetValue(token, out int termId))
                    {
                        termId = _termIds.Count;
                        _termIds[token] = termId;
                        _documentFrequency.Add(0);
                    }

                    counts.TryGetValue(termId, out int c);
                    counts[termId] = c + 1;
                }

                foreach (int termId in counts.Keys)
                    _documentFrequency[termId]++;

                rawCounts.Add(counts);
            }

            // Smoothed idf. The +1 in the numerator and denominator keeps a term that appears in
            // every segment at a small positive weight rather than exactly zero, which avoids
            // dropping terms entirely from very small corpora.
            int n = Math.Max(1, corpus.Count);
            _idf = new float[_termIds.Count];
            for (int termId = 0; termId < _idf.Length; termId++)
                _idf[termId] = (float)(Math.Log((1.0 + n) / (1.0 + _documentFrequency[termId])) + 1.0);

            // Pass 2: build L2-normalized sparse vectors and the term postings.
            for (int segmentId = 0; segmentId < rawCounts.Count; segmentId++)
            {
                Dictionary<int, int> counts = rawCounts[segmentId];
                var vector = new Dictionary<int, float>(counts.Count);

                double sumOfSquares = 0.0;
                foreach (KeyValuePair<int, int> pair in counts)
                {
                    // Sublinear tf: a term repeated ten times is not ten times as significant.
                    float tf = 1f + (float)Math.Log(pair.Value);
                    float weight = tf * _idf[pair.Key];
                    vector[pair.Key] = weight;
                    sumOfSquares += weight * weight;
                }

                if (sumOfSquares > 0.0)
                {
                    float inverseNorm = (float)(1.0 / Math.Sqrt(sumOfSquares));
                    foreach (int termId in new List<int>(vector.Keys))
                        vector[termId] *= inverseNorm;
                }

                _vectors.Add(vector);

                foreach (int termId in vector.Keys)
                {
                    if (!_termPostings.TryGetValue(termId, out List<int>? postings))
                    {
                        postings = new List<int>(1);
                        _termPostings[termId] = postings;
                    }
                    postings.Add(segmentId);
                }
            }
        }

        public IReadOnlyList<DualarityMatch> Match(DocumentSegment query, int topN)
        {
            if (_corpus == null) throw new InvalidOperationException("Build must be called before Match.");
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (topN <= 0) return Array.Empty<DualarityMatch>();

            Dictionary<int, float>? queryVector = Vectorize(query.NormalizedText);
            if (queryVector == null || queryVector.Count == 0) return Array.Empty<DualarityMatch>();

            int fanoutLimit = (int)Math.Max(1, _corpus.Count * MaxDocumentFrequencyRatio);

            // Accumulate the dot product only over candidates that share a term. Iterating the
            // query's terms (few) rather than the corpus (many) is what makes this sublinear.
            var scores = new Dictionary<int, double>();

            foreach (KeyValuePair<int, float> queryTerm in queryVector)
            {
                if (!_termPostings.TryGetValue(queryTerm.Key, out List<int>? postings)) continue;
                if (postings.Count > fanoutLimit && _corpus.Count >= 200) continue;

                for (int i = 0; i < postings.Count; i++)
                {
                    int segmentId = postings[i];
                    float referenceWeight = _vectors[segmentId][queryTerm.Key];
                    scores.TryGetValue(segmentId, out double accumulated);
                    scores[segmentId] = accumulated + queryTerm.Value * referenceWeight;
                }
            }

            var matches = new List<DualarityMatch>();
            foreach (KeyValuePair<int, double> pair in scores)
            {
                // Both vectors are unit length, so the dot product *is* the cosine. Clamp for
                // floating-point drift above 1.0.
                double cosine = Math.Min(1.0, pair.Value);
                if (cosine < MinScore) continue;

                DocumentSegment reference = _corpus[pair.Key];
                matches.Add(new DualarityMatch(
                    reference, reference.SourcePath, reference.Location, cosine, Name));
            }

            matches.Sort(static (a, b) => b.Score.CompareTo(a.Score));
            if (matches.Count > topN) matches.RemoveRange(topN, matches.Count - topN);
            return matches;
        }

        /// <summary>
        /// Projects text into the built vocabulary. Terms unseen at build time are dropped -
        /// they cannot contribute to a cosine against any reference segment anyway.
        /// </summary>
        private Dictionary<int, float>? Vectorize(string text)
        {
            List<string> tokens = Tokenizer.TokenizeContent(text);
            if (tokens.Count == 0) return null;

            var counts = new Dictionary<int, int>(tokens.Count);
            foreach (string token in tokens)
            {
                if (!_termIds.TryGetValue(token, out int termId)) continue;
                counts.TryGetValue(termId, out int c);
                counts[termId] = c + 1;
            }

            if (counts.Count == 0) return null;

            var vector = new Dictionary<int, float>(counts.Count);
            double sumOfSquares = 0.0;

            foreach (KeyValuePair<int, int> pair in counts)
            {
                float tf = 1f + (float)Math.Log(pair.Value);
                float weight = tf * _idf[pair.Key];
                vector[pair.Key] = weight;
                sumOfSquares += weight * weight;
            }

            if (sumOfSquares <= 0.0) return null;

            float inverseNorm = (float)(1.0 / Math.Sqrt(sumOfSquares));
            foreach (int termId in new List<int>(vector.Keys))
                vector[termId] *= inverseNorm;

            return vector;
        }

        /// <summary>
        /// Direct cosine between two arbitrary strings using the built vocabulary and idf.
        /// Exposed for tests and for the detail pane, which needs a score for one specific pair
        /// rather than a ranked list.
        /// </summary>
        public double CosineBetween(string a, string b)
        {
            Dictionary<int, float>? va = Vectorize(a);
            Dictionary<int, float>? vb = Vectorize(b);
            if (va == null || vb == null) return 0.0;

            // Iterate the smaller vector; the dot product is symmetric.
            if (vb.Count < va.Count) (va, vb) = (vb, va);

            double dot = 0.0;
            foreach (KeyValuePair<int, float> pair in va)
                if (vb.TryGetValue(pair.Key, out float other)) dot += pair.Value * other;

            return Math.Min(1.0, dot);
        }
    }
}
