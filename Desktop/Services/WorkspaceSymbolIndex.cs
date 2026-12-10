using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.Services
{
    public sealed class WorkspaceSymbol
    {
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "symbol";
        public string FilePath { get; init; } = "";
        public int Line { get; init; } // 0-based
        public int Character { get; init; }
        public string Container { get; init; } = "";
    }

    /// Local workspace symbol index.
    ///
    /// Three rules keep this off the UI thread and out of the way, which is what
    /// makes the difference between typing smoothly and stalling:
    ///
    ///   1. Scanning happens on a thread pool thread.  Nothing about walking the
    ///      tree or reading files touches the dispatcher.
    ///   2. A file that changes re-parses only that file.  The whole workspace is
    ///      never re-indexed because one file was saved.
    ///   3. Querying allocates nothing per symbol.  A keystroke scans the
    ///      existing entries in place rather than copying and lower-casing them.
    ///
    /// The file list gathered during the walk is kept too, so the quick-open
    /// picker can filter it in memory instead of re-walking the disk per
    /// keystroke.
    public sealed class WorkspaceSymbolIndex
    {
        private static readonly Lazy<WorkspaceSymbolIndex> _instance =
            new(() => new WorkspaceSymbolIndex());
        public static WorkspaceSymbolIndex Instance => _instance.Value;

        private readonly object _lock = new();

        // Symbols grouped by the file they came from, so a single-file update is
        // a dictionary write rather than a scan of every symbol in the workspace.
        private readonly Dictionary<string, List<WorkspaceSymbol>> _byFile =
            new(StringComparer.OrdinalIgnoreCase);
        private int _symbolCount;

        // Every indexable file found by the last walk, for the quick-open picker.
        private List<string> _files = new();

        private CancellationTokenSource? _cts;
        private string? _root;

        public event EventHandler? Changed;
        public int Count { get { lock (_lock) return _symbolCount; } }
        public string? Root => _root;
        public bool IsIndexing { get; private set; }

        private static readonly string[] IndexableExtensions =
        {
            ".cs", ".cpp", ".h", ".hpp", ".c", ".cc", ".py", ".js", ".ts", ".tsx",
            ".jsx", ".java", ".kt", ".go", ".rs", ".rb", ".php", ".swift", ".m",
            ".xaml", ".xml", ".html", ".css", ".json", ".lua", ".pl", ".sh", ".ps1"
        };

        // class X / struct X / interface X / enum X / def foo / function foo /
        // void foo( / int foo( / <type> name( — best effort, one line each.
        private static readonly Regex SymbolRegex = new(
            @"^\s*(?:(?:public|private|protected|internal|static|async|export|override|virtual|sealed|readonly)\s+)*(?:(class|struct|interface|enum|namespace|module|trait)\s+([A-Za-z_][\w<>]*))" +
            @"|^\s*(?:def\s+([A-Za-z_]\w*)|function\s+([A-Za-z_]\w*)|(?:[\w<>\[\]\|\.]+\s+)+([A-Za-z_]\w*)\s*\()",
            RegexOptions.Compiled);

        public void AttachToWatcherRoot(string? root)
        {
            _root = root;
        }

        // ── Building ──────────────────────────────────────────────────────

        public async Task<(int Symbols, int Files)> RebuildAsync(string? root, IProgress<string>? progress = null, IProgress<double>? fraction = null, CancellationToken token = default)
        {
            _cts?.Cancel();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = _cts.Token;
            IsIndexing = true;
            _root = root;

            try
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    return (0, 0);

                if (!SettingsService.GetBool("indexing.enabled", true))
                {
                    progress?.Report("Indexing disabled in settings.");
                    return (0, 0);
                }

                var excludes = ParseExcludes(SettingsService.GetString("indexing.excludes", ".git, bin, obj, node_modules, .vs, dist, build"));
                long maxBytes = (long)Math.Max(1, SettingsService.GetInt("indexing.maxFileSize", 2)) * 1024 * 1024;

                // Everything below runs on the thread pool.  The old version was
                // an async method with no await in it, so the entire walk ran
                // synchronously on whoever called it — the UI thread — and froze
                // the window for the duration.
                var result = await Task.Run(() => ScanWorkspace(root!, excludes, maxBytes, progress, fraction, ct), ct)
                                       .ConfigureAwait(false);

                lock (_lock)
                {
                    _byFile.Clear();
                    foreach (var kv in result.Symbols) _byFile[kv.Key] = kv.Value;
                    _symbolCount = result.Symbols.Sum(kv => kv.Value.Count);
                    _files = result.Files;
                }

                Changed?.Invoke(this, EventArgs.Empty);
                progress?.Report($"Indexed {_symbolCount} symbols in {result.Files.Count} files.");
                fraction?.Report(1.0);
                return (_symbolCount, result.Files.Count);
            }
            catch (OperationCanceledException) { progress?.Report("Indexing cancelled."); return SnapshotCounts(); }
            catch (Exception ex) { progress?.Report($"Indexing failed: {ex.Message}"); return SnapshotCounts(); }
            finally { IsIndexing = false; }
        }

        /// <summary>Indexes several roots (a multi-root workspace) into one index.</summary>
        public async Task<(int Symbols, int Files)> RebuildAsync(IReadOnlyList<string> roots, IProgress<string>? progress = null, IProgress<double>? fraction = null, CancellationToken token = default)
        {
            var real = roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).ToList();
            if (real.Count <= 1) return await RebuildAsync(real.FirstOrDefault(), progress, fraction, token).ConfigureAwait(false);

            _cts?.Cancel();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = _cts.Token;
            IsIndexing = true;
            _root = real[0];
            try
            {
                if (!SettingsService.GetBool("indexing.enabled", true)) { progress?.Report("Indexing disabled in settings."); return (0, 0); }
                var excludes = ParseExcludes(SettingsService.GetString("indexing.excludes", ".git, bin, obj, node_modules, .vs, dist, build"));
                long maxBytes = (long)Math.Max(1, SettingsService.GetInt("indexing.maxFileSize", 2)) * 1024 * 1024;

                var symbols = new Dictionary<string, List<WorkspaceSymbol>>(StringComparer.OrdinalIgnoreCase);
                var files = new List<string>();
                for (int i = 0; i < real.Count; i++)
                {
                    string r = real[i]; int index = i;
                    var part = await Task.Run(() => ScanWorkspace(r, excludes, maxBytes, progress, fraction == null ? null : new Progress<double>(f => fraction.Report((index + f) / real.Count)), ct), ct).ConfigureAwait(false);
                    foreach (var kv in part.Symbols) symbols[kv.Key] = kv.Value;
                    files.AddRange(part.Files);
                }
                lock (_lock)
                {
                    _byFile.Clear();
                    foreach (var kv in symbols) _byFile[kv.Key] = kv.Value;
                    _symbolCount = symbols.Sum(kv => kv.Value.Count);
                    _files = files;
                }
                Changed?.Invoke(this, EventArgs.Empty);
                progress?.Report($"Indexed {_symbolCount} symbols in {files.Count} files.");
                fraction?.Report(1.0);
                return (_symbolCount, files.Count);
            }
            catch (OperationCanceledException) { progress?.Report("Indexing cancelled."); return SnapshotCounts(); }
            catch (Exception ex) { progress?.Report($"Indexing failed: {ex.Message}"); return SnapshotCounts(); }
            finally { IsIndexing = false; }
        }

        private (int Symbols, int Files) SnapshotCounts()
        {
            lock (_lock) return (_symbolCount, _files.Count);
        }

        private sealed class ScanResult
        {
            public Dictionary<string, List<WorkspaceSymbol>> Symbols { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public List<string> Files { get; init; } = new();
        }

        private static ScanResult ScanWorkspace(string root, HashSet<string> excludes, long maxBytes,
                                                IProgress<string>? progress, IProgress<double>? fraction, CancellationToken ct)
        {
            var result = new ScanResult();

            // Walk directories explicitly so an excluded folder is never entered.
            // EnumerateFiles with AllDirectories descends into node_modules and
            // .git first and filters afterwards, which is most of the walk cost
            // on a real repository.
            var files = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = stack.Pop();

                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        string name = Path.GetFileName(sub);
                        if (excludes.Contains(name)) continue;
                        stack.Push(sub);
                    }

                    foreach (var f in Directory.EnumerateFiles(dir))
                    {
                        if (!IndexableExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) continue;
                        files.Add(f);
                        if (files.Count >= 20000) break;
                    }
                }
                catch { }   // unreadable directory: skip it, keep walking

                if (files.Count >= 20000) break;
            }

            result.Files.AddRange(files);

            int n = 0;
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                n++;
                if (n % 500 == 0)
                {
                    progress?.Report($"Indexing… {n}/{files.Count} files");
                    fraction?.Report((double)n / files.Count);
                }
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Length > maxBytes || fi.Length == 0) continue;
                    var parsed = ParseFile(f);
                    if (parsed.Count > 0) result.Symbols[f] = parsed;
                }
                catch { }
            }

            return result;
        }

        public void Cancel() { try { _cts?.Cancel(); } catch { } }

        // ── Incremental update ────────────────────────────────────────────

        /// Re-parse one file and swap its symbols in.  Runs on the thread pool:
        /// the file watcher fires on a background thread and marshals to the UI
        /// thread, and reading a file from there is what a save used to cost.
        public void NotifyFileChanged(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            _ = Task.Run(() =>
            {
                try
                {
                    var excludes = ParseExcludes(SettingsService.GetString("indexing.excludes", ".git, bin, obj, node_modules, .vs, dist, build"));
                    if (!IsIndexable(path, excludes)) return;

                    bool removed;
                    if (!File.Exists(path))
                    {
                        // Deleted or renamed away: drop what it contributed.
                        lock (_lock) removed = RemoveFileLocked(path);
                        if (removed) Changed?.Invoke(this, EventArgs.Empty);
                        return;
                    }

                    var fresh = ParseFile(path);
                    lock (_lock)
                    {
                        RemoveFileLocked(path);
                        if (fresh.Count > 0)
                        {
                            _byFile[path] = fresh;
                            _symbolCount += fresh.Count;
                        }
                        if (!_files.Contains(path, StringComparer.OrdinalIgnoreCase)) _files.Add(path);
                    }
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                catch { }
            });
        }

        private bool RemoveFileLocked(string path)
        {
            if (!_byFile.TryGetValue(path, out var old)) return false;
            _symbolCount -= old.Count;
            _byFile.Remove(path);
            return true;
        }

        // ── Querying ──────────────────────────────────────────────────────

        /// Matches in place under the lock.  The previous version copied the
        /// whole symbol list and lower-cased every name on each keystroke, which
        /// is tens of thousands of allocations per character typed.
        public List<WorkspaceSymbol> Search(string query, int limit = 100)
        {
            var results = new List<WorkspaceSymbol>(Math.Min(limit, 128));
            string q = (query ?? "").Trim();

            lock (_lock)
            {
                if (q.Length == 0)
                {
                    foreach (var list in _byFile.Values)
                    {
                        foreach (var s in list)
                        {
                            results.Add(s);
                            if (results.Count >= limit) return results;
                        }
                    }
                    return results;
                }

                // Collect with the match position so ranking does not need a
                // second pass over the names.
                var scored = new List<(WorkspaceSymbol Symbol, int Position)>();
                foreach (var list in _byFile.Values)
                {
                    foreach (var s in list)
                    {
                        int at = s.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase);
                        if (at < 0) continue;
                        scored.Add((s, at));
                        // A generous cap keeps a one-character query from
                        // sorting the entire workspace.
                        if (scored.Count >= 4000) goto ranked;
                    }
                }

            ranked:
                scored.Sort((a, b) =>
                {
                    int c = a.Position.CompareTo(b.Position);
                    if (c != 0) return c;
                    c = a.Symbol.Name.Length.CompareTo(b.Symbol.Name.Length);
                    return c != 0 ? c : string.CompareOrdinal(a.Symbol.Name, b.Symbol.Name);
                });

                for (int i = 0; i < scored.Count && results.Count < limit; i++)
                    results.Add(scored[i].Symbol);
            }

            return results;
        }

        /// Indexable files from the last walk, filtered by a substring of the
        /// file name.  The quick-open picker uses this instead of enumerating
        /// the workspace from disk on every keystroke.
        public List<string> SearchFiles(string query, int limit = 100)
        {
            var results = new List<string>(Math.Min(limit, 128));
            string q = (query ?? "").Trim();

            lock (_lock)
            {
                if (q.Length == 0)
                {
                    for (int i = 0; i < _files.Count && results.Count < limit; i++) results.Add(_files[i]);
                    return results;
                }

                var scored = new List<(string Path, int Position)>();
                foreach (var f in _files)
                {
                    // Match on the file name, falling back to the full path so a
                    // folder name still finds its contents.
                    string name = Path.GetFileName(f);
                    int at = name.IndexOf(q, StringComparison.OrdinalIgnoreCase);
                    if (at < 0)
                    {
                        if (f.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        at = name.Length + 1;   // path-only matches rank last
                    }
                    scored.Add((f, at));
                    if (scored.Count >= 4000) break;
                }

                scored.Sort((a, b) =>
                {
                    int c = a.Position.CompareTo(b.Position);
                    if (c != 0) return c;
                    return string.CompareOrdinal(Path.GetFileName(a.Path), Path.GetFileName(b.Path));
                });

                for (int i = 0; i < scored.Count && results.Count < limit; i++)
                    results.Add(scored[i].Path);
            }

            return results;
        }

        /// True once a walk has produced a file list, so callers can tell an
        /// empty result from an index that has not run yet.
        public bool HasFileList { get { lock (_lock) return _files.Count > 0; } }

        // ── Helpers ───────────────────────────────────────────────────────

        private static HashSet<string> ParseExcludes(string raw)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in (raw ?? "").Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = p.Trim().Trim('.', '/', '\\', '*');
                if (t.Length > 0) set.Add(t);
            }
            // Always skipped, whatever the setting says.
            foreach (var d in new[] { ".git", ".hide", ".vs", "node_modules", "bin", "obj" }) set.Add(d);
            return set;
        }

        private static long ParseMaxFileSize(string raw)
        {
            try
            {
                raw = (raw ?? "1MB").Trim().ToUpperInvariant();
                if (raw.EndsWith("MB") && double.TryParse(raw[..^2].Trim(), out double mb)) return (long)(mb * 1024 * 1024);
                if (raw.EndsWith("KB") && double.TryParse(raw[..^2].Trim(), out double kb)) return (long)(kb * 1024);
                if (long.TryParse(raw, out long b)) return b;
            }
            catch { }
            return 1024 * 1024;
        }

        private static bool IsIndexable(string path, HashSet<string> excludes)
        {
            string ext = Path.GetExtension(path);
            if (!IndexableExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return false;
            string[] parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var p in parts)
                if (excludes.Contains(p)) return false;
            return true;
        }

        private static List<WorkspaceSymbol> ParseFile(string path)
        {
            var list = new List<WorkspaceSymbol>();
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch { return list; }
            if (lines.Length > 20000) return list;
            string container = "";
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length > 500) continue;
                var m = SymbolRegex.Match(line);
                if (!m.Success) continue;
                string? name = null; string kind = "function";
                if (m.Groups[1].Success && m.Groups[2].Success) { kind = m.Groups[1].Value.ToLowerInvariant(); name = m.Groups[2].Value; container = name; }
                else if (m.Groups[3].Success) { kind = "function"; name = m.Groups[3].Value; }
                else if (m.Groups[4].Success) { kind = "function"; name = m.Groups[4].Value; }
                else if (m.Groups[5].Success) { kind = "method"; name = m.Groups[5].Value; }
                if (string.IsNullOrWhiteSpace(name) || name!.Length > 120) continue;
                if (IsKeyword(name!)) continue;
                list.Add(new WorkspaceSymbol { Name = name!, Kind = kind, FilePath = path, Line = i, Character = line.IndexOf(name!, StringComparison.Ordinal), Container = container });
                if (list.Count > 2000) break;
            }
            return list;
        }

        private static bool IsKeyword(string name) => name is "if" or "for" or "while" or "switch" or "return" or "using" or "import" or "include";
    }
}
