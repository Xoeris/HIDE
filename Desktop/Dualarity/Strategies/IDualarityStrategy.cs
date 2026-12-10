using System;
using System.Collections.Generic;
using HIDE.Dualarity.Model;

namespace HIDE.Dualarity.Strategies
{
    /// <summary>
    /// A reference segment that matched a query segment, with its score and provenance.
    /// <see cref="Location"/> is the same <see cref="DocumentLocation"/> the viewers navigate by.
    /// </summary>
    public sealed record DualarityMatch(
        DocumentSegment ReferenceSegment,
        string SourcePath,
        DocumentLocation Location,
        double Score,
        string StrategyName)
    {
        /// <summary>Score as a 0-100 percentage, which is how the panel displays it.</summary>
        public double Percent => Math.Round(Score * 100.0, 1);
    }

    /// <summary>
    /// The set of reference documents to compare against, flattened into one indexable list of
    /// segments at a chosen granularity.
    /// </summary>
    public sealed class DualarityCorpus
    {
        private readonly List<DocumentSegment> _segments = new List<DocumentSegment>();

        public DualarityCorpus(SegmentGranularity granularity)
        {
            Granularity = granularity;
        }

        public SegmentGranularity Granularity { get; }

        public IReadOnlyList<DocumentSegment> Segments => _segments;

        public int Count => _segments.Count;

        /// <summary>
        /// Adds every segment of a document at this corpus's granularity, stamping each with its
        /// source path and corpus id so a match can be traced back without a second lookup.
        /// </summary>
        public void Add(IngestedDocument document)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));

            foreach (DocumentSegment segment in document.SegmentsFor(Granularity))
            {
                segment.SourcePath = document.Path;
                segment.CorpusId = _segments.Count;
                _segments.Add(segment);
            }
        }

        public DocumentSegment this[int corpusId] => _segments[corpusId];
    }

    /// <summary>
    /// A pluggable scoring method. Implementations index the corpus once in <see cref="Build"/>
    /// and are then queried per main-document segment.
    /// </summary>
    public interface IDualarityStrategy
    {
        string Name { get; }

        /// <summary>Indexes the reference corpus. Must be called before <see cref="Match"/>.</summary>
        void Build(DualarityCorpus corpus);

        /// <summary>
        /// Best matches for one query segment, highest score first, at most
        /// <paramref name="topN"/> results. Returns empty rather than throwing when the segment
        /// is too short for this strategy to say anything useful.
        /// </summary>
        IReadOnlyList<DualarityMatch> Match(DocumentSegment query, int topN);
    }
}
