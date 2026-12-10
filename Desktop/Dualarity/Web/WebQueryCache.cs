using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace HIDE.Dualarity.Web
{
    public sealed class WebQueryCache : IDisposable
    {
        private readonly string _cachePath;
        private readonly string _quotaPath;
        private readonly Mutex _cacheMutex;
        private readonly Mutex _quotaMutex;
        
        public TimeSpan Ttl { get; set; } = TimeSpan.FromDays(30);

        public WebQueryCache(string basePath)
        {
            if (string.IsNullOrWhiteSpace(basePath))
                throw new ArgumentException("Base path is required.", nameof(basePath));

            string directory = Path.GetDirectoryName(basePath) ?? string.Empty;
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            _cachePath = Path.ChangeExtension(basePath, ".cache.json");
            _quotaPath = Path.ChangeExtension(basePath, ".quota.json");
            
            // Generate stable mutex names based on the paths
            string cacheMutexName = "Global\\HIDE_Cache_" + HashString(_cachePath);
            string quotaMutexName = "Global\\HIDE_Quota_" + HashString(_quotaPath);

            _cacheMutex = new Mutex(false, cacheMutexName);
            _quotaMutex = new Mutex(false, quotaMutexName);
        }

        public static WebQueryCache CreateInMemory() 
            => new WebQueryCache(Path.Combine(Path.GetTempPath(), "hide-dualarity-" + Guid.NewGuid().ToString("N")));

        public static string HashSentence(string sentence) => HashString(sentence);

        private static string HashString(string input)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(input ?? string.Empty);
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash);
        }

        private class CacheEntry
        {
            public string Provider { get; set; } = "";
            public string ResultsJson { get; set; } = "";
            public string CreatedUtc { get; set; } = "";
        }

        // Dictionary of hash -> (Dictionary of provider -> CacheEntry)
        private Dictionary<string, Dictionary<string, CacheEntry>> LoadCache()
        {
            if (!File.Exists(_cachePath)) return new Dictionary<string, Dictionary<string, CacheEntry>>();
            try
            {
                string json = File.ReadAllText(_cachePath);
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, CacheEntry>>>(json) 
                       ?? new Dictionary<string, Dictionary<string, CacheEntry>>();
            }
            catch
            {
                return new Dictionary<string, Dictionary<string, CacheEntry>>();
            }
        }

        private void SaveCache(Dictionary<string, Dictionary<string, CacheEntry>> cache)
        {
            string tempPath = _cachePath + ".tmp";
            string json = JsonSerializer.Serialize(cache);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _cachePath, true);
        }

        // Dictionary of provider -> (Dictionary of day -> Count)
        private Dictionary<string, Dictionary<string, int>> LoadQuota()
        {
            if (!File.Exists(_quotaPath)) return new Dictionary<string, Dictionary<string, int>>();
            try
            {
                string json = File.ReadAllText(_quotaPath);
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(json) 
                       ?? new Dictionary<string, Dictionary<string, int>>();
            }
            catch
            {
                return new Dictionary<string, Dictionary<string, int>>();
            }
        }

        private void SaveQuota(Dictionary<string, Dictionary<string, int>> quota)
        {
            string tempPath = _quotaPath + ".tmp";
            string json = JsonSerializer.Serialize(quota);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _quotaPath, true);
        }

        public IReadOnlyList<WebSearchResult>? TryGet(string sentenceHash, string provider)
        {
            _cacheMutex.WaitOne();
            try
            {
                var cache = LoadCache();
                if (cache.TryGetValue(sentenceHash, out var providerMap) && providerMap.TryGetValue(provider, out var entry))
                {
                    if (DateTime.TryParse(entry.CreatedUtc, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime created))
                    {
                        if (DateTime.UtcNow - created <= Ttl)
                        {
                            try
                            {
                                return JsonSerializer.Deserialize<List<WebSearchResult>>(entry.ResultsJson) ?? new List<WebSearchResult>();
                            }
                            catch (JsonException)
                            {
                                return null;
                            }
                        }
                    }
                }
                return null;
            }
            finally
            {
                _cacheMutex.ReleaseMutex();
            }
        }

        public void Put(string sentenceHash, string provider, IReadOnlyList<WebSearchResult> results)
        {
            _cacheMutex.WaitOne();
            try
            {
                var cache = LoadCache();
                if (!cache.TryGetValue(sentenceHash, out var providerMap))
                {
                    providerMap = new Dictionary<string, CacheEntry>();
                    cache[sentenceHash] = providerMap;
                }

                providerMap[provider] = new CacheEntry
                {
                    Provider = provider,
                    ResultsJson = JsonSerializer.Serialize(results),
                    CreatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };

                SaveCache(cache);
            }
            finally
            {
                _cacheMutex.ReleaseMutex();
            }
        }

        public int GetQuotaUsedToday(string provider)
        {
            _quotaMutex.WaitOne();
            try
            {
                var quota = LoadQuota();
                string day = Today();
                if (quota.TryGetValue(provider, out var days) && days.TryGetValue(day, out int count))
                {
                    return count;
                }
                return 0;
            }
            finally
            {
                _quotaMutex.ReleaseMutex();
            }
        }

        public void IncrementQuota(string provider, int by = 1)
        {
            _quotaMutex.WaitOne();
            try
            {
                var quota = LoadQuota();
                string day = Today();

                if (!quota.TryGetValue(provider, out var days))
                {
                    days = new Dictionary<string, int>();
                    quota[provider] = days;
                }

                if (days.TryGetValue(day, out int count))
                {
                    days[day] = count + by;
                }
                else
                {
                    days[day] = by;
                }

                SaveQuota(quota);
            }
            finally
            {
                _quotaMutex.ReleaseMutex();
            }
        }

        public int PruneExpired()
        {
            _cacheMutex.WaitOne();
            try
            {
                var cache = LoadCache();
                int pruned = 0;
                var cutoff = DateTime.UtcNow - Ttl;

                var hashesToRemove = new List<string>();

                foreach (var kvp in cache)
                {
                    var providerMap = kvp.Value;
                    var providersToRemove = new List<string>();

                    foreach (var pKvp in providerMap)
                    {
                        if (DateTime.TryParse(pKvp.Value.CreatedUtc, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime created))
                        {
                            if (created < cutoff)
                            {
                                providersToRemove.Add(pKvp.Key);
                            }
                        }
                        else
                        {
                            providersToRemove.Add(pKvp.Key); // Remove if date is invalid
                        }
                    }

                    foreach (var p in providersToRemove)
                    {
                        providerMap.Remove(p);
                        pruned++;
                    }

                    if (providerMap.Count == 0)
                    {
                        hashesToRemove.Add(kvp.Key);
                    }
                }

                foreach (var hash in hashesToRemove)
                {
                    cache.Remove(hash);
                }

                if (pruned > 0)
                {
                    SaveCache(cache);
                }
                return pruned;
            }
            finally
            {
                _cacheMutex.ReleaseMutex();
            }
        }

        private static string Today() => DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public void Dispose()
        {
            _cacheMutex.Dispose();
            _quotaMutex.Dispose();
        }
    }
}
