using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HIDE.Services.ResourcesExplorer
{
    public class DiagnosisThoughtStep
    {
        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
    }

    public class DiagnosisEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string TriggeredBy { get; set; } = "MEM"; // MEM/CPU/DISK/NETWORK/MANUAL
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public double CpuPercent { get; set; }
        public double MemoryPercent { get; set; }
        public double DiskPercent { get; set; }
        public string Summary { get; set; } = "";
        public List<DiagnosisThoughtStep> ThoughtProcess { get; set; } = new();
        public List<string> TopOffenders { get; set; } = new(); // e.g. "language_server_windows_x64.exe (7.8 GB)"
        public List<int> OffenderPids { get; set; } = new();
        public string Status { get; set; } = "completed"; // completed/failed
        public string FailureReason { get; set; } = "";
    }

    public static class DiagnosisHistoryService
    {
        private static readonly string HistoryDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "resources");
        private static readonly string HistoryFile = Path.Combine(HistoryDir, "diagnosisHistory.json");
        private static readonly object _lock = new();
        private static readonly JsonSerializerOptions _opts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

        public static List<DiagnosisEntry> Load()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(HistoryFile)) return new List<DiagnosisEntry>();
                    string json = File.ReadAllText(HistoryFile);
                    var list = JsonSerializer.Deserialize<List<DiagnosisEntry>>(json, _opts);
                    return list?.OrderByDescending(x => x.Timestamp).ToList() ?? new List<DiagnosisEntry>();
                }
                catch { return new List<DiagnosisEntry>(); }
            }
        }

        public static void Append(DiagnosisEntry entry)
        {
            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(HistoryDir);
                    var list = Load();
                    list.Insert(0, entry);
                    if (list.Count > 50) list = list.Take(50).ToList();
                    string json = JsonSerializer.Serialize(list, _opts);
                    File.WriteAllText(HistoryFile, json);
                }
                catch { }
            }
        }

        public static void Clear()
        {
            lock (_lock) { try { if (File.Exists(HistoryFile)) File.Delete(HistoryFile); } catch { } }
        }

        public static string FormatRelative(DateTime ts)
        {
            var span = DateTime.Now - ts;
            if (span.TotalMinutes < 1) return "Just now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} mins ago";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours} hours ago";
            if (span.TotalDays < 7) return $"{(int)span.TotalDays} days ago";
            return ts.ToString("M/d/yyyy");
        }
    }

    public static class ResourceToastState
    {
        private static readonly string ToastFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "resources", "toastState.json");
        private class ToastStateObj { public string LastDismissDate { get; set; } = ""; public DateTime LastShownUtc { get; set; } = DateTime.MinValue; }

        public static bool ShouldSuppressToday()
        {
            try
            {
                if (!File.Exists(ToastFile)) return false;
                string json = File.ReadAllText(ToastFile);
                var obj = JsonSerializer.Deserialize<ToastStateObj>(json);
                if (obj == null) return false;
                if (DateTime.TryParse(obj.LastDismissDate, out var d) && d.Date == DateTime.Today) return true;
            }
            catch { }
            return false;
        }

        public static bool ShouldRateLimit(TimeSpan minInterval)
        {
            try
            {
                if (!File.Exists(ToastFile)) return false;
                string json = File.ReadAllText(ToastFile);
                var obj = JsonSerializer.Deserialize<ToastStateObj>(json);
                if (obj == null) return false;
                return (DateTime.UtcNow - obj.LastShownUtc) < minInterval;
            }
            catch { return false; }
        }

        public static void MarkDismissToday()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ToastFile)!);
                var obj = new ToastStateObj { LastDismissDate = DateTime.Today.ToString("yyyy-MM-dd"), LastShownUtc = DateTime.UtcNow };
                File.WriteAllText(ToastFile, JsonSerializer.Serialize(obj));
            }
            catch { }
        }

        public static void MarkShown()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ToastFile)!);
                ToastStateObj cur = new();
                if (File.Exists(ToastFile)) { try { cur = JsonSerializer.Deserialize<ToastStateObj>(File.ReadAllText(ToastFile)) ?? cur; } catch { } }
                cur.LastShownUtc = DateTime.UtcNow;
                // keep LastDismissDate as is
                File.WriteAllText(ToastFile, JsonSerializer.Serialize(cur));
            }
            catch { }
        }
    }
}
