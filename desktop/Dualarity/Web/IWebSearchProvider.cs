using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.Dualarity.Web
{
    public sealed record WebSearchResult(string Title, string Url, string Snippet)
    {
        /// <summary>Which provider produced this. Shown in the panel so the user can weigh reliability.</summary>
        public string Provider { get; init; } = string.Empty;
    }

    /// <summary>
    /// A web backend for checking whether a sentence appears verbatim online.
    /// <para>
    /// Implementations must fail soft: a provider that is rate-limited, blocked or offline
    /// returns an empty list rather than throwing, because the local corpus result is still
    /// valid and losing the whole analysis to a transient HTTP failure would be worse than
    /// losing the web signal for one sentence. Genuine misconfiguration (a missing API key) is
    /// the exception and does throw, since that is actionable.
    /// </para>
    /// </summary>
    public interface IWebSearchProvider
    {
        string Name { get; }

        /// <summary>False when the provider cannot run at all (no key configured, for instance).</summary>
        bool IsConfigured { get; }

        /// <summary>
        /// Known caveats, surfaced in the UI rather than buried in a comment - the DuckDuckGo
        /// provider scrapes an undocumented endpoint and the user should know that before
        /// trusting or reporting its output.
        /// </summary>
        string? Caveat { get; }

        Task<IReadOnlyList<WebSearchResult>> SearchAsync(string exactPhrase, CancellationToken cancellationToken);
    }
}
