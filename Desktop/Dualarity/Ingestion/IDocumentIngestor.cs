using System;
using System.Collections.Generic;
using HIDE.Dualarity.Model;

namespace HIDE.Dualarity.Ingestion
{
    /// <summary>
    /// Parses one file format into segments with location metadata.
    /// <para>
    /// These are the single parsing path for their formats in all of HIDE: the PDF and DOCX
    /// viewers call the same ingestor the dualarity engine does, rather than each standing up
    /// its own parse. That is why this lives in the core library and not in the WPF layer -
    /// the library has no UI dependency, so the viewers can reference it but not vice versa.
    /// </para>
    /// </summary>
    public interface IDocumentIngestor
    {
        /// <summary>Extensions handled, lowercase and dot-prefixed.</summary>
        IReadOnlyCollection<string> SupportedExtensions { get; }

        bool CanIngest(string path);

        /// <summary>
        /// Parses the file. Throws <see cref="DocumentIngestionException"/> on a malformed or
        /// unreadable document rather than returning an empty result, so a corrupt reference
        /// document is reported instead of silently scoring zero.
        /// </summary>
        IngestedDocument Ingest(string path);
    }

    public sealed class DocumentIngestionException : Exception
    {
        public DocumentIngestionException(string path, string message, Exception? inner = null)
            : base(message, inner)
        {
            Path = path;
        }

        public string Path { get; }
    }
}
