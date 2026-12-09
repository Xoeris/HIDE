using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HIDE.Dualarity.Ingestion;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Report;
using HIDE.Dualarity.Strategies;
using HIDE.Dualarity.Text;
using HIDE.Dualarity.Web;

namespace HIDE.Dualarity
{
    /// <summary>One row of the results grid: a main-document sentence and its best matches.</summary>
    public sealed record DualarityResult(
        DocumentSegment QuerySegment,
        DualarityMatch? BestMatch,
        IReadOnlyList<DualarityMatch> AllMatches)
    {
        /// <summary>0-100. Zero when nothing matched.</summary>
        public double ScorePercent => BestMatch?.Percent ?? 0.0;

        /// <summary>Reference document path of the best match, or null.</summary>
        public string? SourcePath => BestMatch?.SourcePath;

        /// <summary>Where in the reference document the best match sits. The click-through target.</summary>
        public DocumentLocation? Location => BestMatch?.Location;

        public IReadOnlyList<WebSearchResult> WebMatches { get; init; } = Array.Empty<WebSearchResult>();
    }

    public sealed record AnalysisProgress(string Stage, int Completed, int Total)
    {
        public double Fraction => Total <= 0 ? 0.0 : Math.Min(1.0, (double)Completed / Total);
    }

    public sealed class AnalysisOptions
    {
        public SegmentGranularity Granularity { get; init; } = SegmentGranularity.Sentence;

        /// <summary>Shingle width. 5-8 is the useful band; 5 is the default.</summary>
        public int ShingleWidth { get; init; } = 5;

        /// <summary>Matches below this 0-1 score are discarded.</summary>
        public double MinScore { get; init; } = 0.30;

        /// <summary>Matches retained per query segment.</summary>
        public int TopMatchesPerSegment { get; init; } = 5;

        /// <summary>Segments shorter than this many words are skipped: too short to be evidence.</summary>
        public int MinQueryWords { get; init; } = 6;

        /// <summary>How many highest-risk sentences get a web query. Never the whole document.</summary>
        public int WebQueryLimit { get; init; } = 25;

        public static AnalysisOptions Default { get; } = new AnalysisOptions();
    }

    /// <summary>
    /// Orchestrates ingest to index to score, with progress reporting and cancellation.
    /// <para>
    /// Deliberately synchronous at its core (<see cref="Analyze"/>) with a thin async wrapper:
    /// the scoring work is CPU-bound, so it belongs on a thread-pool thread rather than being
    /// dressed up as I/O. The UI calls <see cref="AnalyzeAsync"/>, which keeps the whole thing
    /// off the dispatcher.
    /// </para>
    /// </summary>
    public sealed class DualarityAnalyzer
    {
        private readonly DocumentIngestorRegistry _ingestors;
        private readonly AnalysisOptions _options;

        public DualarityAnalyzer(
            DocumentIngestorRegistry? ingestors = null,
            AnalysisOptions? options = null)
        {
            _options = options ?? AnalysisOptions.Default;
            _ingestors = ingestors ?? DocumentIngestorRegistry.CreateDefault();
        }

        /// <summary>Documents that failed to parse, with the reason. Populated by the last run.</summary>
        public IReadOnlyList<string> Warnings => _warnings;
        private readonly List<string> _warnings = new List<string>();

        /// <summary>
        /// The main document as ingested by the last run. Lets the panel rebuild the
        /// similarity report (bibliography location, exclusions) without re-ingesting.
        /// </summary>
        public IngestedDocument? MainDocument { get; private set; }

        public Task<IReadOnlyList<DualarityResult>> AnalyzeAsync(
            string mainDocumentPath,
            IReadOnlyList<string> referencePaths,
            IProgress<AnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(
                () => Analyze(mainDocumentPath, referencePaths, progress, cancellationToken),
                cancellationToken);
        }

        public IReadOnlyList<DualarityResult> Analyze(
            string mainDocumentPath,
            IReadOnlyList<string> referencePaths,
            IProgress<AnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            _warnings.Clear();

            progress?.Report(new AnalysisProgress("Reading main document", 0, 1));
            IngestedDocument main = _ingestors.Ingest(mainDocumentPath);
            MainDocument = main;
            cancellationToken.ThrowIfCancellationRequested();

            // --- Ingest references -------------------------------------------------------
            var corpus = new DualarityCorpus(_options.Granularity);
            for (int i = 0; i < referencePaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new AnalysisProgress(
                    "Reading reference documents", i, referencePaths.Count));

                try
                {
                    corpus.Add(_ingestors.Ingest(referencePaths[i]));
                }
                catch (DocumentIngestionException ex)
                {
                    // One unreadable reference must not abort the run; it is reported instead.
                    _warnings.Add(ex.Message);
                }
            }

            // No local references: return the main document's segments carrying no matches, rather
            // than returning nothing.
            //
            // This looks like it should be an early `return empty`, and it is deliberately not.
            // Web-only checking runs with no local corpus at all, and the web pass queries the
            // segments carried by these rows — returning nothing here would silently make web-only
            // mode a no-op. Nothing is reported as similar either way: every row has a null
            // BestMatch, and the panel drops rows that have neither a local match nor a web hit.
            if (corpus.Count == 0)
            {
                progress?.Report(new AnalysisProgress("No reference content", 1, 1));
                IReadOnlyList<DocumentSegment> emptyQueries = main.SegmentsFor(_options.Granularity);
                var emptyResults = new List<DualarityResult>(emptyQueries.Count);
                for (int i = 0; i < emptyQueries.Count; i++)
                {
                    emptyResults.Add(new DualarityResult(emptyQueries[i], null, Array.Empty<DualarityMatch>()));
                }
                return emptyResults;
            }

            // --- Index -------------------------------------------------------------------
            progress?.Report(new AnalysisProgress("Indexing corpus", 0, 2));

            var tfidf = new TfIdfCosineStrategy { MinScore = _options.MinScore };
            tfidf.Build(corpus);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new AnalysisProgress("Indexing corpus", 1, 2));

            var shingle = new ShingleJaccardStrategy(_options.ShingleWidth) { MinScore = _options.MinScore };
            shingle.Build(corpus);

            progress?.Report(new AnalysisProgress("Indexing corpus", 2, 2));
            cancellationToken.ThrowIfCancellationRequested();

            // --- Score -------------------------------------------------------------------
            IReadOnlyList<DocumentSegment> queries = main.SegmentsFor(_options.Granularity);
            var results = new List<DualarityResult>(queries.Count);

            for (int i = 0; i < queries.Count; i++)
            {
                // Checked every iteration, not every batch: a 50-document corpus can make a
                // single query take long enough that a coarser check would feel unresponsive.
                cancellationToken.ThrowIfCancellationRequested();

                if (i % 16 == 0)
                    progress?.Report(new AnalysisProgress("Comparing", i, queries.Count));

                DocumentSegment query = queries[i];

                if (WordCounter.Count(query.NormalizedText) < _options.MinQueryWords)
                {
                    results.Add(new DualarityResult(query, null, Array.Empty<DualarityMatch>()));
                    continue;
                }

                results.Add(Combine(query, tfidf, shingle));
            }

            progress?.Report(new AnalysisProgress("Comparing", queries.Count, queries.Count));
            return results;
        }

        /// <summary>
        /// Merges both strategies' matches, keeping the higher score per reference segment.
        /// <para>
        /// The two strategies are complementary rather than redundant: TF-IDF finds reworded
        /// passages that share vocabulary, shingling finds verbatim runs that TF-IDF would score
        /// down because the surrounding sentence differs. Taking the max means a passage only has
        /// to be caught by one of them.
        /// </para>
        /// </summary>
        private DualarityResult Combine(
            DocumentSegment query, IDualarityStrategy a, IDualarityStrategy b)
        {
            int topN = _options.TopMatchesPerSegment;

            var best = new Dictionary<int, DualarityMatch>();

            void Merge(IReadOnlyList<DualarityMatch> matches)
            {
                foreach (DualarityMatch match in matches)
                {
                    int id = match.ReferenceSegment.CorpusId;
                    if (!best.TryGetValue(id, out DualarityMatch? existing) || match.Score > existing.Score)
                        best[id] = match;
                }
            }

            Merge(a.Match(query, topN));
            Merge(b.Match(query, topN));

            if (best.Count == 0)
                return new DualarityResult(query, null, Array.Empty<DualarityMatch>());

            var ordered = new List<DualarityMatch>(best.Values);
            ordered.Sort(static (x, y) => y.Score.CompareTo(x.Score));
            if (ordered.Count > topN) ordered.RemoveRange(topN, ordered.Count - topN);

            return new DualarityResult(query, ordered[0], ordered);
        }

        /// <summary>
        /// The sentences worth spending a web query on: long ones that the local corpus did
        /// <em>not</em> explain. A sentence already matched at 90% locally tells you nothing new
        /// if it is also online, and the quota is small enough that ordering matters.
        /// </summary>
        public IReadOnlyList<DualarityResult> SelectForWebSearch(
            IReadOnlyList<DualarityResult> results, int? limit = null)
        {
            int take = limit ?? _options.WebQueryLimit;
            var candidates = new List<DualarityResult>();

            foreach (DualarityResult result in results)
            {
                int words = WordCounter.Count(result.QuerySegment.NormalizedText);
                if (words < _options.MinQueryWords) continue;
                candidates.Add(result);
            }

            candidates.Sort((x, y) => RiskScore(y).CompareTo(RiskScore(x)));
            if (candidates.Count > take) candidates.RemoveRange(take, candidates.Count - take);
            return candidates;
        }

        private static double RiskScore(DualarityResult result)
            => WordCounter.Count(result.QuerySegment.NormalizedText) * (1.0 - result.ScorePercent / 100.0);

        /// <summary>
        /// Runs the web pass over the selected sentences, consulting the cache first so repeat
        /// runs cost nothing. Returns new result records with <c>WebMatches</c> filled in.
        /// </summary>
        public async Task<IReadOnlyList<DualarityResult>> RunWebPassAsync(
            IReadOnlyList<DualarityResult> selected,
            IWebSearchProvider provider,
            WebQueryCache? cache,
            IProgress<AnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));

            var updated = new List<DualarityResult>(selected.Count);

            for (int i = 0; i < selected.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new AnalysisProgress(
                    "Searching the web (" + provider.Name + ")", i, selected.Count));

                DualarityResult result = selected[i];
                string phrase = result.QuerySegment.Text;
                string hash = WebQueryCache.HashSentence(
                    result.QuerySegment.NormalizedText);

                IReadOnlyList<WebSearchResult>? matches = cache?.TryGet(hash, provider.Name);

                if (matches == null)
                {
                    matches = await provider
                        .SearchAsync(phrase, cancellationToken)
                        .ConfigureAwait(false);

                    // Cached even when empty: "asked, found nothing" is a real answer and should
                    // not be re-asked tomorrow at the cost of a quota slot.
                    cache?.Put(hash, provider.Name, matches);
                }

                updated.Add(result with { WebMatches = matches });
            }

            progress?.Report(new AnalysisProgress(
                "Searching the web (" + provider.Name + ")", selected.Count, selected.Count));

            return updated;
        }

        private static int CountWords(string? text) => WordCounter.Count(text);
    }
}
