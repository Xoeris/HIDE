using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HIDE.Lsp;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Find in Files with replace (ported from IDEWindow.Workspace.Search): match case / whole word / regex, include and exclude globs,
/// one result per match, replace one, replace all, dismiss. Files with unsaved edits are searched (and replaced) in memory.
/// </summary>
public partial class IDEWindow
{
    private const int MaxSearchResults = 2000;
    private const long MaxSearchFileBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".so", ".bin", ".dat", ".png", ".jpg", ".jpeg", ".gif", ".ico", ".bmp",
        ".zip", ".rar", ".7z", ".tar", ".gz", ".pdf", ".mp3", ".mp4", ".wav", ".ttf", ".otf", ".woff", ".woff2", ".obj", ".lib",
    };

    public ObservableCollection<SearchResultItem> SearchResults { get; } = new();
    private CancellationTokenSource? _searchCts;

    /// <summary>What the last search looked for, so replacing uses exactly the same matching as the results on screen.</summary>
    private sealed record SearchSpec(Regex Pattern, bool IsRegex, string Replacement, Regex? Include, Regex? Exclude);

    private SearchSpec? _lastSpec;

    private void InitSearch()
    {
        var l = LeftSidebarPart;
        l.SearchResultsList.ItemsSource = SearchResults;
        void Rerun() => _ = RunSearchDebouncedAsync();
        l.SearchInputBox.TextChanged += (_, _) => Rerun();
        l.SearchIncludeBox.TextChanged += (_, _) => Rerun();
        l.SearchExcludeBox.TextChanged += (_, _) => Rerun();
        foreach (var t in new[] { l.SearchCaseBtn, l.SearchWordBtn, l.SearchRegexBtn })
            t.IsCheckedChanged += (_, _) => Rerun();
        l.SearchReplaceToggle.IsCheckedChanged += (_, _) =>
        {
            bool on = l.SearchReplaceToggle.IsChecked == true;
            l.ReplaceRow.IsVisible = on;
            l.SearchReplaceToggle.Content = on ? "⌄" : "›";
            Rerun();                                     // the per-result Replace buttons appear or go away
        };
        l.SearchDetailsToggle.IsCheckedChanged += (_, _) => l.SearchDetailsRow.IsVisible = l.SearchDetailsToggle.IsChecked == true;
        l.SearchInputBox.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; Rerun(); } };
        l.ReplaceInputBox.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; _ = ReplaceAllAsync(); } };
        l.ReplaceAllBtn.Click += (_, _) => _ = ReplaceAllAsync();

        l.SearchResultsList.DoubleTapped += (_, e) =>
        {
            if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>() != null) return;
            if (l.SearchResultsList.SelectedItem is SearchResultItem r) GoToMatch(r);
        };
        l.SearchResultsList.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is not Button { DataContext: SearchResultItem r } b) return;
            e.Handled = true;
            if ((b.Tag as string) == "replace") _ = ReplaceOneAsync(r);
            else SearchResults.Remove(r);
            UpdateSearchSummary();
        });
    }

    /// <summary>Find in Files / Replace in Files: shows the panel, prefilled with the editor's single-line selection.</summary>
    private void ShowSearchPanel(bool replace)
    {
        var l = LeftSidebarPart;
        Run("Show Search");
        var sel = Ed?.Selection ?? (0, 0);
        if (sel.End > sel.Start && Ed != null)
        {
            string t = Doc.Substring(sel.Start, Math.Min(sel.End, Doc.Length) - sel.Start);
            if (t.Length <= 200 && !t.Contains('\n')) l.SearchInputBox.Text = t;
        }
        if (replace) l.SearchReplaceToggle.IsChecked = true;
        (replace && !string.IsNullOrEmpty(l.SearchInputBox.Text) ? l.ReplaceInputBox : l.SearchInputBox).Focus();
        l.SearchInputBox.SelectAll();
    }

    // ---- building the search --------------------------------------------------------------

    private SearchSpec? BuildSpec(out string? error)
    {
        var l = LeftSidebarPart;
        error = null;
        string q = l.SearchInputBox.Text ?? "";
        if (q.Length == 0) return null;
        bool isRegex = l.SearchRegexBtn.IsChecked == true, word = l.SearchWordBtn.IsChecked == true, cs = l.SearchCaseBtn.IsChecked == true;
        string body = isRegex ? q : Regex.Escape(q);
        if (word) body = @"\b(?:" + body + @")\b";
        try
        {
            var pat = new Regex(body, (cs ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            return new SearchSpec(pat, isRegex, l.ReplaceInputBox.Text ?? "", GlobsToRegex(l.SearchIncludeBox.Text), GlobsToRegex(l.SearchExcludeBox.Text));
        }
        catch (ArgumentException ex) { error = "Invalid regular expression: " + ex.Message; return null; }
    }

    /// <summary>Comma-separated globs (* ** ?) → one regex over the workspace-relative path with '/' separators. A pattern without a slash matches by name anywhere.</summary>
    private static Regex? GlobsToRegex(string? text)
    {
        var parts = (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        var alts = parts.Select(g =>
        {
            g = g.Replace('\\', '/').TrimStart('.', '/');
            if (g.EndsWith('/')) g += "**";
            var sb = new StringBuilder();
            for (int i = 0; i < g.Length; i++)
            {
                if (g[i] == '*') { if (i + 1 < g.Length && g[i + 1] == '*') { sb.Append(".*"); i++; if (i + 1 < g.Length && g[i + 1] == '/') i++; } else sb.Append("[^/]*"); }
                else if (g[i] == '?') sb.Append("[^/]");
                else sb.Append(Regex.Escape(g[i].ToString()));
            }
            return "(?:^|/)" + sb + (g.Contains('/') ? "(?:/.*)?$" : "$");
        });
        try { return new Regex(string.Join("|", alts), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); } catch { return null; }
    }

    // ---- running it ------------------------------------------------------------------------

    private async Task RunSearchDebouncedAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var l = LeftSidebarPart;
        string? root = _workspacePath;
        var spec = BuildSpec(out string? err);
        bool canReplace = l.SearchReplaceToggle.IsChecked == true;

        SearchResults.Clear();
        _lastSpec = spec;
        if (err != null) { l.SearchSummaryText.Text = err; return; }
        if (spec == null) { l.SearchSummaryText.Text = ""; return; }
        if (root == null) { l.SearchSummaryText.Text = "Open a folder to search its files."; return; }

        // Files with unsaved edits are searched as they are in the editor, not as they are on disk.
        var unsaved = OpenDocuments.Where(d => d.IsDirty && !string.IsNullOrEmpty(d.FilePath) && d.ViewerKind == null)
            .ToDictionary(d => d.FilePath, d => ReferenceEquals(d, _activeDoc) && _editor != null ? _editor.Text : d.Content, StringComparer.OrdinalIgnoreCase);

        try
        {
            await Task.Delay(250, cts.Token);
            l.SearchSummaryText.Text = "Searching…";
            var roots = _workspaceFolders.Count > 0 ? _workspaceFolders.ToList() : new List<string> { root };
            var (found, files, capped) = await Task.Run(() =>
            {
                var all = new List<SearchResultItem>(); int fileCount = 0; bool anyCapped = false;
                foreach (var r in roots)
                {
                    var (res, n, cap) = SearchFiles(r, spec, unsaved, canReplace, cts.Token);
                    if (roots.Count > 1) foreach (var item in res) item.LocationText = Path.GetFileName(r.TrimEnd('\\', '/')) + "/" + item.LocationText;
                    all.AddRange(res); fileCount += n; anyCapped |= cap;
                    if (all.Count >= MaxSearchResults) { anyCapped = true; break; }
                }
                return (all, fileCount, anyCapped);
            }, cts.Token);
            if (cts.IsCancellationRequested) return;
            foreach (var r in found) SearchResults.Add(r);
            _searchFiles = files; _searchCapped = capped;
            UpdateSearchSummary();
        }
        catch (OperationCanceledException) { }
        catch (RegexMatchTimeoutException) { l.SearchSummaryText.Text = "The pattern took too long to evaluate."; }
    }

    private int _searchFiles;
    private bool _searchCapped;

    private void UpdateSearchSummary()
    {
        int files = SearchResults.Select(r => r.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        LeftSidebarPart.SearchSummaryText.Text = SearchResults.Count == 0 ? "No results found."
            : $"{SearchResults.Count}{(_searchCapped ? "+" : "")} result{(SearchResults.Count == 1 ? "" : "s")} in {files} file{(files == 1 ? "" : "s")}";
    }

    private static (List<SearchResultItem> Results, int Files, bool Capped) SearchFiles(string root, SearchSpec spec, Dictionary<string, string> unsaved, bool canReplace, CancellationToken token)
    {
        var results = new List<SearchResultItem>();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(root);
        bool capped = false;
        while (stack.Count > 0 && !capped)
        {
            token.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            try
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    var n = Path.GetFileName(d);
                    if (!IsIgnoredName(n) && !n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) stack.Push(d);
                }
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    if (capped) break;
                    if (BinaryExtensions.Contains(Path.GetExtension(f))) continue;
                    string rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    if (spec.Include != null && !spec.Include.IsMatch(rel)) continue;
                    if (spec.Exclude != null && spec.Exclude.IsMatch(rel)) continue;
                    try
                    {
                        IEnumerable<string> lines;
                        if (unsaved.TryGetValue(f, out var mem)) lines = mem.Split('\n');
                        else
                        {
                            if (new FileInfo(f).Length > MaxSearchFileBytes) continue;
                            lines = File.ReadLines(f);
                        }
                        int lineNo = 0;
                        foreach (var raw in lines)
                        {
                            token.ThrowIfCancellationRequested();
                            lineNo++;
                            string line = raw.TrimEnd('\r');
                            if (line.Contains('\0')) break;                 // binary file
                            foreach (Match m in spec.Pattern.Matches(line))
                            {
                                if (m.Length == 0) continue;
                                string shown = line.Trim();
                                results.Add(new SearchResultItem
                                {
                                    FileName = Path.GetFileName(f),
                                    LineText = shown.Length > 160 ? shown.Substring(0, 160) : shown,
                                    LocationText = $"{rel}:{lineNo}",
                                    FilePath = f, LineNumber = lineNo, Column = m.Index, MatchLength = m.Length, CanReplace = canReplace,
                                });
                                files.Add(f);
                                if (results.Count >= MaxSearchResults) { capped = true; break; }
                            }
                            if (capped) break;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (RegexMatchTimeoutException) { throw; }
                    catch { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (RegexMatchTimeoutException) { throw; }
            catch { }
        }
        return (results, files.Count, capped);
    }

    // ---- opening a result ---------------------------------------------------------------------

    private void GoToMatch(SearchResultItem r)
    {
        OpenDocument(r.FilePath, preview: false);
        Dispatcher.UIThread.Post(() =>
        {
            if (Ed == null) return;
            int offset = new LspPositionMapper(Ed.Text).ToOffset(new LspPosition(r.LineNumber - 1, r.Column));
            Ed.Selection = (offset, offset + r.MatchLength);
            Ed.ScrollToLine(Math.Max(0, r.LineNumber - 4));
            Ed.FocusEditor();
        }, DispatcherPriority.Loaded);
    }

    // ---- replacing -------------------------------------------------------------------------------

    private string ReplacementFor(SearchSpec spec, Match m) => spec.IsRegex ? m.Result(spec.Replacement) : spec.Replacement;

    /// <summary>Applies the given matches (all in one file) to its text, last one first so earlier offsets stay valid. Returns the new text and how many were applied.</summary>
    private (string Text, int Applied) ApplyMatches(string text, IEnumerable<SearchResultItem> items, SearchSpec spec)
    {
        // Offsets of each line start, so a (line, column) result maps to an absolute position whatever the line endings are.
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        int applied = 0;
        foreach (var r in items.OrderByDescending(r => r.LineNumber).ThenByDescending(r => r.Column))
        {
            if (r.LineNumber - 1 >= starts.Count) continue;
            int ls = starts[r.LineNumber - 1];
            int le = r.LineNumber < starts.Count ? starts[r.LineNumber] - 1 : text.Length;
            if (le > ls && le <= text.Length && le > 0 && text[le - 1] == '\r') le--;
            string line = text.Substring(ls, le - ls);
            var m = spec.Pattern.Match(line, Math.Min(r.Column, line.Length));
            if (!m.Success || m.Index != r.Column || m.Length != r.MatchLength) continue;      // the file changed since the search
            text = text.Substring(0, ls + m.Index) + ReplacementFor(spec, m) + text.Substring(ls + m.Index + m.Length);
            applied++;
        }
        return (text, applied);
    }

    private static string ReadKeepingEncoding(string path, out Encoding enc)
    {
        var head = new byte[3];
        using (var fs = File.OpenRead(path)) fs.ReadExactly(head, 0, (int)Math.Min(3, fs.Length));
        bool bom = head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        string t = reader.ReadToEnd();
        // Written back the way it was read: a UTF-8 file keeps (or stays without) its BOM, UTF-16 files keep theirs.
        enc = reader.CurrentEncoding is UTF8Encoding ? new UTF8Encoding(bom) : reader.CurrentEncoding;
        return t;
    }

    /// <summary>Replaces the given matches in one file: in memory for an open file with unsaved edits, on disk otherwise.</summary>
    private int ReplaceInFile(string path, List<SearchResultItem> items, SearchSpec spec)
    {
        var doc = OpenDocuments.FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase) && d.ViewerKind == null);
        bool active = doc != null && ReferenceEquals(doc, _activeDoc) && _editor != null;
        if (doc != null && doc.IsDirty)
        {
            string current = active ? _editor!.Text : doc.Content;
            var (t, n) = ApplyMatches(current, items, spec);
            if (n > 0)
            {
                doc.Content = t;
                if (active) { _suppressEditorEvents = true; _editor!.Text = t; _suppressEditorEvents = false; }
            }
            return n;
        }

        string text = ReadKeepingEncoding(path, out var enc);
        var (newText, applied) = ApplyMatches(text, items, spec);
        if (applied == 0) return 0;
        File.WriteAllText(path, newText, enc);
        if (doc != null)
        {
            doc.Content = newText; doc.SavedContent = newText; doc.IsDirty = false;
            if (active) { _suppressEditorEvents = true; _editor!.Text = newText; _suppressEditorEvents = false; }
        }
        return applied;
    }

    private async Task ReplaceOneAsync(SearchResultItem r)
    {
        var spec = _lastSpec is { } last ? last with { Replacement = LeftSidebarPart.ReplaceInputBox.Text ?? "" } : null;   // the replace box may have changed since the search
        if (spec == null) return;
        int n = 0;
        try { n = ReplaceInFile(r.FilePath, new List<SearchResultItem> { r }, spec); }
        catch (Exception ex) { StatusText.Text = "Replace failed: " + ex.Message; return; }
        StatusText.Text = n == 0 ? "That match has changed — search again." : "Replaced 1 occurrence.";
        await RunSearchDebouncedAsync();
    }

    private async Task ReplaceAllAsync()
    {
        var spec = _lastSpec is { } last ? last with { Replacement = LeftSidebarPart.ReplaceInputBox.Text ?? "" } : null;   // the replace box may have changed since the search
        if (spec == null || SearchResults.Count == 0) { StatusText.Text = "Nothing to replace."; return; }
        var byFile = SearchResults.GroupBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
        string with = string.IsNullOrEmpty(spec.Replacement) ? "nothing" : $"'{spec.Replacement}'";
        if (!await ConfirmAsync($"Replace {SearchResults.Count} occurrence{(SearchResults.Count == 1 ? "" : "s")} in {byFile.Count} file{(byFile.Count == 1 ? "" : "s")} with {with}? This cannot be undone.", "Replace All", "Replace")) return;

        int total = 0, failed = 0;
        foreach (var g in byFile)
        {
            try { total += ReplaceInFile(g.Key, g.ToList(), spec); }
            catch { failed++; }
        }
        StatusText.Text = $"Replaced {total} occurrence{(total == 1 ? "" : "s")}{(failed > 0 ? $" ({failed} file{(failed == 1 ? "" : "s")} failed)" : "")}.";
        await RunSearchDebouncedAsync();
    }
}
