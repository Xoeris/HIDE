namespace HIDE.ViewModels
{
    /// <summary>
    /// Settings keys for the Dualarity panel, in HIDE's canonical dotted-lowercase namespace so
    /// they sit alongside <c>editor.*</c> and <c>terminal.*</c> rather than inventing a new scheme.
    /// <para>
    /// These exist because the brief called for the score thresholds to be configurable rather than
    /// hardcoded - a 20/50 split is a reasonable default, not a universal one.
    /// </para>
    /// </summary>
    public static class DualaritySettingsKeys
    {
        /// <summary>Below this percentage a result is shown as low risk (green).</summary>
        public const string LowThreshold = "dualarity.threshold.low";

        /// <summary>Above this percentage a result is shown as high risk (red).</summary>
        public const string HighThreshold = "dualarity.threshold.high";

        /// <summary>Shingle width in words for the near-verbatim matcher. Useful range 5-8.</summary>
        public const string ShingleWidth = "dualarity.shingleWidth";

        /// <summary>Whether the web pass runs after local analysis.</summary>
        public const string WebEnabled = "dualarity.web.enabled";

        /// <summary>"DuckDuckGo" or "Google". Persisted so the user does not re-choose every session.</summary>
        public const string WebProvider = "dualarity.web.provider";

        /// <summary>Optional Google Programmable Search API key for the web pass.</summary>
        public const string GoogleApiKey = "dualarity.web.googleApiKey";

        /// <summary>Optional Google Programmable Search engine id (cx).</summary>
        public const string GoogleSearchEngineId = "dualarity.web.googleCx";
    }
}
