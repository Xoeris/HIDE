using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.Dualarity.Web
{
    /// <summary>
    /// Google Programmable Search (Custom Search JSON API). The supported, contractual path -
    /// unlike the DuckDuckGo provider this has documented behaviour and a stated quota.
    /// <para>
    /// Requires an API key and a search engine id (cx), both from the Programmable Search
    /// control panel. The free tier is 100 queries per day; beyond that the API returns 429 and
    /// billing is required. The daily counter is persisted in <see cref="WebQueryCache"/>
    /// rather than held in memory, so restarting HIDE does not reset it and quietly overrun the
    /// allowance.
    /// </para>
    /// </summary>
    public sealed class GoogleProgrammableSearchProvider : IWebSearchProvider, IDisposable
    {
        private const string Endpoint = "https://www.googleapis.com/customsearch/v1";

        private readonly string? _apiKey;
        private readonly string? _searchEngineId;
        private readonly WebQueryCache? _quotaStore;
        private readonly HttpClient _http;
        private readonly bool _ownsHttpClient;

        private bool _disposed;

        /// <summary>Free-tier daily allowance. Set higher only if billing is enabled on the project.</summary>
        public int DailyQuota { get; set; } = 100;

        public int MaxResults { get; set; } = 5;

        /// <summary>Retry attempts on a throttled or unavailable response.</summary>
        public int MaxRetries { get; set; } = 5;

        /// <summary>First backoff delay. Doubles per attempt, with jitter.</summary>
        public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromSeconds(1);

        public GoogleProgrammableSearchProvider(
            string? apiKey,
            string? searchEngineId,
            WebQueryCache? quotaStore = null,
            HttpClient? httpClient = null)
        {
            _apiKey = apiKey;
            _searchEngineId = searchEngineId;
            _quotaStore = quotaStore;

            if (httpClient != null)
            {
                _http = httpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                _ownsHttpClient = true;
            }
        }

        public string Name => "Google Programmable Search";

        public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey) && !string.IsNullOrWhiteSpace(_searchEngineId);

        public string? Caveat =>
            "Free tier is " + DailyQuota.ToString() + " queries per day; further queries return HTTP 429 " +
            "until the quota resets or billing is enabled.";

        /// <summary>Remaining queries today, or null when no quota store was supplied.</summary>
        public int? RemainingToday()
        {
            if (_quotaStore == null) return null;
            return Math.Max(0, DailyQuota - _quotaStore.GetQuotaUsedToday(Name));
        }

        public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(
            string exactPhrase, CancellationToken cancellationToken)
        {
            if (!IsConfigured)
            {
                // Misconfiguration is actionable, so it throws rather than failing soft - a
                // silently empty web section would look like "nothing found online".
                throw new InvalidOperationException(
                    "Google Programmable Search needs both an API key and a search engine id (cx).");
            }

            if (string.IsNullOrWhiteSpace(exactPhrase)) return Array.Empty<WebSearchResult>();

            if (_quotaStore != null && _quotaStore.GetQuotaUsedToday(Name) >= DailyQuota)
                return Array.Empty<WebSearchResult>();

            string url = Endpoint +
                         "?key=" + Uri.EscapeDataString(_apiKey!) +
                         "&cx=" + Uri.EscapeDataString(_searchEngineId!) +
                         "&num=" + Math.Clamp(MaxResults, 1, 10).ToString() +
                         "&q=" + Uri.EscapeDataString("\"" + exactPhrase.Replace("\"", string.Empty) + "\"");

            TimeSpan backoff = BaseBackoff;

            for (int attempt = 0; attempt <= MaxRetries; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                HttpResponseMessage? response = null;
                try
                {
                    response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);

                    if (_quotaStore != null) _quotaStore.IncrementQuota(Name);

                    if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                        response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                        (int)response.StatusCode == 500)
                    {
                        if (attempt == MaxRetries) return Array.Empty<WebSearchResult>();

                        // Honour Retry-After when the server sends one; it knows better than
                        // our doubling schedule does.
                        TimeSpan delay = response.Headers.RetryAfter?.Delta ?? Jitter(backoff);
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        backoff = TimeSpan.FromTicks(backoff.Ticks * 2);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode) return Array.Empty<WebSearchResult>();

                    string json = await response.Content
                        .ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                    return Parse(json);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (HttpRequestException)
                {
                    if (attempt == MaxRetries) return Array.Empty<WebSearchResult>();
                    await Task.Delay(Jitter(backoff), cancellationToken).ConfigureAwait(false);
                    backoff = TimeSpan.FromTicks(backoff.Ticks * 2);
                }
                finally
                {
                    response?.Dispose();
                }
            }

            return Array.Empty<WebSearchResult>();
        }

        /// <summary>Parses a Custom Search JSON payload. Internal so tests can use a saved response.</summary>
        internal IReadOnlyList<WebSearchResult> Parse(string json)
        {
            var results = new List<WebSearchResult>();
            if (string.IsNullOrWhiteSpace(json)) return results;

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("items", out JsonElement items) ||
                    items.ValueKind != JsonValueKind.Array)
                {
                    // No "items" means zero hits, which is a valid and cacheable answer.
                    return results;
                }

                foreach (JsonElement item in items.EnumerateArray())
                {
                    if (results.Count >= MaxResults) break;

                    string title = item.TryGetProperty("title", out JsonElement t)
                        ? t.GetString() ?? string.Empty : string.Empty;
                    string link = item.TryGetProperty("link", out JsonElement l)
                        ? l.GetString() ?? string.Empty : string.Empty;
                    string snippet = item.TryGetProperty("snippet", out JsonElement s)
                        ? s.GetString() ?? string.Empty : string.Empty;

                    if (link.Length == 0) continue;

                    results.Add(new WebSearchResult(title, link, snippet) { Provider = Name });
                }
            }
            catch (JsonException)
            {
                return results;
            }

            return results;
        }

        /// <summary>
        /// Full jitter on the backoff. Without it, several sentences hitting the quota wall at
        /// once would retry in lockstep and get throttled together again.
        /// </summary>
        private static TimeSpan Jitter(TimeSpan baseDelay)
        {
            double factor = 0.5 + Random.Shared.NextDouble() * 0.5;
            return TimeSpan.FromTicks((long)(baseDelay.Ticks * factor));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsHttpClient) _http.Dispose();
        }
    }
}
