using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.Dualarity.Web
{
    /// <summary>
    /// DuckDuckGo search via the unofficial HTML endpoint (html.duckduckgo.com/html/).
    /// <para><b>Read the caveats before relying on this.</b></para>
    /// <list type="bullet">
    ///   <item>The endpoint is undocumented and unversioned. DuckDuckGo can change the markup or
    ///     withdraw it at any time, and when they do this provider silently returns nothing -
    ///     the HTML parse will simply stop matching. There is no contract here to depend on.</item>
    ///   <item>Automated scraping is contrary to DuckDuckGo's terms of service. It is offered
    ///     because it needs no API key, not because it is the correct long-term choice; the
    ///     Google Programmable Search provider is the supported path.</item>
    ///   <item>Rate limiting is by IP and unannounced. Sustained use gets the machine a CAPTCHA
    ///     wall or a block, which this provider cannot solve and will not try to.</item>
    /// </list>
    /// <para>
    /// Accordingly it throttles hard, sets a real User-Agent, and fails soft on every transport
    /// error so a blocked request degrades the web signal instead of failing the analysis.
    /// </para>
    /// </summary>
    public sealed class DuckDuckGoSearchProvider : IWebSearchProvider, IDisposable
    {
        private const string Endpoint = "https://html.duckduckgo.com/html/";

        // The result anchor carries the target URL and the linked title; the snippet follows in
        // its own element. Matched separately then zipped, because the two are not reliably
        // nested in a single container across DDG's markup variants.
        private static readonly Regex ResultAnchor = new Regex(
            "<a[^>]+class=\"[^\"]*result__a[^\"]*\"[^>]+href=\"(?<url>[^\"]+)\"[^>]*>(?<title>.*?)</a>",
            RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static readonly Regex Snippet = new Regex(
            "class=\"[^\"]*result__snippet[^\"]*\"[^>]*>(?<snippet>.*?)</a>",
            RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static readonly Regex HtmlTag = new Regex("<[^>]+>", RegexOptions.Compiled);

        private readonly HttpClient _http;
        private readonly bool _ownsHttpClient;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        private DateTime _lastRequestUtc = DateTime.MinValue;
        private bool _disposed;

        /// <summary>Minimum spacing between requests. Below roughly two seconds, blocks arrive quickly.</summary>
        public TimeSpan MinRequestInterval { get; set; } = TimeSpan.FromSeconds(2);

        public int MaxResults { get; set; } = 5;

        public DuckDuckGoSearchProvider(HttpClient? httpClient = null)
        {
            if (httpClient != null)
            {
                _http = httpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _http = new HttpClient(new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
                })
                {
                    Timeout = TimeSpan.FromSeconds(20)
                };
                _ownsHttpClient = true;
            }

            if (!_http.DefaultRequestHeaders.Contains("User-Agent"))
            {
                // A browser-shaped UA. Sending none at all gets an immediate block.
                _http.DefaultRequestHeaders.TryAddWithoutValidation(
                    "User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                    "(KHTML, like Gecko) Chrome/124.0 Safari/537.36");
                _http.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Accept", "text/html,application/xhtml+xml");
                _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            }
        }

        public string Name => "DuckDuckGo";

        /// <summary>Always true: there is no key to configure. Whether it *works* is another matter.</summary>
        public bool IsConfigured => true;

        public string? Caveat =>
            "Unofficial, undocumented endpoint. Scraping is against DuckDuckGo's terms of service, " +
            "the markup can change without notice, and requests are rate-limited by IP. " +
            "Treat results as advisory; use Google Programmable Search for anything you need to rely on.";

        public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(
            string exactPhrase, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(exactPhrase)) return Array.Empty<WebSearchResult>();

            string html;
            try
            {
                html = await FetchThrottledAsync(exactPhrase, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Fail soft: a block, a timeout or a DNS failure loses the web signal for this
                // sentence, not the whole analysis.
                return Array.Empty<WebSearchResult>();
            }

            return Parse(html);
        }

        private async Task<string> FetchThrottledAsync(string phrase, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                TimeSpan sinceLast = DateTime.UtcNow - _lastRequestUtc;
                if (sinceLast < MinRequestInterval)
                    await Task.Delay(MinRequestInterval - sinceLast, cancellationToken).ConfigureAwait(false);

                // Quoted phrase search: we want verbatim occurrences, not topically related pages.
                var content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("q", "\"" + phrase.Replace("\"", string.Empty) + "\""),
                    new KeyValuePair<string, string>("kl", "wt-wt")
                });

                using HttpResponseMessage response =
                    await _http.PostAsync(Endpoint, content, cancellationToken).ConfigureAwait(false);

                _lastRequestUtc = DateTime.UtcNow;

                if (!response.IsSuccessStatusCode) return string.Empty;

                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Parses the result list. Internal so tests can feed it a saved HTML fixture.</summary>
        internal IReadOnlyList<WebSearchResult> Parse(string html)
        {
            var results = new List<WebSearchResult>();
            if (string.IsNullOrEmpty(html)) return results;

            MatchCollection anchors = ResultAnchor.Matches(html);
            MatchCollection snippets = Snippet.Matches(html);

            for (int i = 0; i < anchors.Count && results.Count < MaxResults; i++)
            {
                string url = Decode(anchors[i].Groups["url"].Value);
                string title = CleanText(anchors[i].Groups["title"].Value);

                // DDG wraps outbound links as /l/?uddg=<encoded>. Unwrap so the panel shows and
                // opens the real target.
                url = UnwrapRedirect(url);

                if (url.Length == 0 || title.Length == 0) continue;

                string snippet = i < snippets.Count
                    ? CleanText(snippets[i].Groups["snippet"].Value)
                    : string.Empty;

                results.Add(new WebSearchResult(title, url, snippet) { Provider = Name });
            }

            return results;
        }

        private static string UnwrapRedirect(string url)
        {
            const string marker = "uddg=";
            int index = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;

            string encoded = url.Substring(index + marker.Length);
            int ampersand = encoded.IndexOf('&');
            if (ampersand >= 0) encoded = encoded.Substring(0, ampersand);

            try { return Uri.UnescapeDataString(encoded); }
            catch { return url; }
        }

        private static string CleanText(string raw)
            => Decode(HtmlTag.Replace(raw, string.Empty)).Trim();

        private static string Decode(string value)
        {
            try { return WebUtility.HtmlDecode(value) ?? value; }
            catch { return value; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
            if (_ownsHttpClient) _http.Dispose();
        }
    }
}
