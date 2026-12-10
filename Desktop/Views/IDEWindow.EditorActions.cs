using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using HIDE.Editor;

namespace HIDE.Views;

/// <summary>
/// Editing commands behind the Edit / Selection / Go menus (ported from IDEWindow.Menu.Selection, Menu.EditBasic, Menu.Advanced and
/// Menu.Navigation). The native editor owns the carets and multi-cursor; everything else is done on the text through the editor surface,
/// inside one undo group so a single Ctrl+Z reverts a whole command. Also holds auto-indent and Tab handling, which the native view lacks.
/// </summary>
public partial class IDEWindow
{
    /// <summary>The editor that has focus: the split's second pane when it is focused, otherwise the main one.</summary>
    private Editor.IEditorSurface? Ed => IsSplit && _secondaryFocused && _editor2 != null ? _editor2 : _editor;

    private readonly Stack<(int Start, int End)> _selectionHistory = new();
    private readonly Dictionary<string, SortedSet<int>> _bookmarks = new(StringComparer.OrdinalIgnoreCase);

    private void InitEditorActions()
    {
        void Add(string title, string category, Action run) => _commands.Add(new Cmd(title, category, run));
        void Native(Action<NativeEditorHost> a) { if (Ed is NativeEditorHost n) a(n); else StatusText.Text = "Multi-cursor needs the native editor."; }

        var actions = new (string Header, string Category, Action Run)[]
        {
            ("Toggle Line Comment", "Edit", ToggleLineComment), ("Toggle Block Comment", "Edit", ToggleBlockComment),
            ("Expand Selection", "Selection", ExpandSelection), ("Shrink Selection", "Selection", ShrinkSelection),
            ("Copy Line Up", "Selection", () => CopyLines(-1)), ("Copy Line Down", "Selection", () => CopyLines(1)),
            ("Move Line Up", "Selection", () => MoveLines(-1)), ("Move Line Down", "Selection", () => MoveLines(1)),
            ("Duplicate Selection", "Selection", DuplicateSelection),
            ("Add Cursor Above", "Selection", () => Native(n => n.AddCursorAbove())),
            ("Add Cursor Below", "Selection", () => Native(n => n.AddCursorBelow())),
            ("Add Cursors to Line Ends", "Selection", () => Native(n => n.AddCursorsToLineEnds())),
            ("Add Next Occurrence", "Selection", () => Native(n => n.AddNextOccurrence())),
            ("Add Previous Occurrence", "Selection", () => Native(n => n.AddPreviousOccurrence())),
            ("Select All Occurrences", "Selection", () => Native(n => n.SelectAllOccurrences())),
            ("Switch to Ctrl+Click for Multi-Cursor", "Selection", () => Native(n => { n.MultiCursorUsesCtrl = !n.MultiCursorUsesCtrl; StatusText.Text = n.MultiCursorUsesCtrl ? "Multi-cursor: Ctrl+Click" : "Multi-cursor: Alt+Click"; })),
            ("Column Selection Mode", "Selection", () => Native(n => { n.ColumnSelection = !n.ColumnSelection; StatusText.Text = n.ColumnSelection ? "Column selection on" : "Column selection off"; })),
            ("Go to Line/Column...", "Go", () => _ = GoToLineAsync()), ("Go to Bracket", "Go", GoToBracket),
            ("Back", "Go", () => NavigateHistory(-1)), ("Forward", "Go", () => NavigateHistory(1)),
            ("Last Edit Location", "Go", GoToLastEdit),
            ("Delete", "Edit", () => ReplaceSelection(_ => "")), ("Toggle Case", "Edit", ToggleCase),
            ("Join Lines", "Edit", JoinLines), ("Sort Lines", "Edit", () => TransformLines(l => l.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList())),
            ("Reverse Lines", "Edit", () => TransformLines(l => { l.Reverse(); return l; })), ("Transpose", "Edit", Transpose),
            ("Indent Selection", "Edit", () => IndentLines(false)), ("Unindent Line or Selection", "Edit", () => IndentLines(true)),
            ("Convert Indents", "Edit", ConvertIndents),
            ("Encode XML/HTML Special Characters", "Edit", () => ReplaceSelection(t => System.Net.WebUtility.HtmlEncode(t))),
            ("Encode XML", "Edit", () => ReplaceSelection(t => System.Security.SecurityElement.Escape(t) ?? t)),
            ("Encode HTML", "Edit", () => ReplaceSelection(t => System.Net.WebUtility.HtmlEncode(t))),
            ("Decode HTML", "Edit", () => ReplaceSelection(t => System.Net.WebUtility.HtmlDecode(t))),
            ("Toggle Bookmark", "Go", ToggleBookmark), ("Next Bookmark", "Go", () => JumpBookmark(1)), ("Previous Bookmark", "Go", () => JumpBookmark(-1)),
            ("Toggle Fold", "Edit", () => FoldCmd(n => n.ToggleFold(CaretLine()))),
            ("Fold", "Edit", () => FoldCmd(n => n.FoldAtCaret(true))), ("Unfold", "Edit", () => FoldCmd(n => n.FoldAtCaret(false))),
            ("Fold All", "Edit", () => FoldCmd(n => n.FoldAll(true))), ("Unfold All", "Edit", () => FoldCmd(n => n.FoldAll(false))),
            ("Fold Level 1", "Edit", () => FoldCmd(n => n.FoldLevel(1))), ("Fold Level 2", "Edit", () => FoldCmd(n => n.FoldLevel(2))),
            ("Fold Level 3", "Edit", () => FoldCmd(n => n.FoldLevel(3))),
            ("Reformat Code", "Edit", LspFormatDocument), ("Auto-Indent Lines", "Edit", AutoIndentLines),
        };
        foreach (var a in actions) if (!_commands.Any(c => c.Title == a.Header)) Add(a.Header, a.Category, a.Run);

        // Menu items have no names, so they are matched by their text (a plain string or the first TextBlock of a grid header).
        var bound = new HashSet<string>();
        foreach (var mi in TitleBarPart.GetLogicalDescendants().OfType<MenuItem>())
        {
            string? h = MenuHeaderText(mi);
            if (h == null || !bound.Add(h)) continue;
            var a = actions.FirstOrDefault(x => x.Header == h);
            if (a.Run != null) mi.Click += (_, _) => a.Run();
        }
    }

    private void FoldCmd(Action<NativeEditorHost> a)
    {
        if (Ed is not NativeEditorHost n) { StatusText.Text = "Folding needs the native editor."; return; }
        a(n);
        if (n.FoldRegionCount == 0) StatusText.Text = "Nothing to fold here.";
        n.FocusEditor();
    }

    private static string? MenuHeaderText(MenuItem mi) => mi.Header switch
    {
        string s => s,
        Avalonia.Controls.Panel p => p.Children.OfType<TextBlock>().FirstOrDefault()?.Text,
        _ => null,
    };

    // ---- text plumbing ---------------------------------------------------------------

    private string Doc => Ed?.Text ?? "";

    private static int LineStart(string t, int i) { while (i > 0 && t[i - 1] != '\n') i--; return i; }
    private static int LineEnd(string t, int i) { while (i < t.Length && t[i] != '\n') i++; return i; }

    /// <summary>Start of the first and end of the last line touched by the selection (a selection ending at a line start excludes that line).</summary>
    private (int Start, int End) SelectedLineRange(string t, (int Start, int End) sel)
    {
        int end = sel.End > sel.Start && sel.End > 0 && t[sel.End - 1] == '\n' ? sel.End - 1 : sel.End;
        return (LineStart(t, sel.Start), LineEnd(t, end));
    }

    /// <summary>Replaces [start,end) and leaves the given selection, as one undo step.</summary>
    private void Edit(int start, int end, string text, int selStart, int selEnd)
    {
        if (Ed == null) return;
        Ed.BeginUndoGroup();
        Ed.Selection = (start, end);
        if (text.Length == 0 && Ed is NativeEditorHost nh) { if (start != end) nh.DeleteSelection(); } else Ed.InsertText(text);
        Ed.Selection = (selStart, selEnd);
        Ed.EndUndoGroup();
        Ed.FocusEditor();
    }

    private void ReplaceSelection(Func<string, string> map)
    {
        if (Ed == null) return;
        var (s, e) = Ed.Selection; string t = Doc;
        if (s == e) { if (map("x") != "") return; if (s < t.Length) Edit(s, s + 1, "", s, s); return; }   // Delete with nothing selected removes the next character
        string r = map(t.Substring(s, e - s));
        Edit(s, e, r, s, s + r.Length);
    }

    private void TransformLines(Func<List<string>, List<string>> map)
    {
        if (Ed == null) return;
        string t = Doc; var sel = Ed.Selection;
        var (a, b) = sel.Start == sel.End ? (0, t.Length) : SelectedLineRange(t, sel);
        var lines = t.Substring(a, b - a).Split('\n').ToList();
        string r = string.Join("\n", map(lines));
        Edit(a, b, r, a, a + r.Length);
    }

    // ---- comments --------------------------------------------------------------------

    private (string Line, string? BlockOpen, string? BlockClose) CommentSyntax()
    {
        string ext = Path.GetExtension(SaveTarget()?.FilePath ?? "").ToLowerInvariant();
        return ext switch
        {
            ".py" or ".rb" or ".sh" or ".yml" or ".yaml" or ".toml" or ".ps1" or ".r" or ".pl" or ".ini" or ".conf" or ".dockerfile" => ("#", null, null),
            ".sql" or ".lua" or ".hs" => ("--", "/*", "*/"),
            ".html" or ".htm" or ".xml" or ".xaml" or ".axaml" or ".svg" or ".md" => ("", "<!--", "-->"),
            ".css" or ".scss" or ".less" => ("", "/*", "*/"),
            ".bat" or ".cmd" => ("REM", null, null),
            ".vb" => ("'", null, null),
            ".lisp" or ".clj" => (";", null, null),
            _ => ("//", "/*", "*/"),
        };
    }

    private void ToggleLineComment()
    {
        if (Ed == null) return;
        var (tok, open, close) = CommentSyntax();
        if (tok == "" && open != null) { ToggleBlockComment(); return; }   // languages with only block comments
        string t = Doc; var (a, b) = SelectedLineRange(t, Ed.Selection);
        var lines = t.Substring(a, b - a).Split('\n');
        bool allCommented = lines.Where(l => l.Trim().Length > 0).All(l => l.TrimStart().StartsWith(tok));
        int indent = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        var outp = lines.Select(l =>
        {
            if (l.Trim().Length == 0) return l;
            if (allCommented)
            {
                int i = l.IndexOf(tok, StringComparison.Ordinal);
                int len = tok.Length + (i + tok.Length < l.Length && l[i + tok.Length] == ' ' ? 1 : 0);
                return l.Remove(i, len);
            }
            return l.Insert(indent, tok + " ");
        });
        string r = string.Join("\n", outp);
        Edit(a, b, r, a, a + r.Length);
    }

    private void ToggleBlockComment()
    {
        if (Ed == null) return;
        var (_, open, close) = CommentSyntax();
        if (open == null || close == null) { ToggleLineComment(); return; }
        string t = Doc; var (s, e) = Ed.Selection;
        if (s == e) { (s, e) = (LineStart(t, s), LineEnd(t, s)); }
        string sel = t.Substring(s, e - s);
        string r = sel.StartsWith(open) && sel.EndsWith(close) && sel.Length >= open.Length + close.Length
            ? sel.Substring(open.Length, sel.Length - open.Length - close.Length).Trim()
            : open + " " + sel + " " + close;
        Edit(s, e, r, s, s + r.Length);
    }

    // ---- selection -------------------------------------------------------------------

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private void ExpandSelection()
    {
        if (Ed == null) return;
        string t = Doc; var (s, e) = Ed.Selection;
        _selectionHistory.Push((s, e));
        (int, int) next;
        int ws = s, we = e;
        while (ws > 0 && IsWordChar(t[ws - 1])) ws--;
        while (we < t.Length && IsWordChar(t[we])) we++;
        int ls = LineStart(t, s), le = LineEnd(t, e);
        if (ws < s || we > e) next = (ws, we);                       // grow to the word
        else if (ls < s || le > e) next = (ls, le);                  // then the line
        else
        {
            // then out to the enclosing bracket pair, and finally the whole document
            int depth = 0, from = s - 1; int open = -1;
            for (; from >= 0; from--)
            {
                char c = t[from];
                if (c is ')' or ']' or '}') depth++;
                else if (c is '(' or '[' or '{') { if (depth == 0) { open = from; break; } depth--; }
            }
            int close = open >= 0 ? MatchingBracket(t, open) : -1;
            next = open >= 0 && close >= e && (open + 1 < s || close > e) ? (open + 1, close) : open >= 0 && close >= e && open < s ? (open, close + 1) : (0, t.Length);
        }
        Ed.Selection = next;
    }

    private void ShrinkSelection()
    {
        if (Ed == null || _selectionHistory.Count == 0) return;
        Ed.Selection = _selectionHistory.Pop();
    }

    private void ToggleCase()
    {
        if (Ed == null) return;
        var (s, e) = Ed.Selection; string t = Doc;
        if (s == e) { e = Math.Min(t.Length, s + 1); if (s == e) return; }
        string sel = t.Substring(s, e - s);
        string r = sel == sel.ToUpperInvariant() ? sel.ToLowerInvariant() : sel.ToUpperInvariant();
        Edit(s, e, r, s, e);
    }

    private void JoinLines()
    {
        if (Ed == null) return;
        string t = Doc; var (s, e) = Ed.Selection;
        int a = LineStart(t, s), b = e == s ? LineEnd(t, LineEnd(t, s) + 1 <= t.Length ? Math.Min(t.Length, LineEnd(t, s) + 1) : s) : LineEnd(t, e);
        var lines = t.Substring(a, b - a).Split('\n');
        if (lines.Length < 2) return;
        string r = string.Join(" ", lines.Select((l, i) => i == 0 ? l.TrimEnd() : l.Trim()).Where(l => l.Length > 0));
        Edit(a, b, r, a, a + r.Length);
    }

    private void Transpose()
    {
        if (Ed == null) return;
        string t = Doc; int c = Ed.Selection.End;
        if (t.Length < 2) return;
        if (c >= t.Length || t[c] == '\n') c--;
        if (c <= 0 || t[c - 1] == '\n') return;
        Edit(c - 1, c + 1, new string(new[] { t[c], t[c - 1] }), c + 1, c + 1);
    }

    private void IndentLines(bool unindent)
    {
        if (Ed == null) return;
        string t = Doc; var (a, b) = SelectedLineRange(t, Ed.Selection);
        int size = HIDE.Services.SettingsService.GetInt("editor.tabSize", 4);
        string unit = new(' ', size);
        var lines = t.Substring(a, b - a).Split('\n').Select(l =>
        {
            if (!unindent) return l.Length == 0 ? l : unit + l;
            if (l.StartsWith('\t')) return l.Substring(1);
            int n = 0; while (n < size && n < l.Length && l[n] == ' ') n++;
            return l.Substring(n);
        });
        string r = string.Join("\n", lines);
        Edit(a, b, r, a, a + r.Length);
    }

    private void ConvertIndents()
    {
        if (Ed == null) return;
        int size = HIDE.Services.SettingsService.GetInt("editor.tabSize", 4);
        string t = Doc;
        bool hasTabs = t.Split('\n').Any(l => l.StartsWith('\t'));
        var lines = t.Split('\n').Select(l =>
        {
            int n = 0; while (n < l.Length && (l[n] == '\t' || l[n] == ' ')) n++;
            string lead = l.Substring(0, n), rest = l.Substring(n);
            if (hasTabs) return lead.Replace("\t", new string(' ', size)) + rest;       // tabs -> spaces
            return new string('\t', lead.Length / size) + new string(' ', lead.Length % size) + rest;   // spaces -> tabs
        });
        string r = string.Join("\n", lines);
        int caret = Math.Min(Ed.Selection.End, r.Length);
        Edit(0, t.Length, r, caret, caret);
    }

    private void AutoIndentLines()
    {
        if (Ed == null) return;
        string t = Doc; var (a, b) = SelectedLineRange(t, Ed.Selection);
        int size = HIDE.Services.SettingsService.GetInt("editor.tabSize", 4);
        int level = 0;
        var before = t.Substring(0, a);
        foreach (char c in before) { if (c is '{' or '(' or '[') level++; else if (c is '}' or ')' or ']') level = Math.Max(0, level - 1); }
        var outp = new List<string>();
        foreach (var line in t.Substring(a, b - a).Split('\n'))
        {
            string trimmed = line.Trim();
            int lead = trimmed.Length > 0 && trimmed[0] is '}' or ')' or ']' ? Math.Max(0, level - 1) : level;
            outp.Add(trimmed.Length == 0 ? "" : new string(' ', lead * size) + trimmed);
            foreach (char c in trimmed) { if (c is '{' or '(' or '[') level++; else if (c is '}' or ')' or ']') level = Math.Max(0, level - 1); }
        }
        string r = string.Join("\n", outp);
        Edit(a, b, r, a, a + r.Length);
    }

    // ---- lines -----------------------------------------------------------------------

    private void CopyLines(int dir)
    {
        if (Ed == null) return;
        string t = Doc; var sel = Ed.Selection; var (a, b) = SelectedLineRange(t, sel);
        string block = t.Substring(a, b - a);
        // Down: the copy goes below and the selection follows it. Up: the copy goes above and the selection stays on the original.
        if (dir > 0) Edit(b, b, "\n" + block, sel.Start + block.Length + 1, sel.End + block.Length + 1);
        else Edit(a, a, block + "\n", sel.Start, sel.End);
    }

    private void MoveLines(int dir)
    {
        if (Ed == null) return;
        string t = Doc; var sel = Ed.Selection; var (a, b) = SelectedLineRange(t, sel);
        if (dir < 0)
        {
            if (a == 0) return;
            int pa = LineStart(t, a - 1);
            string prev = t.Substring(pa, a - 1 - pa), block = t.Substring(a, b - a);
            Edit(pa, b, block + "\n" + prev, sel.Start - (prev.Length + 1), sel.End - (prev.Length + 1));
        }
        else
        {
            if (b >= t.Length) return;
            int nb = LineEnd(t, b + 1);
            string next = t.Substring(b + 1, nb - b - 1), block = t.Substring(a, b - a);
            Edit(a, nb, next + "\n" + block, sel.Start + next.Length + 1, sel.End + next.Length + 1);
        }
    }

    private void DuplicateSelection()
    {
        if (Ed == null) return;
        var (s, e) = Ed.Selection;
        if (s == e) { CopyLines(1); return; }
        string sel = Doc.Substring(s, e - s);
        Edit(e, e, sel, e, e + sel.Length);
    }

    // ---- navigation ------------------------------------------------------------------

    private static int MatchingBracket(string t, int at)
    {
        char c = t[at];
        string opens = "([{", closes = ")]}";
        int oi = opens.IndexOf(c), ci = closes.IndexOf(c);
        if (oi < 0 && ci < 0) return -1;
        char other = oi >= 0 ? closes[oi] : opens[ci];
        int step = oi >= 0 ? 1 : -1, depth = 0;
        for (int i = at; i >= 0 && i < t.Length; i += step)
        {
            if (t[i] == c) depth++;
            else if (t[i] == other && --depth == 0) return i;
        }
        return -1;
    }

    private void GoToBracket()
    {
        if (Ed == null) return;
        string t = Doc; int c = Ed.Selection.End;
        foreach (int at in new[] { c, c - 1 })
        {
            if (at < 0 || at >= t.Length) continue;
            int m = MatchingBracket(t, at);
            if (m >= 0) { Ed.Selection = (m, m); Ed.FocusEditor(); return; }
        }
        StatusText.Text = "No matching bracket.";
    }

    private async Task GoToLineAsync()
    {
        if (Ed == null) return;
        string t = Doc;
        int lines = t.Count(c => c == '\n') + 1;
        string? input = await PromptAsync("Go to Line/Column", $"Line[:column] (1 - {lines}):", "");
        if (string.IsNullOrWhiteSpace(input)) return;
        var parts = input.Split(':', ',');
        if (!int.TryParse(parts[0].Trim(), out int line)) return;
        int col = parts.Length > 1 && int.TryParse(parts[1].Trim(), out int cc) ? cc : 1;
        MoveCaretTo(Math.Clamp(line, 1, lines) - 1, Math.Max(1, col) - 1);
    }

    private void MoveCaretTo(int line, int col)
    {
        if (Ed == null) return;
        string t = Doc; int pos = 0;
        for (int i = 0; i < line && pos < t.Length; i++) { int nl = t.IndexOf('\n', pos); if (nl < 0) break; pos = nl + 1; }
        pos = Math.Min(LineEnd(t, pos), pos + col);
        Ed.Selection = (pos, pos);
        Ed.ScrollToLine(Math.Max(0, line - 5));
        Ed.FocusEditor();
    }

    // Back / Forward history: a location is recorded when the caret jumps more than a few lines (a click, a search hit, go-to-definition).
    private readonly List<(string Path, int Line, int Col)> _navBack = new(), _navForward = new();
    private (string Path, int Line, int Col)? _lastCaret, _lastEdit;
    private bool _navigating;

    private void TrackCaretForHistory(int line, int col)
    {
        string path = SaveTarget()?.FilePath ?? "";
        if (!_navigating && _lastCaret is { } prev && (prev.Path != path || Math.Abs(prev.Line - line) > 5))
        {
            _navBack.Add(prev); _navForward.Clear();
            if (_navBack.Count > 100) _navBack.RemoveAt(0);
        }
        _lastCaret = (path, line, col);
    }

    private void TrackEditLocation()
    {
        if (_activeDoc == null || Ed == null) return;
        string t = Doc; int c = Math.Min(Ed.Selection.End, t.Length);
        int line = t.Take(c).Count(ch => ch == '\n');
        _lastEdit = (_activeDoc.FilePath, line, c - LineStart(t, c));
    }

    private void NavigateHistory(int dir)
    {
        var from = dir < 0 ? _navBack : _navForward; var to = dir < 0 ? _navForward : _navBack;
        if (from.Count == 0) { StatusText.Text = dir < 0 ? "Nothing to go back to." : "Nothing to go forward to."; return; }
        var target = from[^1]; from.RemoveAt(from.Count - 1);
        if (_lastCaret is { } cur) to.Add(cur);
        _ = GoToLocationAsync(target);
    }

    private void GoToLastEdit() { if (_lastEdit is { } l) _ = GoToLocationAsync(l); else StatusText.Text = "No edits yet."; }

    private async Task GoToLocationAsync((string Path, int Line, int Col) loc)
    {
        _navigating = true;
        try
        {
            if (SaveTarget()?.FilePath != loc.Path && loc.Path.Length > 0) { OpenDocument(loc.Path, false); await Task.Delay(120); }
            MoveCaretTo(loc.Line, loc.Col);
        }
        finally { _navigating = false; }
    }

    // ---- bookmarks -------------------------------------------------------------------

    private SortedSet<int> Marks() => _bookmarks.TryGetValue(SaveTarget()?.FilePath ?? "", out var s) ? s : _bookmarks[SaveTarget()?.FilePath ?? ""] = new();

    private int CaretLine() { string t = Doc; int c = Math.Min(Ed?.Selection.End ?? 0, t.Length); return t.Take(c).Count(ch => ch == '\n'); }

    private void ToggleBookmark()
    {
        if (Ed == null) return;
        int l = CaretLine(); var m = Marks();
        StatusText.Text = m.Remove(l) ? $"Bookmark removed (line {l + 1})" : m.Add(l) ? $"Bookmark set (line {l + 1})" : "";
    }

    private void JumpBookmark(int dir)
    {
        var m = Marks();
        if (m.Count == 0) { StatusText.Text = "No bookmarks."; return; }
        int l = CaretLine();
        int target = dir > 0 ? m.FirstOrDefault(x => x > l, m.Min) : m.LastOrDefault(x => x < l, m.Max);
        MoveCaretTo(target, 0);
    }

    // ---- typing: auto-indent and Tab ---------------------------------------------------

    /// <summary>Enter keeps the current line's indent (one level deeper after an opening bracket, and a lone closing bracket drops to its own line). Tab / Shift+Tab indent a multi-line selection.</summary>
    private bool HandleEditorTyping(int vk, bool shift, bool ctrl, bool alt)
    {
        if (Ed == null || ctrl || alt) return false;
        string t = Doc; var (s, e) = Ed.Selection;
        if (HIDE.Services.SettingsService.GetBool("editor.autoClosingBrackets", true) && HandleAutoClose(vk, shift, t, s, e)) return true;
        if (vk == 0x0D && !shift)
        {
            int ls = LineStart(t, s);
            string line = t.Substring(ls, s - ls);
            string indent = new(line.TakeWhile(c => c == ' ' || c == '\t').ToArray());
            string unit = HIDE.Services.SettingsService.GetBool("editor.insertSpaces", true) ? new string(' ', HIDE.Services.SettingsService.GetInt("editor.tabSize", 4)) : "\t";
            char before = line.TrimEnd().Length > 0 ? line.TrimEnd()[^1] : '\0';
            char after = e < t.Length ? t[e] : '\0';
            bool open = before is '{' or '(' or '[' || (before == ':' && Path.GetExtension(SaveTarget()?.FilePath ?? "") == ".py");
            if (open && after is '}' or ')' or ']')
            {
                string ins = "\n" + indent + unit + "\n" + indent;
                Edit(s, e, ins, s + 1 + indent.Length + unit.Length, s + 1 + indent.Length + unit.Length);
            }
            else
            {
                string ins = "\n" + indent + (open ? unit : "");
                Edit(s, e, ins, s + ins.Length, s + ins.Length);
            }
            return true;
        }
        if (vk == 0x09 && !shift && TryExpandTemplateAtCaret()) return true;
        if (vk == 0x09 && (s != e && t.Substring(s, e - s).Contains('\n') || shift))
        {
            IndentLines(shift);
            return true;
        }
        return false;
    }

    // ---- auto-closing brackets and quotes ------------------------------------------------

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int ToUnicode(uint vk, uint scan, byte[] state, [System.Runtime.InteropServices.Out, System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] StringBuilder buf, int size, uint flags);

    /// <summary>The character the key would type on the current keyboard layout, or NUL (flag 4 leaves dead-key state alone).</summary>
    private static char CharForKey(int vk, bool shift)
    {
        var state = new byte[256];
        if (shift) { state[0x10] = 0x80; state[0xA0] = 0x80; }
        var sb = new StringBuilder(4);
        return ToUnicode((uint)vk, 0, state, sb, sb.Capacity, 4) == 1 ? sb[0] : '\0';
    }

    private bool HandleAutoClose(int vk, bool shift, string t, int s, int e)
    {
        if (Ed == null) return false;
        if (vk == 0x08 && s == e && s > 0 && s < t.Length)            // Backspace inside an empty pair removes both halves
        {
            const string pairs = "()[]{}\"\"''``";
            for (int i = 0; i < pairs.Length; i += 2)
                if (t[s - 1] == pairs[i] && t[s] == pairs[i + 1]) { Edit(s - 1, s + 1, "", s - 1, s - 1); return true; }
            return false;
        }
        char ch = CharForKey(vk, shift);
        if (ch == '\0') return false;
        const string opens = "([{\"'`", closes = ")]}\"'`";
        int oi = opens.IndexOf(ch);
        char next = e < t.Length ? t[e] : '\0', prev = s > 0 ? t[s - 1] : '\0';
        bool quote = ch is '"' or '\'' or '`';

        if (s == e && closes.Contains(ch) && next == ch)               // typing the closing half of a pair steps over it
        { Ed.Selection = (s + 1, s + 1); return true; }

        if (oi < 0) return false;
        char close = closes[oi];
        if (s != e)                                                    // wrap the selection
        { Edit(s, e, ch + t.Substring(s, e - s) + close, s + 1, e + 1); return true; }
        if (quote && (IsWordChar(prev) || prev == ch || prev == '\\')) return false;   // apostrophes, doubled quotes, escapes
        if (IsWordChar(next)) return false;                            // do not close in front of an identifier
        Edit(s, s, new string(new[] { ch, close }), s + 1, s + 1);
        return true;
    }
}
