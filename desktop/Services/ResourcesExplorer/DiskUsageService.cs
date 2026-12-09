using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace HIDE.Services.ResourcesExplorer
{
    public class DiskCategory
    {
        public string Name { get; set; } = "";
        public long Bytes { get; set; }
        public string FolderPath { get; set; } = "";
    }

    public static class DiskUsageService
    {
        public static List<DiskCategory> GetHIDEDiskBreakdown()
        {
            var result = new List<DiskCategory>();
            string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE");
            string localData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HIDE");
            string hideRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE");

            // Categories modeled on Trae's: Log Files, CKG Index Storage (→ Index Storage), Chat Snapshot Files, Others (+ Xalme/models if present)
            var categories = new (string name, string[] paths)[]
            {
                ("Log Files", new[] { Path.Combine(appData, "logs"), Path.Combine(localData, "logs"), Path.Combine(appData, "HIDE", "logs") }),
                ("CKG Index Storage", new[] { Path.Combine(appData, "index"), Path.Combine(appData, "CKG"), Path.Combine(appData, ".hide", "index"), Path.Combine(localData, "HIDE", "index") }),
                ("Chat Snapshot Files", new[] { Path.Combine(appData, "chats"), Path.Combine(appData, "HIDE", "chats") }),
                ("Others", Array.Empty<string>()),
            };

            long othersTotal = 0;
            var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, paths) in categories)
            {
                if (name == "Others") continue;
                long sum = 0;
                string found = "";
                foreach (var p in paths)
                {
                    string norm = Path.GetFullPath(p);
                    if (knownPaths.Contains(norm)) continue;
                    if (Directory.Exists(norm))
                    {
                        long sz = GetDirectorySize(norm);
                        sum += sz;
                        found = norm;
                        knownPaths.Add(norm);
                    }
                }
                // Also search appData root for matching folder name heuristics
                try
                {
                    if (Directory.Exists(appData))
                    {
                        foreach (var dir in Directory.GetDirectories(appData))
                        {
                            string n = Path.GetFileName(dir).ToLowerInvariant();
                            if (name == "Log Files" && n.Contains("log") && !knownPaths.Contains(dir)) { sum += GetDirectorySize(dir); knownPaths.Add(dir); if (string.IsNullOrEmpty(found)) found = dir; }
                            if (name == "CKG Index Storage" && (n.Contains("index") || n.Contains("ckg")) && !knownPaths.Contains(dir)) { sum += GetDirectorySize(dir); knownPaths.Add(dir); if (string.IsNullOrEmpty(found)) found = dir; }
                            if (name == "Chat Snapshot Files" && (n.Contains("chat") || n.Contains("snapshot")) && !knownPaths.Contains(dir)) { sum += GetDirectorySize(dir); knownPaths.Add(dir); if (string.IsNullOrEmpty(found)) found = dir; }
                        }
                    }
                }
                catch { }
                result.Add(new DiskCategory { Name = name, Bytes = sum, FolderPath = found });
            }

            // Others = total HIDE folder minus known categories + Xalme/models if under HIDE
            try
            {
                if (Directory.Exists(appData))
                {
                    long totalHIDE = GetDirectorySize(appData);
                    long knownSum = result.Sum(r => r.Bytes);
                    othersTotal = Math.Max(0, totalHIDE - knownSum);
                }
            }
            catch { }
            // Check localData as well for Others spill
            try
            {
                if (Directory.Exists(localData) && !string.Equals(appData, localData, StringComparison.OrdinalIgnoreCase))
                {
                    long totalLocal = GetDirectorySize(localData);
                    // avoid double counting knownLocal already? For now add to Others if not known
                    othersTotal += totalLocal;
                }
            }
            catch { }

            // Also include Xalme models if stored under HIDE or separate
            try
            {
                string xalmeModels = Path.Combine(appData, "models");
                if (Directory.Exists(xalmeModels) && !knownPaths.Contains(xalmeModels))
                {
                    long sz = GetDirectorySize(xalmeModels);
                    // Add as extra "Others" or separate? Keep within Others for now
                    othersTotal += sz;
                }
            }
            catch { }

            result.Add(new DiskCategory { Name = "Others", Bytes = othersTotal, FolderPath = appData });
            // Also ensure Log Files etc have at least 0
            return result;
        }

        public static long GetDirectorySize(string path)
        {
            try
            {
                var dir = new DirectoryInfo(path);
                if (!dir.Exists) return 0;
                long size = 0;
                foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { size += file.Length; } catch { }
                }
                return size;
            }
            catch { return 0; }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
            return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        }
    }
}
