using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.AI.Xalme
{
    /// <summary>
    /// Access to XEM (Xoeris Engineering Model) - the knowledge repository
    /// unlocked by the compiled 'xalme.xem' activation file.
    ///
    /// The compiled file is an XOR-obfuscated zlib-compressed pickle, so
    /// unlocking happens inside the Python worker (mirroring
    /// xalme_cli/xem.py); results are cached here. If the worker is
    /// unavailable we fall back to reading the plain knowledge.json that
    /// xem.py persists under ~/.xalme/xem/.
    /// </summary>
    public static class XemKnowledge
    {
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
        private static readonly object Lock = new();

        private static JsonObject? _knowledge;
        private static bool _unlocked;
        private static DateTime _fetchedUtc;

        public static bool IsUnlocked
        {
            get { lock (Lock) return _unlocked; }
        }

        public static string Version
        {
            get
            {
                lock (Lock)
                {
                    return _knowledge?["metadata"]?["version"]?.GetValue<string>() ?? "0.0.0";
                }
            }
        }

        /// <summary>
        /// Loads (or refreshes) XEM knowledge. Safe to call repeatedly -
        /// cached for CacheLifetime. Returns true when the compiled XEM
        /// was successfully unlocked.
        /// </summary>
        public static async Task<bool> EnsureLoadedAsync(CancellationToken ct = default)
        {
            lock (Lock)
            {
                if (_knowledge != null && DateTime.UtcNow - _fetchedUtc < CacheLifetime)
                    return _unlocked;
            }

            try
            {
                var res = await XalmeWorker.Instance.FetchXemAsync(ct);
                var unlocked = res["unlocked"]?.GetValue<bool>() ?? false;
                JsonObject? knowledge = res["knowledge"] as JsonObject;

                lock (Lock)
                {
                    _unlocked = unlocked;
                    _knowledge = knowledge;
                    _fetchedUtc = DateTime.UtcNow;
                }
                return unlocked;
            }
            catch
            {
                // Worker unavailable - degrade to the plain JSON store.
                var fallback = LoadUserKnowledgeFallback();
                lock (Lock)
                {
                    _knowledge = fallback;
                    _unlocked = fallback != null; // user store present counts as usable
                    _fetchedUtc = DateTime.UtcNow;
                }
                return _unlocked;
            }
        }

        private static JsonObject? LoadUserKnowledgeFallback()
        {
            try
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".xalme", "xem", "knowledge.json");
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                return JsonNode.Parse(json) as JsonObject;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Builds the "[XEM Core Knowledge]" system-prompt block, mirroring
        /// xalme_cli/agent.py::_get_system_prompt. Empty when locked.
        /// </summary>
        public static string BuildKnowledgeBlock()
        {
            JsonObject? knowledge;
            bool unlocked;
            lock (Lock)
            {
                knowledge = _knowledge;
                unlocked = _unlocked && knowledge != null;
            }

            if (!unlocked || knowledge == null) return "";

            var principles = "- " + string.Join("\n- ", EnumStringArray(knowledge["principles"]));
            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            var patterns = PrettyJson(knowledge["patterns"], jsonOpts);
            var practices = PrettyJson(knowledge["best_practices"], jsonOpts);

            return "\n\n[XEM Core Knowledge]\n" +
                   $"Principles:\n{principles}\n\n" +
                   $"Patterns:\n{patterns}\n\n" +
                   $"Best Practices:\n{practices}";
        }

        /// <summary>Short status summary used by the /xem slash command.</summary>
        public static async Task<string> GetStatusSummaryAsync(CancellationToken ct = default)
        {
            await EnsureLoadedAsync(ct);
            lock (Lock)
            {
                if (!_unlocked || _knowledge == null)
                    return "XEM is locked. Compiled activation file 'xalme.xem' not found or invalid.";

                int principles = CountArray(_knowledge["principles"]);
                int patterns = CountObject(_knowledge["patterns"]);
                int practices = CountObject(_knowledge["best_practices"]);

                return $"XEM (Unlocked)\n" +
                       $"Version: {Version}\n" +
                       $"Principles: {principles}\n" +
                       $"Patterns: {patterns}\n" +
                       $"Best Practices: {practices}";
            }
        }

        private static string[] EnumStringArray(JsonNode? node)
        {
            if (node is JsonArray arr)
            {
                var items = new System.Collections.Generic.List<string>();
                foreach (var item in arr)
                {
                    var s = item?.GetValue<string>();
                    if (!string.IsNullOrEmpty(s)) items.Add(s!);
                }
                return items.ToArray();
            }
            return Array.Empty<string>();
        }

        private static string PrettyJson(JsonNode? node, JsonSerializerOptions opts)
        {
            return node == null ? "{}" : node.ToJsonString(opts);
        }

        private static int CountArray(JsonNode? node) => node is JsonArray a ? a.Count : 0;
        private static int CountObject(JsonNode? node) => node is JsonObject o ? o.Count : 0;
    }
}
