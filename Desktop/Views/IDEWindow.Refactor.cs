using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// The Refactor menu (ported from IDEWindow.Refactor). What can be done from the text alone is done here: rename symbol (language server),
/// rename / move / copy / safe-delete a file, extract variable / constant / method, inline variable, invert boolean, encapsulate field,
/// make static / instance, duplicate finder and unused-resource finder. Refactorings that need a real semantic model of the program (change
/// signature, pull members up, type migration ...) are offered through the language server's code actions when it provides them.
/// </summary>
public partial class IDEWindow
{
    private void InitRefactor()
    {
        var actions = new (string Header, Action Run)[]
        {
            ("Refactor This...", () => _ = RefactorThisAsync()),
            ("Rename...", () => _ = RenameSymbolAsync()),
            ("Rename File...", () => _ = RenameFileAsync()),
            ("Move...", () => _ = MoveFileAsync()),
            ("Copy...", () => _ = CopyFileAsync()),
            ("Safe Delete...", () => _ = SafeDeleteAsync()),
            ("Extract/Introduce", () => _ = ExtractAsync()),
            ("Inline", InlineVariable),
            ("Invert Boolean...", InvertBoolean),
            ("Encapsulate Fields...", EncapsulateField),
            ("Make Static...", () => ToggleStatic(true)),
            ("Convert To Instance Method...", () => ToggleStatic(false)),
            ("Find and Replace Code Duplicates...", () => _ = FindDuplicatesAsync()),
            ("Remove Unused Resources...", () => _ = FindUnusedResourcesAsync()),
        };
        // These need the program's semantic model; the language server may offer them as code actions.
        string[] needsEngine = { "Change Signature...", "Pull Members Up...", "Push Members Down...", "Type Migration...", "Use Interface Where Possible...",
            "Replace Inheritance with Delegation...", "Migrate Packages and Classes", "Internationalize...", "Modularize..." };

        void Add(string title, Action run) { if (!_commands.Any(c => c.Title == "Refactor: " + title.TrimEnd('.'))) _commands.Add(new Cmd("Refactor: " + title.TrimEnd('.'), "Refactor", run)); }
        foreach (var a in actions) Add(a.Header, a.Run);
        foreach (var n in needsEngine) Add(n, () => NeedsLanguageEngine(n));

        foreach (var mi in TitleBarPart.GetLogicalDescendants().OfType<MenuItem>())
        {
            if (mi.Items.Count != 0) continue;
            string? h = MenuHeaderText(mi);
            if (h == null) continue;
            var a = actions.FirstOrDefault(x => x.Header == h);
            if (a.Run != null) { if (h != "Rename...") mi.Click += (_, _) => a.Run(); else mi.Click += (_, _) => a.Run(); continue; }
            if (needsEngine.Contains(h)) mi.Click += (_, _) => NeedsLanguageEngine(h);
        }
    }

    private void NeedsLanguageEngine(string name)
    {
        StatusText.Text = $"{name.TrimEnd('.')} needs a language engine; showing what the language server offers here.";
        _ = QuickFixAsync();
    }

    // ---- small dialogs -------------------------------------------------------------------------

    private async Task<string?> ChooseAsync(string title, IReadOnlyList<string> options)
    {
        string? result = null;
        var list = new ListBox { ItemsSource = options, SelectedIndex = 0, MaxHeight = 280, Background = HIDE.Services.Theme.Brush("#181818") };
        var ok = new Button { Content = "OK", MinWidth = 84, Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", MinWidth = 84, Classes = { "inactive" } };
        var dlg = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = HIDE.Services.Theme.Brush("#1F1F1F"),
        };
        void Accept() { result = list.SelectedItem as string; dlg.Close(); }
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => dlg.Close();
        list.DoubleTapped += (_, _) => Accept();
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Accept(); e.Handled = true; } else if (e.Key == Key.Escape) dlg.Close(); };
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children = { new TextBlock { Text = title, Foreground = HIDE.Services.Theme.Brush("#FFFFFF") }, list, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } } },
        };
        dlg.Opened += (_, _) => list.Focus();
        await dlg.ShowDialog(this);
        return result;
    }

    private void AppendOutput(string text)
    {
        var box = BottomPanelPart.OutputTextBox;
        box.Text = (box.Text ?? "") + text + "\n";
        EnsurePanelVisible();
        ShowBottomTab(BottomPanelPart.OutputGrid);
    }

    private async Task RefactorThisAsync()
    {
        var items = new List<string>
        {
            "Rename symbol", "Rename file", "Move file", "Copy file", "Safe delete file", "Extract variable", "Extract constant", "Extract method",
            "Inline variable", "Invert boolean", "Encapsulate field", "Make static", "Convert to instance method", "Language server code actions",
        };
        switch (await ChooseAsync("Refactor This", items))
        {
            case "Rename symbol": await RenameSymbolAsync(); break;
            case "Rename file": await RenameFileAsync(); break;
            case "Move file": await MoveFileAsync(); break;
            case "Copy file": await CopyFileAsync(); break;
            case "Safe delete file": await SafeDeleteAsync(); break;
            case "Extract variable": await ExtractCoreAsync("Variable"); break;
            case "Extract constant": await ExtractCoreAsync("Constant"); break;
            case "Extract method": await ExtractCoreAsync("Method"); break;
            case "Inline variable": InlineVariable(); break;
            case "Invert boolean": InvertBoolean(); break;
            case "Encapsulate field": EncapsulateField(); break;
            case "Make static": ToggleStatic(true); break;
            case "Convert to instance method": ToggleStatic(false); break;
            case "Language server code actions": await QuickFixAsync(); break;
        }
    }

    // ---- files ---------------------------------------------------------------------------------------

    private TabDocument? RefactorFileDoc()
    {
        var doc = SaveTarget();
        if (doc == null || string.IsNullOrEmpty(doc.FilePath) || doc.ViewerKind != null || !File.Exists(doc.FilePath))
        { StatusText.Text = "Open a saved file first."; return null; }
        return doc;
    }

    private void RebindDocument(TabDocument doc, string newPath)
    {
        string old = doc.FilePath;
        if (ReferenceEquals(doc, _activeDoc)) CommitEditorText();
        LspClose(old);
        doc.FilePath = newPath;
        doc.Name = Path.GetFileName(newPath);
        doc.IconGeometry = ExplorerIcons.FileOutline;
        doc.IconBrush = ExplorerIcons.GetFileBrush(doc.Name);
        LspOpen(doc);
        if (ReferenceEquals(doc, _activeDoc))
        {
            _editor?.SetLanguage(HIDE.Services.LanguageService.DetectLanguage(newPath));
            UpdateBreadcrumbs();
            Title = $"{doc.Name} - HIDE";
        }
        RefreshExplorer();
    }

    private async Task RenameFileAsync()
    {
        var doc = RefactorFileDoc(); if (doc == null) return;
        string oldPath = doc.FilePath, dir = Path.GetDirectoryName(oldPath)!, oldName = Path.GetFileName(oldPath);
        string? name = await PromptAsync("Rename File", "New file name:", oldName);
        if (string.IsNullOrWhiteSpace(name) || name == oldName) return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { StatusText.Text = "That name has characters a file cannot have."; return; }
        string newPath = Path.Combine(dir, name);
        if (File.Exists(newPath) || Directory.Exists(newPath)) { StatusText.Text = "A file with that name already exists."; return; }
        try { File.Move(oldPath, newPath); }
        catch (Exception ex) { StatusText.Text = "Rename failed: " + ex.Message; return; }
        RebindDocument(doc, newPath);
        StatusText.Text = $"Renamed to {name}.";

        // A file usually holds the type of the same name (Foo.cs / class Foo): offer to rename that too.
        string oldBase = Path.GetFileNameWithoutExtension(oldName), newBase = Path.GetFileNameWithoutExtension(name);
        if (oldBase != newBase && Regex.IsMatch(doc.Content, $@"\b(class|interface|struct|enum|record)\s+{Regex.Escape(oldBase)}\b")
            && await ConfirmAsync($"Also rename '{oldBase}' to '{newBase}' inside this file?", "Rename File", "Rename"))
        {
            string text = Doc;
            string r = Regex.Replace(text, $@"\b{Regex.Escape(oldBase)}\b", newBase);
            if (r != text) Edit(0, text.Length, r, Math.Min(Ed!.Selection.End, r.Length), Math.Min(Ed.Selection.End, r.Length));
        }
    }

    private async Task MoveFileAsync()
    {
        var doc = RefactorFileDoc(); if (doc == null) return;
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Move To", AllowMultiple = false, SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(Path.GetDirectoryName(doc.FilePath)!),
        });
        string? dir = picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
        if (string.IsNullOrEmpty(dir)) return;
        string newPath = Path.Combine(dir, Path.GetFileName(doc.FilePath));
        if (string.Equals(newPath, doc.FilePath, StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(newPath)) { StatusText.Text = "That folder already has a file with this name."; return; }
        try { File.Move(doc.FilePath, newPath); }
        catch (Exception ex) { StatusText.Text = "Move failed: " + ex.Message; return; }
        RebindDocument(doc, newPath);
        StatusText.Text = "Moved to " + dir;
    }

    private async Task CopyFileAsync()
    {
        var doc = RefactorFileDoc(); if (doc == null) return;
        string dir = Path.GetDirectoryName(doc.FilePath)!;
        string suggestion = Path.GetFileNameWithoutExtension(doc.FilePath) + " - Copy" + Path.GetExtension(doc.FilePath);
        string? name = await PromptAsync("Copy File", "Name of the copy:", suggestion);
        if (string.IsNullOrWhiteSpace(name)) return;
        string target = Path.Combine(dir, name);
        if (File.Exists(target)) { StatusText.Text = "A file with that name already exists."; return; }
        try { File.Copy(doc.FilePath, target); }
        catch (Exception ex) { StatusText.Text = "Copy failed: " + ex.Message; return; }
        RefreshExplorer();
        OpenDocument(target, preview: false);
    }

    private async Task SafeDeleteAsync()
    {
        var doc = RefactorFileDoc(); if (doc == null) return;
        string path = doc.FilePath, baseName = Path.GetFileNameWithoutExtension(path);
        int uses = 0; var where = new List<string>();
        if (_workspacePath != null)
        {
            var rx = new Regex($@"\b{Regex.Escape(baseName)}\b", RegexOptions.CultureInvariant);
            uses = await Task.Run(() =>
            {
                int n = 0;
                foreach (var f in EnumerateSourceFiles(_workspacePath))
                {
                    if (string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        int c = rx.Matches(File.ReadAllText(f)).Count;
                        if (c > 0) { n += c; if (where.Count < 8) where.Add(Path.GetRelativePath(_workspacePath, f) + $" ({c})"); }
                    }
                    catch { }
                }
                return n;
            });
        }
        string msg = uses == 0 ? $"Nothing else in the workspace mentions '{baseName}'. Delete {Path.GetFileName(path)}? This cannot be undone."
            : $"'{baseName}' is mentioned {uses} time{(uses == 1 ? "" : "s")} elsewhere:\n{string.Join("\n", where)}\n\nDelete {Path.GetFileName(path)} anyway? This cannot be undone.";
        if (!await ConfirmAsync(msg, "Safe Delete", "Delete")) return;
        try
        {
            await CloseDocumentAsync(doc);
            File.Delete(path);
            RefreshExplorer();
            StatusText.Text = "Deleted " + Path.GetFileName(path);
        }
        catch (Exception ex) { StatusText.Text = "Delete failed: " + ex.Message; }
    }

    private IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var stack = new Stack<string>(); stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> subs = Array.Empty<string>(), files = Array.Empty<string>();
            try { subs = Directory.EnumerateDirectories(dir); files = Directory.EnumerateFiles(dir); } catch { }
            foreach (var d in subs) { var n = Path.GetFileName(d); if (!IsIgnoredName(n) && !n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) stack.Push(d); }
            foreach (var f in files)
            {
                if (BinaryExtensions.Contains(Path.GetExtension(f))) continue;
                long len = 0; try { len = new FileInfo(f).Length; } catch { }
                if (len <= MaxSearchFileBytes) yield return f;
            }
        }
    }

    // ---- extract ---------------------------------------------------------------------------------------

    private string FileExt() => Path.GetExtension(SaveTarget()?.FilePath ?? "").ToLowerInvariant();

    private async Task ExtractAsync()
    {
        string? kind = await ChooseAsync("Extract / Introduce", new[] { "Variable", "Constant", "Method" });
        if (kind != null) await ExtractCoreAsync(kind);
    }

    private static string GuessType(string expr, string ext)
    {
        expr = expr.Trim();
        string t = Regex.IsMatch(expr, "^\".*\"$") ? "string" : Regex.IsMatch(expr, @"^-?\d+$") ? "int" : Regex.IsMatch(expr, @"^-?\d*\.\d+f?$") ? "double" : expr is "true" or "false" ? "bool" : "var";
        return ext == ".java" && t == "string" ? "String" : t;
    }

    private async Task ExtractCoreAsync(string kind)
    {
        if (Ed == null) return;
        var (s, e) = Ed.Selection;
        if (s == e) { StatusText.Text = "Select the code to extract first."; return; }
        string t = Doc, sel = t.Substring(s, e - s), ext = FileExt();
        string defName = kind == "Method" ? "ExtractedMethod" : kind == "Constant" ? "EXTRACTED_VALUE" : "extracted";
        string? name = await PromptAsync($"Extract {kind}", "Name:", defName);
        if (string.IsNullOrWhiteSpace(name) || !Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) { if (name != null) StatusText.Text = "That is not a valid name."; return; }

        int ls = LineStart(t, s);
        string indent = new(t.Substring(ls, s - ls).TakeWhile(c => c is ' ' or '\t').ToArray());
        bool py = ext is ".py" or ".rb", js = ext is ".js" or ".ts" or ".jsx" or ".tsx" or ".mjs";

        if (kind != "Method")
        {
            string expr = sel.Trim().TrimEnd(';');
            string decl = py ? $"{name} = {expr}"
                : ext == ".go" ? $"{name} := {expr}"
                : js ? $"const {name} = {expr};"
                : ext is ".c" or ".cpp" or ".h" or ".hpp" ? $"{(kind == "Constant" ? "const " : "")}auto {name} = {expr};"
                : ext == ".java" ? $"{(kind == "Constant" ? "final " : "")}{GuessType(expr, ext)} {name} = {expr};"
                : kind == "Constant" && GuessType(expr, ext) != "var" ? $"const {GuessType(expr, ext)} {name} = {expr};"
                : $"var {name} = {expr};";
            // The declaration goes on its own line above the statement, and the selection becomes the name. One edit, one undo step.
            string replaced = t.Substring(0, s) + name + t.Substring(e);
            string all = replaced.Insert(ls, indent + decl + "\n");
            int caret = s + indent.Length + decl.Length + 1 + name.Length;
            Edit(0, t.Length, all, caret, caret);
            StatusText.Text = $"Extracted {kind.ToLowerInvariant()} '{name}'.";
            return;
        }

        // Extract method: whole lines only, placed after the method that contains them.
        var (a, b) = SelectedLineRange(t, (s, e));
        string body = t.Substring(a, b - a);
        if (py) { StatusText.Text = "Extract Method needs braces; use Extract Variable here."; return; }
        int insertAt = EndOfEnclosingMember(t, a);
        if (insertAt < 0) { StatusText.Text = "Could not find the method that contains this code."; return; }
        string memberIndent = new(t.Substring(LineStart(t, a), a - LineStart(t, a)).TakeWhile(c => c is ' ' or '\t').ToArray());
        string outer = memberIndent.Length >= 4 ? memberIndent.Substring(0, memberIndent.Length - 4) : "";
        string header = js ? $"function {name}()" : ext == ".java" ? $"private void {name}()" : $"private void {name}()";
        var bodyLines = body.Split('\n').Select(l => l.Length == 0 ? l : (l.StartsWith(memberIndent) ? l.Substring(memberIndent.Length) : l.TrimStart()));
        string method = "\n\n" + outer + header + "\n" + outer + "{\n" + string.Join("\n", bodyLines.Select(l => l.Length == 0 ? l : memberIndent + l)) + "\n" + outer + "}";
        string call = memberIndent + name + "();";
        // Insert the method first (it is later in the file), then swap the selected lines for the call.
        string result = t.Insert(insertAt, method);
        result = result.Substring(0, a) + call + result.Substring(b);
        Edit(0, t.Length, result, a + call.Length, a + call.Length);
        StatusText.Text = $"Extracted method '{name}'. Check its parameters and return value.";
    }

    /// <summary>Offset just after the closing brace of the innermost enclosing block that opens a method-like header.</summary>
    private static int EndOfEnclosingMember(string t, int pos)
    {
        var stack = new Stack<int>();
        var blocks = new List<(int Open, int Close)>();
        bool inStr = false, inLine = false, inBlock = false; char quote = '\0';
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (inLine) { if (c == '\n') inLine = false; continue; }
            if (inBlock) { if (c == '*' && i + 1 < t.Length && t[i + 1] == '/') { inBlock = false; i++; } continue; }
            if (inStr) { if (c == '\\') i++; else if (c == quote || c == '\n') inStr = false; continue; }
            if (c == '/' && i + 1 < t.Length && t[i + 1] == '/') { inLine = true; i++; }
            else if (c == '/' && i + 1 < t.Length && t[i + 1] == '*') { inBlock = true; i++; }
            else if (c is '"' or '\'') { inStr = true; quote = c; }
            else if (c == '{') stack.Push(i);
            else if (c == '}' && stack.Count > 0) blocks.Add((stack.Pop(), i));
        }
        var header = new Regex(@"\)\s*(where\s[^{]*)?\s*$|=>\s*$");
        var notMethod = new Regex(@"\b(if|for|foreach|while|switch|using|lock|catch|else|do|try|finally)\b");
        foreach (var (open, close) in blocks.Where(b => b.Open < pos && b.Close > pos).OrderByDescending(b => b.Open))
        {
            int ls = LineStart(t, open);
            string before = t.Substring(ls, open - ls);
            if (before.Trim().Length == 0 && ls > 0) { int pl = LineStart(t, ls - 1); before = t.Substring(pl, ls - 1 - pl); }   // brace on its own line
            if (header.IsMatch(before) && !notMethod.IsMatch(before.TrimStart().Split('(')[0])) return close + 1;
        }
        return -1;
    }

    // ---- inline / invert / encapsulate / static -----------------------------------------------------

    private void InlineVariable()
    {
        if (Ed == null) return;
        string t = Doc; int c = Math.Min(Ed.Selection.End, t.Length);
        int ls = LineStart(t, c), le = LineEnd(t, c);
        string line = t.Substring(ls, le - ls).TrimEnd('\r');
        var m = Regex.Match(line, @"^\s*(?:(?:var|const|let|final|auto|readonly)\s+|[\w<>\[\],.?]+\s+)?(\w+)\s*(?::=|=)\s*(.+?);?\s*$");
        if (!m.Success) { StatusText.Text = "Put the caret on a line like 'var x = value;'."; return; }
        string name = m.Groups[1].Value, expr = m.Groups[2].Value.Trim();
        string rest = t.Substring(Math.Min(t.Length, le + 1));
        var rx = new Regex($@"\b{Regex.Escape(name)}\b");
        int uses = rx.Matches(rest).Count;
        if (uses == 0) { StatusText.Text = $"'{name}' is not used after this line."; return; }
        if (Regex.IsMatch(rest, $@"\b{Regex.Escape(name)}\s*(\+\+|--|[-+*/%]?=(?!=))")) { StatusText.Text = $"'{name}' is assigned again, so it cannot be inlined."; return; }
        string value = Regex.IsMatch(expr, @"^[\w.]+(\(.*\))?$|^"".*""$") ? expr : "(" + expr + ")";
        string newRest = rx.Replace(rest, value.Replace("$", "$$"));
        string result = t.Substring(0, ls) + newRest;
        Edit(0, t.Length, result, Math.Min(ls, result.Length), Math.Min(ls, result.Length));
        StatusText.Text = $"Inlined '{name}' ({uses} use{(uses == 1 ? "" : "s")}).";
    }

    private void InvertBoolean()
    {
        if (Ed == null) return;
        string t = Doc; var (s, e) = Ed.Selection;
        if (s == e)
        {
            int ws = s, we = s;
            while (ws > 0 && char.IsLetter(t[ws - 1])) ws--;
            while (we < t.Length && char.IsLetter(t[we])) we++;
            string w = t.Substring(ws, we - ws);
            if (w is "true" or "false" or "True" or "False") { string r = w switch { "true" => "false", "false" => "true", "True" => "False", _ => "True" }; Edit(ws, we, r, ws, ws + r.Length); return; }
            StatusText.Text = "Select a boolean expression, or put the caret on true / false."; return;
        }
        string sel = t.Substring(s, e - s);
        string inv = Regex.Match(sel, @"^!\((.*)\)$", RegexOptions.Singleline) is { Success: true } a ? a.Groups[1].Value
            : sel.StartsWith('!') && Regex.IsMatch(sel, @"^![\w.]+$") ? sel.Substring(1)
            : Regex.IsMatch(sel, @"^[\w.]+$") ? "!" + sel : "!(" + sel + ")";
        Edit(s, e, inv, s, s + inv.Length);
    }

    private void EncapsulateField()
    {
        if (Ed == null) return;
        string ext = FileExt();
        if (ext is not (".cs" or ".java")) { StatusText.Text = "Encapsulate Fields works on C# and Java fields."; return; }
        string t = Doc; int c = Math.Min(Ed.Selection.End, t.Length);
        int ls = LineStart(t, c), le = LineEnd(t, c);
        string line = t.Substring(ls, le - ls).TrimEnd('\r');
        var m = Regex.Match(line, @"^(\s*)(?:(public|private|protected|internal)\s+)?(static\s+)?([\w<>\[\],.?]+)\s+(\w+)\s*(?:=\s*(.+?))?;\s*$");
        if (!m.Success || m.Groups[4].Value is "return" or "var" or "using") { StatusText.Text = "Put the caret on a field declaration such as 'public int count;'."; return; }
        string ind = m.Groups[1].Value, stat = m.Groups[3].Value, type = m.Groups[4].Value, name = m.Groups[5].Value, init = m.Groups[6].Value;
        string cap = char.ToUpperInvariant(name[0]) + name.Substring(1);
        string result;
        if (ext == ".cs")
        {
            string backing = "_" + char.ToLowerInvariant(name[0]) + name.Substring(1);
            if (backing == name) backing += "Value";
            result = $"{ind}private {stat}{type} {backing}{(init != "" ? " = " + init : "")};\n{ind}public {stat}{type} {cap}\n{ind}{{\n{ind}    get => {backing};\n{ind}    set => {backing} = value;\n{ind}}}";
        }
        else
        {
            result = $"{ind}private {stat}{type} {name}{(init != "" ? " = " + init : "")};\n\n{ind}public {stat}{type} get{cap}() {{\n{ind}    return {name};\n{ind}}}\n\n{ind}public {stat}void set{cap}({type} {name}) {{\n{ind}    this.{name} = {name};\n{ind}}}";
        }
        Edit(ls, le - (t[le - 1] == '\r' ? 1 : 0), result, ls, ls);
        StatusText.Text = $"Encapsulated '{name}'.";
    }

    private void ToggleStatic(bool makeStatic)
    {
        if (Ed == null) return;
        string t = Doc; int c = Math.Min(Ed.Selection.End, t.Length);
        int ls = LineStart(t, c), le = LineEnd(t, c);
        string line = t.Substring(ls, le - ls).TrimEnd('\r');
        if (!Regex.IsMatch(line, @"\w+\s*\(.*\)") || Regex.IsMatch(line, @"^\s*(if|for|while|switch|return|foreach|using)\b")) { StatusText.Text = "Put the caret on a method declaration."; return; }
        string result;
        bool has = Regex.IsMatch(line, @"\bstatic\b");
        if (makeStatic)
        {
            if (has) { StatusText.Text = "Already static."; return; }
            var m = Regex.Match(line, @"^(\s*)((?:public|private|protected|internal|async|override|virtual)\s+)*");
            result = m.Value + "static " + line.Substring(m.Length);
            if (m.Groups[2].Success) result = line.Substring(0, m.Length) + "static " + line.Substring(m.Length);
        }
        else
        {
            if (!has) { StatusText.Text = "Not static."; return; }
            result = Regex.Replace(line, @"\bstatic\s+", "", RegexOptions.None);
        }
        Edit(ls, ls + line.Length, result, ls, ls);
    }

    // ---- reports ---------------------------------------------------------------------------------------

    private async Task FindDuplicatesAsync()
    {
        string? root = _workspacePath;
        if (root == null) { StatusText.Text = "Open a folder first."; return; }
        StatusText.Text = "Looking for duplicated code…";
        const int window = 6;
        var report = await Task.Run(() =>
        {
            var seen = new Dictionary<string, List<(string File, int Line)>>();
            foreach (var f in EnumerateSourceFiles(root))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is ".json" or ".md" or ".txt" or ".xml" or ".csv" or ".svg" or ".lock") continue;
                string[] raw; try { raw = File.ReadAllLines(f); } catch { continue; }
                var lines = new List<(string Text, int No)>();
                for (int i = 0; i < raw.Length; i++)
                {
                    string tr = raw[i].Trim();
                    if (tr.Length > 3 && tr is not ("{" or "}" or "});" or "};" or "*/" or "/*") && !tr.StartsWith("//") && !tr.StartsWith("using ") && !tr.StartsWith("import ")) lines.Add((tr, i + 1));
                }
                for (int i = 0; i + window <= lines.Count; i++)
                {
                    string key = string.Join("\n", lines.Skip(i).Take(window).Select(x => x.Text));
                    if (!seen.TryGetValue(key, out var list)) seen[key] = list = new();
                    if (list.Count == 0 || list[^1].File != f || lines[i].No - list[^1].Line >= window) list.Add((f, lines[i].No));
                }
            }
            return seen.Where(kv => kv.Value.Count > 1).OrderByDescending(kv => kv.Value.Count).Take(30).ToList();
        });
        var sb = new StringBuilder($"Duplicated code (at least {window} matching lines):\n");
        if (report.Count == 0) sb.AppendLine("  none found.");
        foreach (var (key, list) in report)
        {
            sb.AppendLine($"  {list.Count} copies of: {key.Split('\n')[0]} …");
            foreach (var (f, line) in list.Take(6)) sb.AppendLine($"      {Path.GetRelativePath(root, f)}:{line}");
        }
        AppendOutput(sb.ToString());
        StatusText.Text = report.Count == 0 ? "No duplicated code found." : $"{report.Count} duplicated block{(report.Count == 1 ? "" : "s")} — see Output.";
    }

    private async Task FindUnusedResourcesAsync()
    {
        string? root = _workspacePath;
        if (root == null) { StatusText.Text = "Open a folder first."; return; }
        StatusText.Text = "Looking for unused resources…";
        var unused = await Task.Run(() =>
        {
            var resDirs = new[] { "resources", "res", "assets", "images", "icons", "drawable" };
            var resources = new List<string>();
            var stack = new Stack<string>(); stack.Push(root);
            var all = new List<string>();
            while (stack.Count > 0)
            {
                string d = stack.Pop();
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(d)) { var n = Path.GetFileName(sub); if (!IsIgnoredName(n) && !n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) stack.Push(sub); }
                    foreach (var f in Directory.EnumerateFiles(d))
                    {
                        all.Add(f);
                        if (Path.GetRelativePath(root, f).Split('\\', '/').Any(seg => resDirs.Contains(seg, StringComparer.OrdinalIgnoreCase)) && !f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) resources.Add(f);
                    }
                }
                catch { }
            }
            var text = new StringBuilder();
            foreach (var f in all.Where(f => !resources.Contains(f) && !BinaryExtensions.Contains(Path.GetExtension(f))))
            {
                try { if (new FileInfo(f).Length <= MaxSearchFileBytes) text.Append(File.ReadAllText(f)).Append('\n'); } catch { }
            }
            string haystack = text.ToString();
            return resources.Where(r => !haystack.Contains(Path.GetFileName(r), StringComparison.OrdinalIgnoreCase)
                                     && !haystack.Contains(Path.GetFileNameWithoutExtension(r), StringComparison.OrdinalIgnoreCase)).ToList();
        });
        var sb = new StringBuilder("Resources that no source file mentions by name:\n");
        if (unused.Count == 0) sb.AppendLine("  none.");
        foreach (var f in unused.Take(200)) sb.AppendLine("  " + Path.GetRelativePath(root, f));
        AppendOutput(sb.ToString());
        StatusText.Text = unused.Count == 0 ? "No unused resources found." : $"{unused.Count} possibly unused resource{(unused.Count == 1 ? "" : "s")} — see Output. Nothing was deleted.";
    }
}
