using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HIDE.Editor;
using HIDE.Models;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// File-level editor logic (ported from IDEWindow.EditorTabs.*, Menu.File, Workspace.AutoSave and the View / Go menus):
/// untitled documents, Save As, Revert, Auto Save, reopening closed editors, switching editors, problem navigation, and the menu items
/// and keymap ids that drive them.
/// </summary>
public partial class IDEWindow
{
    private const string AutoSaveKey = "files.autoSave";

    private readonly Stack<string> _recentlyClosed = new();
    private readonly DispatcherTimer _autoSaveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _zen, _zenLeft, _zenRight, _zenPanel;

    private void InitFiles()
    {
        // Double-click on an empty part of the tab strip, on the welcome screen, or on the empty editor area starts a new file.
        var ws = EditorWorkspacePart;
        // The grid around the tabs has no background, so a click on empty strip lands on the border around it.
        if (ws.TabScrollViewer.Parent?.Parent is Control strip)
            strip.DoubleTapped += (_, e) =>
            {
                if (e.Source is Visual v && IsOnTab(v)) return;
                if (e.Source is Visual b && b.FindAncestorOfType<Button>() != null) return;
                CreateNewFile();
            };
        ws.WelcomeScreen.DoubleTapped += (_, _) => CreateNewFile();
        ws.EditorArea.DoubleTapped += (_, e) => { if (OpenDocuments.Count == 0 && ReferenceEquals(e.Source, ws.EditorArea)) CreateNewFile(); };

        _autoSaveTimer.Tick += (_, _) => { _autoSaveTimer.Stop(); AutoSaveNow(); };
        TitleBarPart.AutoSaveMenuItem.IsChecked = SettingsService.GetString(AutoSaveKey, "off") != "off";
        TitleBarPart.AutoSaveMenuItem.Click += (_, _) =>
            SettingsService.Set(AutoSaveKey, TitleBarPart.AutoSaveMenuItem.IsChecked == true ? "afterDelay" : "off");

        void Add(string title, string category, Action run) { if (!_commands.Any(c => c.Title == title)) _commands.Add(new Cmd(title, category, run)); }
        var actions = new (string Header, string Category, Action Run)[]
        {
            ("New Text File", "File", CreateNewFile),
            ("New Window", "File", NewWindow),
            ("Save As...", "File", () => { var d = SaveTarget(); if (d != null) _ = SaveAsDocumentAsync(d); }),
            ("Revert File", "File", RevertFile),
            ("Reopen Closed Editor", "File", ReopenClosedEditor),
            ("Close Other Editors", "File", () => _ = CloseWhereAsync(d => !ReferenceEquals(d, _activeDoc))),
            ("Close Editors to the Right", "File", () => { int i = OpenDocuments.IndexOf(_activeDoc!); if (i >= 0) _ = CloseWhereAsync(d => OpenDocuments.IndexOf(d) > i); }),
            ("Close Saved Editors", "File", () => _ = CloseWhereAsync(d => !d.IsDirty)),
            ("Copy Path of Active File", "File", () => _ = CopyActivePathAsync()),
            ("Next Editor", "Go", () => SwitchEditor(1)), ("Previous Editor", "Go", () => SwitchEditor(-1)),
            ("Find in Files", "Edit", () => ShowSearchPanel(false)), ("Replace in Files", "Edit", () => ShowSearchPanel(true)),
            ("Find Usages", "Edit", () => _ = FindReferencesAsync()), ("Go to References", "Go", () => _ = FindReferencesAsync()),
            ("Go to Declaration", "Go", LspGoToDefinition), ("Go to Type Definition", "Go", LspGoToDefinition),
            ("Go to Implementations", "Go", LspGoToDefinition), ("Jump to Source", "Go", LspGoToDefinition), ("Quick Definition", "Go", LspGoToDefinition),
            ("Go to Symbol in Editor...", "Go", () => _ = DocumentSymbolsAsync()),
            ("Go to Symbol in Workspace...", "Go", () => ShowCommandPalette("#")),
            ("Next Problem", "Go", () => JumpProblem(1)), ("Previous Problem", "Go", () => JumpProblem(-1)),
            ("Search In Selection", "Edit", SearchInSelection),
            ("Fill Paragraph", "Edit", FillParagraph),
            ("Emmet: Expand Abbreviation", "Edit", EmmetExpand),
            ("Zoom In", "View", () => ZoomEditor(0.1)), ("Zoom Out", "View", () => ZoomEditor(-0.1)), ("Reset Zoom", "View", () => ZoomEditor(0)),
            ("Increase Font Size in All Editors", "View", () => ZoomEditor(0.1)),
            ("Decrease Font Size in All Editors", "View", () => ZoomEditor(-0.1)),
            ("Reset Font Size in All Editors", "View", () => ZoomEditor(0)),
            ("Word Wrap", "View", ToggleWordWrap),
            ("Zen Mode", "View", ToggleZenMode),
            ("Bidi Text Base Direction", "View", ToggleTextDirection),
            ("Problems", "View", () => { EnsurePanelVisible(); ShowBottomTab(BottomPanelPart.ProblemsGrid); }),
            ("Output", "View", () => { EnsurePanelVisible(); ShowBottomTab(BottomPanelPart.OutputGrid); }),
            ("Debug Console", "View", () => { EnsurePanelVisible(); ShowBottomTab(BottomPanelPart.DebugConsoleGrid); }),
            ("Quick Documentation", "Edit", LspHover), ("Type Info", "Edit", LspHover), ("Parameter Info", "Edit", () => _ = SignatureHelpAsync()),
        };
        foreach (var a in actions) Add(a.Header, a.Category, a.Run);

        // "Zoom In/Out" also exist under Medialux; only the View menu ones are ours.
        var seenZoom = new HashSet<string>();
        foreach (var mi in TitleBarPart.GetLogicalDescendants().OfType<MenuItem>())
        {
            string? h = MenuHeaderText(mi);
            if (h == null || mi.Items.Count != 0) continue;
            var a = actions.FirstOrDefault(x => x.Header == h);
            if (a.Run == null) continue;
            if (h is "Zoom In" or "Zoom Out" && !seenZoom.Add(h)) continue;   // the first is View > Appearance
            if (h is "Terminal" or "Output") continue;
            mi.Click += (_, _) => a.Run();
        }

    }

    private static bool IsOnTab(Visual v)
    {
        for (Visual? c = v; c != null; c = c.GetVisualParent())
            if (c is Control ctl && ctl.DataContext is TabDocument) return true;
        return false;
    }

    // ---- new / save / revert ------------------------------------------------------------

    private void CreateNewFile()
    {
        int n = 1;
        while (OpenDocuments.Any(d => d.Name == $"Untitled-{n}")) n++;
        var doc = new TabDocument
        {
            Name = $"Untitled-{n}", FilePath = "", IsPreview = false,
            IconGeometry = ExplorerIcons.FileOutline, IconBrush = ExplorerIcons.GetFileBrush("untitled.txt"),
            Content = "", SavedContent = "",
        };
        OpenDocuments.Add(doc);
        ActivateDocument(doc);
        _editor?.FocusEditor();
    }

    private static void NewWindow()
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true }); } catch { }
    }

    /// <summary>Saves a document, asking for a name first when it has none yet.</summary>
    private async Task<bool> SaveDocumentAsync(TabDocument doc)
    {
        if (doc.ViewerKind == null && string.IsNullOrEmpty(doc.FilePath)) return await SaveAsDocumentAsync(doc);
        return SaveDocument(doc);
    }

    private async Task<bool> SaveAsDocumentAsync(TabDocument doc)
    {
        if (doc.IsDualarityTab || (doc.ViewerKind != null && doc.ViewerKind != "docx")) return false;
        string startDir = !string.IsNullOrEmpty(doc.FilePath) ? Path.GetDirectoryName(doc.FilePath)! : _workspacePath ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        bool untitled = string.IsNullOrEmpty(doc.FilePath);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save As",
            SuggestedFileName = doc.Name,
            DefaultExtension = untitled ? "txt" : Path.GetExtension(doc.FilePath).TrimStart('.'),
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startDir),
            ShowOverwritePrompt = true,
        });
        string? path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return false;

        if (ReferenceEquals(doc, _activeDoc)) CommitEditorText();
        string oldPath = doc.FilePath;
        doc.FilePath = path;
        doc.Name = Path.GetFileName(path);
        doc.IconGeometry = ExplorerIcons.FileOutline;
        doc.IconBrush = ExplorerIcons.GetFileBrush(doc.Name);
        if (!SaveDocument(doc)) { doc.FilePath = oldPath; return false; }

        if (ReferenceEquals(doc, _activeDoc))
        {
            _editor?.SetLanguage(LanguageService.DetectLanguage(path));
            UpdateBreadcrumbs();
            Title = $"{doc.Name} - HIDE";
            StatusText.Text = "Saved " + doc.Name;
        }
        if (doc.ViewerKind == null) LspOpen(doc);
        RefreshExplorer();
        return true;
    }

    private void RevertFile()
    {
        var doc = SaveTarget();
        if (doc == null || string.IsNullOrEmpty(doc.FilePath) || !File.Exists(doc.FilePath)) { StatusText.Text = "No file to revert."; return; }
        try
        {
            string disk = File.ReadAllText(doc.FilePath);
            doc.Content = disk; doc.SavedContent = disk; doc.IsDirty = false;
            if (ReferenceEquals(doc, _activeDoc) && _editor != null) { _suppressEditorEvents = true; _editor.Text = disk; _suppressEditorEvents = false; }
            StatusText.Text = "File reverted to disk.";
        }
        catch (Exception ex) { StatusText.Text = "Revert failed: " + ex.Message; }
    }

    // ---- auto save ------------------------------------------------------------------------

    /// <summary>Called after every edit; saves the changed files a moment after typing stops when Auto Save is on.</summary>
    private void ScheduleAutoSave()
    {
        if (SettingsService.GetString(AutoSaveKey, "off") == "off") return;
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void AutoSaveNow()
    {
        foreach (var d in OpenDocuments.Where(d => d.IsDirty && !string.IsNullOrEmpty(d.FilePath) && d.ViewerKind == null).ToList())
            if (SaveDocument(d)) StatusText.Text = "Auto-saved " + d.Name;
    }

    // ---- tabs -----------------------------------------------------------------------------

    private async Task CloseWhereAsync(Func<TabDocument, bool> pick)
    {
        foreach (var d in OpenDocuments.Where(pick).ToList())
            if (!await CloseDocumentAsync(d)) return;
    }

    private void ReopenClosedEditor()
    {
        while (_recentlyClosed.Count > 0)
        {
            string path = _recentlyClosed.Pop();
            if (!File.Exists(path)) continue;
            OpenDocument(path, preview: false);
            return;
        }
        StatusText.Text = "No closed editors to reopen.";
    }

    private void SwitchEditor(int dir)
    {
        if (OpenDocuments.Count < 2 || _activeDoc == null) return;
        int i = (OpenDocuments.IndexOf(_activeDoc) + dir + OpenDocuments.Count) % OpenDocuments.Count;
        ActivateDocument(OpenDocuments[i]);
    }

    private async Task CopyActivePathAsync()
    {
        var doc = SaveTarget();
        if (doc == null || string.IsNullOrEmpty(doc.FilePath) || Clipboard == null) return;
        await Clipboard.SetTextAsync(doc.FilePath);
        StatusText.Text = "Path copied.";
    }

    // ---- go / find ---------------------------------------------------------------------------

    private void JumpProblem(int dir)
    {
        if (_problems.Count == 0) { StatusText.Text = "No problems."; return; }
        var list = _problems.ToList();
        string path = SaveTarget()?.FilePath ?? "";
        int line = CaretLine();
        string t = Doc; int c = Math.Min(Ed?.Selection.End ?? 0, t.Length);
        int col = c - LineStart(t, c);
        int Cmp(ProblemItem p) => string.Compare(p.FilePath, path, StringComparison.OrdinalIgnoreCase) is var f and not 0 ? f : p.Line != line ? p.Line.CompareTo(line) : p.Character.CompareTo(col);
        ProblemItem? target = dir > 0 ? list.FirstOrDefault(p => Cmp(p) > 0) ?? list[0] : list.LastOrDefault(p => Cmp(p) < 0) ?? list[^1];
        GoTo(target.FilePath, target.Line, target.Character);
    }

    private void SearchInSelection()
    {
        // Opens Find with the selection as the query (the find bar searches the whole document).
        OpenFind(false);
    }

    // ---- view --------------------------------------------------------------------------------

    private void ToggleZenMode()
    {
        if (!_zen)
        {
            _zen = true; _zenLeft = !_leftHidden; _zenRight = !_rightHidden; _zenPanel = !_panelHidden;
            if (_zenLeft) ToggleLeftSidebar();
            if (_zenRight) ToggleRightSidebar();
            if (_zenPanel) TogglePanel();
            StatusText.Text = "Zen mode on";
        }
        else
        {
            _zen = false;
            if (_zenLeft && _leftHidden) ToggleLeftSidebar();
            if (_zenRight && _rightHidden) ToggleRightSidebar();
            if (_zenPanel && _panelHidden) TogglePanel();
        }
    }

    private void ToggleTextDirection()
    {
        if (Ed is NativeEditorHost n) { n.TextDirectionRtl = !n.TextDirectionRtl; StatusText.Text = n.TextDirectionRtl ? "Text direction: right to left" : "Text direction: left to right"; }
    }

    // ---- fill paragraph ------------------------------------------------------------------------

    private void FillParagraph()
    {
        if (Ed == null) return;
        string t = Doc; var sel = Ed.Selection;
        int a, b;
        if (sel.Start != sel.End) (a, b) = SelectedLineRange(t, sel);
        else
        {
            // The paragraph around the caret: the run of non-blank lines.
            a = LineStart(t, sel.Start); b = LineEnd(t, sel.Start);
            while (a > 0) { int pa = LineStart(t, a - 1); if (t.Substring(pa, a - 1 - pa).Trim().Length == 0) break; a = pa; }
            while (b < t.Length) { int nb = LineEnd(t, b + 1); if (t.Substring(b + 1, nb - b - 1).Trim().Length == 0) break; b = nb; }
        }
        const int width = 80;
        string block = t.Substring(a, b - a);
        string indent = new(block.TakeWhile(c => c == ' ' || c == '\t').ToArray());
        var words = block.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(); var line = new StringBuilder(indent);
        foreach (var w in words)
        {
            if (line.Length > indent.Length && line.Length + 1 + w.Length > width) { sb.AppendLine(line.ToString()); line.Clear().Append(indent); }
            if (line.Length > indent.Length) line.Append(' ');
            line.Append(w);
        }
        sb.Append(line);
        string r = sb.ToString().Replace("\r\n", "\n");
        Edit(a, b, r, a, a + r.Length);
    }

    // ---- emmet -----------------------------------------------------------------------------------

    private sealed class EmNode { public string Tag = ""; public string Id = ""; public List<string> Classes = new(); public string Text = ""; public int Repeat = 1; public List<EmNode> Kids = new(); }

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase) { "br", "hr", "img", "input", "meta", "link" };

    private void EmmetExpand()
    {
        if (Ed == null) return;
        string t = Doc; var (s, e) = Ed.Selection;
        int start = s, end = e;
        if (s == e)
        {
            start = end = s;
            while (start > 0 && !(char.IsWhiteSpace(t[start - 1]) || t[start - 1] is '"' or '\'' or '=' or ';' or '<')) start--;
        }
        string abbr = t.Substring(start, end - start);
        if (abbr.Length == 0) { StatusText.Text = "No abbreviation before the caret."; return; }
        try
        {
            int i = 0;
            var nodes = ParseEmmet(abbr, ref i);
            if (i < abbr.Length || nodes.Count == 0) { StatusText.Text = "Not an Emmet abbreviation."; return; }
            string lineIndent = new(t.Substring(LineStart(t, start), start - LineStart(t, start)).TakeWhile(c => c == ' ' || c == '\t').ToArray());
            var sb = new StringBuilder();
            foreach (var n in nodes) RenderEmmet(n, 0, sb, lineIndent);
            string r = sb.ToString().TrimEnd('\n').Replace("\r", "");
            // The first line continues the current one, so it must not repeat the indent the line already has.
            if (r.StartsWith(lineIndent)) r = r.Substring(lineIndent.Length);
            Edit(start, end, r, start + r.Length, start + r.Length);
        }
        catch { StatusText.Text = "Not an Emmet abbreviation."; }
    }

    private static List<EmNode> ParseEmmet(string s, ref int i)
    {
        var nodes = new List<EmNode>();
        while (i < s.Length)
        {
            var n = new EmNode();
            int st = i;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '-')) n.Tag += s[i++];
            while (i < s.Length && s[i] is '#' or '.')
            {
                char k = s[i++]; string name = "";
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '-' or '_' or '$')) name += s[i++];
                if (k == '#') n.Id = name; else n.Classes.Add(name);
            }
            if (i < s.Length && s[i] == '{') { int close = s.IndexOf('}', i); if (close < 0) throw new FormatException(); n.Text = s.Substring(i + 1, close - i - 1); i = close + 1; }
            if (i < s.Length && s[i] == '*') { i++; int num = 0; int d = 0; while (i < s.Length && char.IsDigit(s[i])) { num = num * 10 + (s[i++] - '0'); d++; } if (d == 0) throw new FormatException(); n.Repeat = Math.Clamp(num, 1, 100); }
            if (i == st) throw new FormatException();
            if (n.Tag == "") n.Tag = "div";
            nodes.Add(n);
            if (i < s.Length && s[i] == '>') { i++; n.Kids = ParseEmmet(s, ref i); break; }
            if (i < s.Length && s[i] == '+') { i++; continue; }
            break;
        }
        return nodes;
    }

    private static void RenderEmmet(EmNode n, int depth, StringBuilder sb, string baseIndent)
    {
        string pad = baseIndent + new string(' ', depth * 4);
        for (int r = 1; r <= n.Repeat; r++)
        {
            string Num(string v) => v.Replace("$", r.ToString());
            var attrs = new StringBuilder();
            if (n.Id != "") attrs.Append($" id=\"{Num(n.Id)}\"");
            if (n.Classes.Count > 0) attrs.Append($" class=\"{string.Join(' ', n.Classes.Select(Num))}\"");
            if (n.Tag == "img") attrs.Append(" src=\"\" alt=\"\"");
            if (n.Tag == "a") attrs.Append(" href=\"\"");
            string open = $"<{n.Tag}{attrs}>";
            if (VoidTags.Contains(n.Tag)) { sb.Append(pad).Append(open).Append('\n'); continue; }
            if (n.Kids.Count == 0) { sb.Append(pad).Append(open).Append(Num(n.Text)).Append($"</{n.Tag}>").Append('\n'); continue; }
            sb.Append(pad).Append(open).Append('\n');
            foreach (var k in n.Kids) RenderEmmet(k, depth + 1, sb, baseIndent);
            sb.Append(pad).Append($"</{n.Tag}>").Append('\n');
        }
    }
}
