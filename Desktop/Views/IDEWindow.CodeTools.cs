using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using HIDE.Editor;
using HIDE.Models;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// The rest of the Edit > Code / Go / View editor tools: Surround With, Unwrap, Live Templates (with Tab expansion), Generate, Optimize Imports,
/// Update Copyright, Inspect / Cleanup / Analyze, stack-trace navigation, Next / Previous Change, recent files, Compare With, Open Recent.
/// </summary>
public partial class IDEWindow
{
    private void InitCodeTools()
    {
        var actions = new (string Header, string Category, Action Run)[]
        {
            ("Surround With...", "Edit", () => _ = SurroundWithAsync()),
            ("Unwrap/Remove...", "Edit", UnwrapAtCaret),
            ("Insert Live Template...", "Edit", () => _ = InsertLiveTemplateAsync()),
            ("Save as Live Template...", "Edit", () => _ = SaveLiveTemplateAsync()),
            ("Generate...", "Edit", () => _ = GenerateAsync()),
            ("Override Methods...", "Edit", () => LspCodeActions("Override Methods")),
            ("Implement Methods...", "Edit", () => LspCodeActions("Implement Methods")),
            ("Delegate Methods...", "Edit", () => LspCodeActions("Delegate Methods")),
            ("Code Completion", "Edit", () => TriggerCompletion(null)),
            ("Optimize Imports", "Edit", OptimizeImports),
            ("Rearrange Code", "Edit", OptimizeImports),
            ("Update Copyright...", "Edit", () => _ = UpdateCopyrightAsync()),
            ("Inspect Code...", "Edit", () => _ = InspectAsync(false)),
            ("Analyze Code", "Edit", () => _ = InspectAsync(true)),
            ("Code Cleanup...", "Edit", CodeCleanup),
            ("Analyze Stack Trace or Thread Dump...", "Edit", () => _ = AnalyzeStackTraceAsync()),
            ("Next Change", "Go", () => _ = JumpChangeAsync(1)), ("Previous Change", "Go", () => _ = JumpChangeAsync(-1)),
            ("Recent Files", "Go", () => _ = RecentFilesAsync()), ("Recently Changed Files", "Go", () => _ = RecentlyChangedAsync()),
            ("Recent Locations", "Go", () => _ = RecentLocationsAsync()), ("Recent Changes", "Go", () => _ = RecentlyChangedAsync()),
            ("Compare With...", "Edit", () => _ = CompareWithFileAsync()), ("Compare with Clipboard", "Edit", () => _ = CompareWithClipboardAsync()),
            ("Next Group", "Go", () => SwitchGroup()), ("Switch Group", "Go", () => SwitchGroup()),
            ("Keyboard Shortcuts", "Preferences", () => OpenSettings("Keyboard")),
        };
        foreach (var a in actions) if (!_commands.Any(c => c.Title == a.Header)) _commands.Add(new Cmd(a.Header, a.Category, a.Run));

        var seen = new HashSet<string>();
        foreach (var mi in TitleBarPart.GetLogicalDescendants().OfType<MenuItem>())
        {
            string? h = MenuHeaderText(mi);
            if (h == null || mi.Items.Count != 0 || !seen.Add(h)) continue;
            var a = actions.FirstOrDefault(x => x.Header == h);
            if (a.Run != null) mi.Click += (_, _) => a.Run();
        }
        RebuildRecentMenu();
    }

    private void LspCodeActions(string what)
    {
        StatusText.Text = $"{what}: showing the code actions the language server offers here.";
        _ = QuickFixAsync();
    }

    private static bool IsBraceLang(string ext) => ext is ".cs" or ".java" or ".js" or ".ts" or ".jsx" or ".tsx" or ".c" or ".cpp" or ".h" or ".hpp" or ".go" or ".rs" or ".kt" or ".swift" or ".php" or ".css" or ".scss";

    private string LineIndentAt(string t, int pos)
    {
        int ls = LineStart(t, pos);
        return new string(t.Substring(ls, pos - ls).TakeWhile(c => c is ' ' or '\t').ToArray());
    }

    private string IndentUnit() => SettingsService.GetBool("editor.insertSpaces", true) ? new string(' ', Math.Max(1, SettingsService.GetInt("editor.tabSize", 4))) : "\t";

    // ---- surround / unwrap -------------------------------------------------------------------------

    private async Task SurroundWithAsync()
    {
        if (Ed == null) return;
        var (s, e) = Ed.Selection;
        if (s == e) { StatusText.Text = "Select the code to surround first."; return; }
        string ext = FileExt();
        var opts = new List<string> { "( ... )", "[ ... ]", "{ ... }", "\" ... \"", "' ... '", "` ... `", "/* ... */", "<tag> ... </tag>" };
        if (IsBraceLang(ext)) opts.AddRange(new[] { "if { ... }", "while { ... }", "for { ... }", "try { ... } catch", "{ ... } block", "#region ... #endregion" });
        if (ext == ".py") opts.AddRange(new[] { "if: ...", "while: ...", "for: ...", "try: ... except" });
        string? pick = await ChooseAsync("Surround With", opts);
        if (pick == null) return;

        string t = Doc, sel = t.Substring(s, e - s);
        string ind = LineIndentAt(t, s), unit = IndentUnit();
        string body(string prefixIndent) => string.Join("\n", sel.TrimEnd('\n').Split('\n').Select(l => l.Length == 0 ? l : prefixIndent + l.TrimStart(' ', '\t').PadLeft(l.TrimStart(' ', '\t').Length)));
        string result;
        switch (pick)
        {
            case "( ... )": result = "(" + sel + ")"; break;
            case "[ ... ]": result = "[" + sel + "]"; break;
            case "{ ... }": result = "{ " + sel + " }"; break;
            case "\" ... \"": result = "\"" + sel + "\""; break;
            case "' ... '": result = "'" + sel + "'"; break;
            case "` ... `": result = "`" + sel + "`"; break;
            case "/* ... */": result = "/* " + sel + " */"; break;
            case "<tag> ... </tag>":
            {
                string? tag = await PromptAsync("Surround With", "Tag name:", "div");
                if (string.IsNullOrWhiteSpace(tag)) return;
                string name = tag.Trim().Split(' ')[0];
                result = $"<{tag.Trim()}>{sel}</{name}>"; break;
            }
            case "#region ... #endregion": result = $"#region Region\n{sel.TrimEnd('\n')}\n{ind}#endregion"; break;
            default:
            {
                // Statement wrappers work on whole lines and indent the body one level.
                var (a, b) = SelectedLineRange(t, (s, e));
                string block = t.Substring(a, b - a);
                var inner = string.Join("\n", block.Split('\n').Select(l => l.Length == 0 ? l : unit + l));
                bool py = pick.EndsWith(":") || pick.Contains("except");
                string head = pick.StartsWith("if") ? "if (condition)" : pick.StartsWith("while") ? "while (condition)" : pick.StartsWith("for") ? "for (var i = 0; i < n; i++)" : pick.StartsWith("try") ? "try" : "";
                string res;
                if (py)
                {
                    string kw = pick.StartsWith("if") ? "if condition:" : pick.StartsWith("while") ? "while condition:" : pick.StartsWith("for") ? "for item in items:" : "try:";
                    res = ind + kw + "\n" + inner + (pick.StartsWith("try") ? "\n" + ind + "except Exception as ex:\n" + ind + unit + "raise" : "");
                }
                else if (pick == "{ ... } block") res = ind + "{\n" + inner + "\n" + ind + "}";
                else res = ind + head + "\n" + ind + "{\n" + inner + "\n" + ind + "}" + (pick.StartsWith("try") ? "\n" + ind + "catch (Exception ex)\n" + ind + "{\n" + ind + unit + "throw;\n" + ind + "}" : "");
                Edit(a, b, res, a, a + res.Length);
                return;
            }
        }
        Edit(s, e, result, s, s + result.Length);
    }

    private void UnwrapAtCaret()
    {
        if (Ed == null) return;
        string t = Doc; int c = Ed.Selection.Start;
        // Innermost bracket pair around the caret.
        var stack = new Stack<int>(); (int Open, int Close)? best = null;
        bool str = false, lineC = false; char q = '\0';
        for (int i = 0; i < t.Length; i++)
        {
            char ch = t[i];
            if (lineC) { if (ch == '\n') lineC = false; continue; }
            if (str) { if (ch == '\\') i++; else if (ch == q || ch == '\n') str = false; continue; }
            if (ch == '/' && i + 1 < t.Length && t[i + 1] == '/') { lineC = true; i++; continue; }
            if (ch is '"' or '\'') { str = true; q = ch; continue; }
            if (ch is '{' or '(' or '[') stack.Push(i);
            else if (ch is '}' or ')' or ']' && stack.Count > 0)
            {
                int o = stack.Pop();
                if (o < c && i >= c && (best == null || o > best.Value.Open)) best = (o, i);
            }
        }
        if (best is not { } p) { StatusText.Text = "Nothing to unwrap here."; return; }
        (int open, int close) = p;
        if (t[open] != '{')
        {
            string inner = t.Substring(open + 1, close - open - 1);
            Edit(open, close + 1, inner, open, open + inner.Length);
            return;
        }
        // A { } block: drop it together with the header line (if / for / while ... ) and de-indent the body.
        int headerStart = LineStart(t, open);
        string headerLine = t.Substring(headerStart, open - headerStart);
        if (headerLine.Trim().Length == 0 && headerStart > 0) headerStart = LineStart(t, headerStart - 1);    // brace on its own line
        int bodyStart = LineEnd(t, open) + 1, closeLine = LineStart(t, close);
        int closeEnd = LineEnd(t, close);
        if (bodyStart > closeLine) { Edit(open, close + 1, t.Substring(open + 1, close - open - 1).Trim(), open, open); return; }
        string unit = IndentUnit();
        var lines = t.Substring(bodyStart, closeLine - bodyStart).TrimEnd('\n').Split('\n').Select(l => l.StartsWith(unit) ? l.Substring(unit.Length) : l.TrimStart('\t'));
        string body = string.Join("\n", lines);
        Edit(headerStart, closeEnd, body, headerStart, headerStart + body.Length);
    }

    // ---- live templates ------------------------------------------------------------------------------

    private sealed class LiveTemplate { public string Abbr { get; set; } = ""; public string Desc { get; set; } = ""; public string Langs { get; set; } = "*"; public string Text { get; set; } = ""; }

    private static string TemplatesPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "livetemplates.json");
    private List<LiveTemplate>? _userTemplates;

    private static readonly LiveTemplate[] BuiltInTemplates =
    {
        new() { Abbr = "for", Desc = "for loop", Langs = ".cs,.java,.cpp,.c", Text = "for (int i = 0; i < $END$; i++)\n{\n\t\n}" },
        new() { Abbr = "for", Desc = "for loop", Langs = ".js,.ts,.jsx,.tsx", Text = "for (let i = 0; i < $END$; i++) {\n\t\n}" },
        new() { Abbr = "for", Desc = "for loop", Langs = ".py", Text = "for i in range($END$):\n\tpass" },
        new() { Abbr = "foreach", Desc = "foreach loop", Langs = ".cs", Text = "foreach (var item in $END$)\n{\n\t\n}" },
        new() { Abbr = "forof", Desc = "for...of loop", Langs = ".js,.ts,.jsx,.tsx", Text = "for (const item of $END$) {\n\t\n}" },
        new() { Abbr = "if", Desc = "if statement", Langs = ".cs,.java,.cpp,.c,.js,.ts,.jsx,.tsx", Text = "if ($END$)\n{\n\t\n}" },
        new() { Abbr = "if", Desc = "if statement", Langs = ".py", Text = "if $END$:\n\tpass" },
        new() { Abbr = "ifelse", Desc = "if / else", Langs = ".cs,.java,.cpp,.c,.js,.ts", Text = "if ($END$)\n{\n\t\n}\nelse\n{\n\t\n}" },
        new() { Abbr = "while", Desc = "while loop", Langs = ".cs,.java,.cpp,.c,.js,.ts", Text = "while ($END$)\n{\n\t\n}" },
        new() { Abbr = "try", Desc = "try / catch", Langs = ".cs,.java", Text = "try\n{\n\t$END$\n}\ncatch (Exception ex)\n{\n\tthrow;\n}" },
        new() { Abbr = "try", Desc = "try / except", Langs = ".py", Text = "try:\n\t$END$\nexcept Exception as ex:\n\traise" },
        new() { Abbr = "class", Desc = "class", Langs = ".cs", Text = "public class $FILE$\n{\n\t$END$\n}" },
        new() { Abbr = "prop", Desc = "auto property", Langs = ".cs", Text = "public $END$ Name { get; set; }" },
        new() { Abbr = "ctor", Desc = "constructor", Langs = ".cs", Text = "public $FILE$()\n{\n\t$END$\n}" },
        new() { Abbr = "cw", Desc = "Console.WriteLine", Langs = ".cs", Text = "Console.WriteLine($END$);" },
        new() { Abbr = "sout", Desc = "System.out.println", Langs = ".java", Text = "System.out.println($END$);" },
        new() { Abbr = "main", Desc = "main method", Langs = ".java", Text = "public static void main(String[] args) {\n\t$END$\n}" },
        new() { Abbr = "main", Desc = "main guard", Langs = ".py", Text = "if __name__ == \"__main__\":\n\t$END$" },
        new() { Abbr = "def", Desc = "function", Langs = ".py", Text = "def $END$():\n\tpass" },
        new() { Abbr = "fn", Desc = "function", Langs = ".js,.ts,.jsx,.tsx", Text = "function $END$() {\n\t\n}" },
        new() { Abbr = "log", Desc = "console.log", Langs = ".js,.ts,.jsx,.tsx", Text = "console.log($END$);" },
        new() { Abbr = "region", Desc = "#region", Langs = ".cs", Text = "#region $END$\n\n#endregion" },
        new() { Abbr = "todo", Desc = "TODO comment", Langs = "*", Text = "// TODO: $END$" },
        new() { Abbr = "date", Desc = "today's date", Langs = "*", Text = "$DATE$" },
    };

    private List<LiveTemplate> AllTemplates()
    {
        if (_userTemplates == null)
        {
            try { _userTemplates = File.Exists(TemplatesPath) ? JsonSerializer.Deserialize<List<LiveTemplate>>(File.ReadAllText(TemplatesPath)) ?? new() : new(); }
            catch { _userTemplates = new(); }
        }
        return _userTemplates.Concat(BuiltInTemplates).ToList();   // user templates first, so they win over a built-in with the same abbreviation
    }

    private IEnumerable<LiveTemplate> TemplatesFor(string ext) =>
        AllTemplates().Where(t => t.Langs == "*" || t.Langs.Split(',').Contains(ext, StringComparer.OrdinalIgnoreCase));

    private void InsertTemplate(LiveTemplate tpl, int start, int end)
    {
        if (Ed == null) return;
        string t = Doc, ind = LineIndentAt(t, start), unit = IndentUnit();
        string file = Path.GetFileNameWithoutExtension(SaveTarget()?.FilePath ?? "Untitled");
        string text = tpl.Text.Replace("$FILE$", file).Replace("$DATE$", DateTime.Now.ToString("yyyy-MM-dd")).Replace("$USER$", Environment.UserName)
            .Replace("\t", unit);
        int endMark = text.IndexOf("$END$", StringComparison.Ordinal);
        text = text.Replace("$END$", "");
        // Every line after the first keeps the indent of the line the template starts on.
        var lines = text.Split('\n');
        int caretInText = endMark < 0 ? text.Length : endMark;
        var sb = new StringBuilder(); int pos = 0, caret = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = i == 0 ? lines[i] : ind + lines[i];
            if (caret < 0 && caretInText <= pos + lines[i].Length) caret = sb.Length + (i == 0 ? 0 : ind.Length) + (caretInText - pos);
            sb.Append(line); if (i < lines.Length - 1) sb.Append('\n');
            pos += lines[i].Length + 1;
        }
        string result = sb.ToString();
        if (caret < 0) caret = result.Length;
        Edit(start, end, result, start + caret, start + caret);
    }

    private async Task InsertLiveTemplateAsync()
    {
        if (Ed == null) return;
        var list = TemplatesFor(FileExt()).ToList();
        string? pick = await ChooseAsync("Insert Live Template", list.Select(x => $"{x.Abbr} — {x.Desc}").ToList());
        var tpl = list.FirstOrDefault(x => $"{x.Abbr} — {x.Desc}" == pick);
        if (tpl == null) return;
        var (s, e) = Ed.Selection;
        InsertTemplate(tpl, s, e);
    }

    private async Task SaveLiveTemplateAsync()
    {
        if (Ed == null) return;
        var (s, e) = Ed.Selection;
        if (s == e) { StatusText.Text = "Select the text to save as a template first."; return; }
        string? abbr = await PromptAsync("Save as Live Template", "Abbreviation (typed, then Tab):", "");
        if (string.IsNullOrWhiteSpace(abbr) || !Regex.IsMatch(abbr.Trim(), @"^\w+$")) { if (abbr != null) StatusText.Text = "An abbreviation is one word."; return; }
        string? desc = await PromptAsync("Save as Live Template", "Description:", abbr.Trim());
        string ext = FileExt();
        string text = Doc.Substring(s, e - s);
        string ind = LineIndentAt(Doc, s);
        text = string.Join("\n", text.Split('\n').Select(l => l.StartsWith(ind) ? l.Substring(ind.Length) : l));
        AllTemplates();
        _userTemplates!.RemoveAll(x => x.Abbr == abbr.Trim() && x.Langs == (ext == "" ? "*" : ext));
        _userTemplates.Add(new LiveTemplate { Abbr = abbr.Trim(), Desc = desc ?? abbr.Trim(), Langs = ext == "" ? "*" : ext, Text = text });
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TemplatesPath)!);
            File.WriteAllText(TemplatesPath, JsonSerializer.Serialize(_userTemplates, new JsonSerializerOptions { WriteIndented = true }));
            StatusText.Text = $"Live template '{abbr.Trim()}' saved — type it and press Tab.";
        }
        catch (Exception ex) { StatusText.Text = "Could not save the template: " + ex.Message; }
    }

    /// <summary>Tab after an abbreviation (at the start of a line or after a space) expands its live template.</summary>
    private bool TryExpandTemplateAtCaret()
    {
        if (Ed == null || !SettingsService.GetBool("editor.tabExpandsTemplates", true)) return false;
        var (s, e) = Ed.Selection;
        if (s != e) return false;
        string t = Doc;
        int ws = s;
        while (ws > 0 && (char.IsLetterOrDigit(t[ws - 1]) || t[ws - 1] == '_')) ws--;
        if (ws == s || (ws > 0 && t[ws - 1] is not (' ' or '\t' or '\n'))) return false;
        if (s < t.Length && t[s] is not (' ' or '\t' or '\r' or '\n' or ')' or '}' or ';')) return false;
        string word = t.Substring(ws, s - ws);
        var tpl = TemplatesFor(FileExt()).FirstOrDefault(x => x.Abbr == word);
        if (tpl == null) return false;
        InsertTemplate(tpl, ws, s);
        return true;
    }

    // ---- generate --------------------------------------------------------------------------------------

    private async Task GenerateAsync()
    {
        if (Ed == null) return;
        string ext = FileExt();
        if (ext is not (".cs" or ".java")) { LspCodeActions("Generate"); return; }
        string? pick = await ChooseAsync("Generate", ext == ".cs"
            ? new[] { "Constructor", "Properties from fields", "ToString()", "Equals() and GetHashCode()" }
            : new[] { "Constructor", "Getters and setters", "toString()", "equals() and hashCode()" });
        if (pick == null) return;

        string t = Doc; int caret = Ed.Selection.End;
        int ls = LineStart(t, caret);
        string ind = LineIndentAt(t, caret);
        // Fields of the class the caret is in: declarations ending in ';' one brace level inside the class, with no '(' in them.
        var (className, fields) = ClassFields(t, caret, ext);
        if (className == null) { StatusText.Text = "Put the caret inside a class."; return; }
        if (ind.Length == 0) ind = IndentUnit();
        string u = IndentUnit();
        string cap(string n) => char.ToUpperInvariant(n.TrimStart('_')[0]) + n.TrimStart('_').Substring(1);
        string low(string n) => char.ToLowerInvariant(n.TrimStart('_')[0]) + n.TrimStart('_').Substring(1);
        var sb = new StringBuilder();
        switch (pick)
        {
            case "Constructor":
                sb.Append($"{ind}public {className}({string.Join(", ", fields.Select(f => f.Type + " " + low(f.Name)))})\n{ind}{{\n");
                foreach (var f in fields) sb.Append($"{ind}{u}{(ext == ".java" ? "this." : (low(f.Name) == f.Name ? "this." : ""))}{f.Name} = {low(f.Name)};\n");
                sb.Append($"{ind}}}");
                break;
            case "Properties from fields":
                sb.Append(string.Join("\n", fields.Select(f => $"{ind}public {f.Type} {cap(f.Name)} {{ get => {f.Name}; set => {f.Name} = value; }}")));
                break;
            case "Getters and setters":
                sb.Append(string.Join("\n\n", fields.Select(f => $"{ind}public {f.Type} get{cap(f.Name)}() {{\n{ind}{u}return {f.Name};\n{ind}}}\n\n{ind}public void set{cap(f.Name)}({f.Type} {f.Name}) {{\n{ind}{u}this.{f.Name} = {f.Name};\n{ind}}}")));
                break;
            case "ToString()":
                sb.Append($"{ind}public override string ToString() => $\"{className} {{{{ {string.Join(", ", fields.Select(f => f.Name.TrimStart('_') + " = {" + f.Name + "}"))} }}}}\";");
                break;
            case "toString()":
                sb.Append($"{ind}@Override\n{ind}public String toString() {{\n{ind}{u}return \"{className}{{\" + {string.Join(" + \", \" + ", fields.Select(f => $"\"{f.Name}=\" + {f.Name}"))} + \"}}\";\n{ind}}}");
                break;
            case "Equals() and GetHashCode()":
                sb.Append($"{ind}public override bool Equals(object? obj) => obj is {className} o && {(fields.Count == 0 ? "true" : string.Join(" && ", fields.Select(f => $"Equals({f.Name}, o.{f.Name})")))};\n\n");
                sb.Append($"{ind}public override int GetHashCode() => HashCode.Combine({string.Join(", ", fields.Select(f => f.Name))});");
                break;
            case "equals() and hashCode()":
                sb.Append($"{ind}@Override\n{ind}public boolean equals(Object obj) {{\n{ind}{u}if (this == obj) return true;\n{ind}{u}if (!(obj instanceof {className})) return false;\n{ind}{u}{className} o = ({className}) obj;\n{ind}{u}return {(fields.Count == 0 ? "true" : string.Join(" && ", fields.Select(f => $"java.util.Objects.equals({f.Name}, o.{f.Name})")))};\n{ind}}}\n\n");
                sb.Append($"{ind}@Override\n{ind}public int hashCode() {{\n{ind}{u}return java.util.Objects.hash({string.Join(", ", fields.Select(f => f.Name))});\n{ind}}}");
                break;
        }
        string text = sb.ToString() + "\n";
        Edit(ls, ls, text, ls + text.Length, ls + text.Length);
        StatusText.Text = "Generated " + pick + ".";
    }

    private static (string? Class, List<(string Type, string Name)> Fields) ClassFields(string t, int caret, string ext)
    {
        var fields = new List<(string, string)>();
        // Innermost class / struct / record block that contains the caret.
        var stack = new Stack<int>(); (int Open, int Close, string Name)? best = null;
        var header = new Regex(@"\b(?:class|struct|record|interface)\s+(\w+)[^{;]*$");
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] == '{') stack.Push(i);
            else if (t[i] == '}' && stack.Count > 0)
            {
                int o = stack.Pop();
                if (o < caret && i >= caret)
                {
                    int hs = Math.Max(0, o - 400);
                    var m = header.Match(t.Substring(hs, o - hs).Replace("\r", ""));
                    if (m.Success && (best == null || o > best.Value.Open)) best = (o, i, m.Groups[1].Value);
                }
            }
        }
        if (best is not { } b) return (null, fields);
        // Read the body at depth 0, skipping nested blocks.
        int depth = 0; var line = new StringBuilder();
        for (int i = b.Open + 1; i < b.Close; i++)
        {
            char c = t[i];
            if (c == '{') { depth++; line.Clear(); continue; }
            if (c == '}') { depth--; line.Clear(); continue; }
            if (depth > 0) continue;
            if (c == ';')
            {
                var m = Regex.Match(line.ToString().Trim(), @"^(?:(?:public|private|protected|internal|readonly|final|static|volatile)\s+)*([\w<>\[\],.?]+)\s+(\w+)\s*(?:=.*)?$", RegexOptions.Singleline);
                string stmt = line.ToString();
                if (m.Success && !stmt.Contains('(') && !Regex.IsMatch(stmt, @"\b(static|const)\b") && m.Groups[1].Value is not ("return" or "var" or "using" or "namespace"))
                    fields.Add((m.Groups[1].Value, m.Groups[2].Value));
                line.Clear();
            }
            else line.Append(c);
        }
        return (b.Name, fields);
    }

    // ---- imports / copyright / cleanup -----------------------------------------------------------------

    private void OptimizeImports()
    {
        if (Ed == null) return;
        string t = Doc, ext = FileExt();
        string[] lines = t.Split('\n');
        Regex rx = ext switch
        {
            ".cs" => new Regex(@"^\s*(global\s+)?using\s+(static\s+)?[\w.=\s]+;\s*$"),
            ".java" => new Regex(@"^\s*import\s+(static\s+)?[\w.*]+;\s*$"),
            ".py" => new Regex(@"^\s*(import\s+[\w., ]+|from\s+[\w.]+\s+import\s+[\w., *()]+)\s*$"),
            ".js" or ".ts" or ".jsx" or ".tsx" => new Regex(@"^\s*import\b.*['""];?\s*$"),
            _ => null!,
        };
        if (rx == null) { StatusText.Text = "Optimize Imports supports C#, Java, Python, JavaScript and TypeScript."; return; }
        int first = Array.FindIndex(lines, l => rx.IsMatch(l.TrimEnd('\r')));
        if (first < 0) { StatusText.Text = "No imports found."; return; }
        int last = first;
        for (int i = first; i < lines.Length; i++) { string l = lines[i].TrimEnd('\r'); if (rx.IsMatch(l)) last = i; else if (l.Trim().Length != 0 && !l.TrimStart().StartsWith("//") && !l.TrimStart().StartsWith("#")) break; }
        var block = lines.Skip(first).Take(last - first + 1).Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        string rest = string.Join("\n", lines.Take(first).Concat(lines.Skip(last + 1)));
        int before = block.Count;

        bool Used(string name) => Regex.IsMatch(rest, $@"(?<![\w.]){Regex.Escape(name)}\b");
        IEnumerable<string> outLines = block.Distinct();
        if (ext == ".java")
            outLines = outLines.Where(l => l.Contains('*') || l.Contains(" static ") || Used(l.TrimEnd(';').Split('.').Last().Trim()));
        else if (ext == ".py")
            outLines = outLines.Select(l =>
            {
                var m = Regex.Match(l, @"^(\s*)(import|from\s+[\w.]+\s+import)\s+(.+)$");
                if (!m.Success || l.Contains('*')) return l;
                var kept = m.Groups[3].Value.Trim('(', ')', ' ').Split(',').Select(x => x.Trim()).Where(x => x.Length > 0)
                    .Where(x => Used((x.Contains(" as ") ? x.Split(" as ").Last() : x.Split('.')[0]).Trim())).ToList();
                return kept.Count == 0 ? "" : m.Groups[1].Value + m.Groups[2].Value + " " + string.Join(", ", kept);
            }).Where(l => l.Length > 0);
        else if (ext is ".js" or ".ts" or ".jsx" or ".tsx")
            outLines = outLines.Select(l =>
            {
                var m = Regex.Match(l, @"^import\s+(?:(\w+)\s*,?\s*)?(?:\{([^}]*)\})?\s*from\s*(['""].+['""]);?$");
                if (!m.Success) return l;                                       // side-effect imports and namespace imports stay
                var def = m.Groups[1].Success && Used(m.Groups[1].Value) ? m.Groups[1].Value : null;
                var named = m.Groups[2].Value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0 && Used((x.Contains(" as ") ? x.Split(" as ").Last() : x).Trim())).ToList();
                if (def == null && named.Count == 0) return "";
                string names = string.Join(", ", new[] { def }.Where(x => x != null).Concat(new[] { named.Count > 0 ? "{ " + string.Join(", ", named) + " }" : null }.Where(x => x != null)));
                return $"import {names} from {m.Groups[3].Value};";
            }).Where(l => l.Length > 0);

        var sorted = ext switch
        {
            ".cs" => outLines.OrderBy(l => Regex.Match(l, @"using\s+(static\s+)?([\w.]+)").Groups[2].Value.StartsWith("System") ? 0 : 1)
                             .ThenBy(l => Regex.Match(l, @"using\s+(static\s+)?([\w.= ]+)").Groups[2].Value, StringComparer.Ordinal),
            ".py" => outLines.OrderBy(l => l.TrimStart().StartsWith("import") ? 0 : 1).ThenBy(l => l, StringComparer.Ordinal),
            _ => outLines.OrderBy(l => l, StringComparer.Ordinal),
        };
        var final = sorted.ToList();
        int a = string.Join("\n", lines.Take(first)).Length + (first > 0 ? 1 : 0);
        int b = a + string.Join("\n", lines.Skip(first).Take(last - first + 1)).TrimEnd('\r').Length;
        string replacement = string.Join("\n", final);
        if (replacement == t.Substring(a, b - a).Replace("\r", "")) { StatusText.Text = "Imports are already tidy."; return; }
        Edit(a, b, replacement, a, a + replacement.Length);
        StatusText.Text = $"Imports tidied ({before} → {final.Count}).";
    }

    private async Task UpdateCopyrightAsync()
    {
        if (Ed == null) return;
        string owner = SettingsService.GetString("editor.copyrightOwner", "");
        string? entered = await PromptAsync("Update Copyright", "Copyright owner:", owner.Length > 0 ? owner : Environment.UserName);
        if (string.IsNullOrWhiteSpace(entered)) return;
        SettingsService.Set("editor.copyrightOwner", entered.Trim());
        string ext = FileExt(), t = Doc;
        string open = ext is ".py" or ".rb" or ".sh" or ".yml" or ".yaml" ? "# " : ext is ".html" or ".xml" or ".xaml" or ".axaml" ? "<!-- " : ext is ".sql" ? "-- " : "// ";
        string close = ext is ".html" or ".xml" or ".xaml" or ".axaml" ? " -->" : "";
        string line = $"{open}Copyright (c) {DateTime.Now.Year} {entered.Trim()}. All rights reserved.{close}";
        int end = LineEnd(t, 0);
        string first = t.Substring(0, end).TrimEnd('\r');
        if (first.Contains("Copyright", StringComparison.OrdinalIgnoreCase)) { Edit(0, first.Length, line, 0, 0); StatusText.Text = "Copyright line updated."; return; }
        // Keep a leading XML declaration or shebang on top.
        int at = first.StartsWith("<?xml") || first.StartsWith("#!") ? end + 1 : 0;
        Edit(at, at, line + "\n", at, at);
        StatusText.Text = "Copyright line added.";
    }

    private void CodeCleanup()
    {
        if (Ed == null) return;
        string t = Doc;
        string crlf = t.Contains("\r\n") ? "\r\n" : "\n";
        var lines = t.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd(' ', '\t')).ToList();
        var outp = new List<string>(); int blanks = 0;
        foreach (var l in lines) { if (l.Length == 0) { if (++blanks > 2) continue; } else blanks = 0; outp.Add(l); }
        while (outp.Count > 1 && outp[^1].Length == 0 && outp[^2].Length == 0) outp.RemoveAt(outp.Count - 1);
        if (outp.Count == 0 || outp[^1].Length != 0) outp.Add("");            // exactly one final newline
        string r = string.Join(crlf, outp);
        if (r == t) { StatusText.Text = "Nothing to clean up."; return; }
        int caret = Math.Min(Ed.Selection.End, r.Length);
        Edit(0, t.Length, r, caret, caret);
        StatusText.Text = "Cleaned trailing whitespace, extra blank lines and the final newline.";
    }

    // ---- inspect / analyze -----------------------------------------------------------------------------

    private async Task InspectAsync(bool currentFileOnly)
    {
        string? root = _workspacePath;
        var doc = SaveTarget();
        IEnumerable<string> files;
        if (currentFileOnly) { if (doc == null || string.IsNullOrEmpty(doc.FilePath)) { StatusText.Text = "Open a saved file first."; return; } files = new[] { doc.FilePath }; }
        else { if (root == null) { StatusText.Text = "Open a folder first."; return; } files = EnumerateSourceFiles(root).ToList(); }
        StatusText.Text = "Inspecting…";
        var found = await Task.Run(() =>
        {
            var list = new List<string>();
            int shown = 0;
            foreach (var f in files)
            {
                string[] lines; try { lines = File.ReadAllLines(f); } catch { continue; }
                string rel = root != null ? Path.GetRelativePath(root, f) : f;
                bool tabs = false, spaces = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i];
                    void Add(string msg) { if (shown++ < 400) list.Add($"  {rel}:{i + 1}  {msg}"); }
                    if (Regex.IsMatch(l, @"\b(TODO|FIXME|HACK|XXX)\b")) Add("note: " + l.Trim());
                    if (l.Length > 160) Add($"line is {l.Length} characters long");
                    if (l.Length > 0 && l != l.TrimEnd()) Add("trailing whitespace");
                    if (l.StartsWith('\t')) tabs = true; else if (l.StartsWith("  ")) spaces = true;
                }
                if (tabs && spaces) list.Add($"  {rel}  mixes tab and space indentation");
            }
            return (list, shown);
        });
        var sb = new StringBuilder(currentFileOnly ? "Analysis of the current file:\n" : "Inspection of the workspace:\n");
        sb.AppendLine($"  {_problems.Count} language-server problem{(_problems.Count == 1 ? "" : "s")} (see the Problems tab)");
        if (found.list.Count == 0) sb.AppendLine("  no style issues found.");
        foreach (var l in found.list) sb.AppendLine(l);
        if (found.shown > 400) sb.AppendLine($"  … and {found.shown - 400} more");
        AppendOutput(sb.ToString());
        StatusText.Text = found.list.Count == 0 ? "Inspection found nothing." : $"{found.shown} finding{(found.shown == 1 ? "" : "s")} — see Output.";
    }

    private async Task AnalyzeStackTraceAsync()
    {
        string text = Clipboard != null ? (await Clipboard.TryGetTextAsync() ?? "") : "";
        var hits = new List<(string Path, int Line, string Shown)>();
        foreach (Match m in Regex.Matches(text, @"(?<p>(?:[A-Za-z]:)?[^\s:()""'<>|]+\.\w{1,6})(?::line |:| line |\()(?<l>\d+)"))
        {
            string p = m.Groups["p"].Value.Replace('/', Path.DirectorySeparatorChar);
            if (!File.Exists(p) && _workspacePath != null)
            {
                string name = Path.GetFileName(p);
                p = EnumerateSourceFiles(_workspacePath).FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)) ?? "";
            }
            if (p.Length > 0 && File.Exists(p)) hits.Add((p, int.Parse(m.Groups["l"].Value), $"{Path.GetFileName(p)}:{m.Groups["l"].Value}  ({p})"));
        }
        hits = hits.DistinctBy(h => (h.Path, h.Line)).ToList();
        if (hits.Count == 0) { StatusText.Text = "Copy a stack trace first — no file locations found in the clipboard."; return; }
        string? pick = await ChooseAsync("Stack trace — open location", hits.Select(h => h.Shown).ToList());
        var h2 = hits.FirstOrDefault(h => h.Shown == pick);
        if (h2.Path != null) GoTo(h2.Path, h2.Line - 1, 0);
    }

    // ---- changes (git) ------------------------------------------------------------------------------------

    private async Task JumpChangeAsync(int dir)
    {
        var doc = SaveTarget();
        if (doc == null || string.IsNullOrEmpty(doc.FilePath) || _workspacePath == null) { StatusText.Text = "Open a saved file in a git workspace first."; return; }
        var (code, output, _) = await RunGitAsync(new[] { "diff", "-U0", "--", doc.FilePath }, _workspacePath);
        if (code != 0) { StatusText.Text = "No git changes available."; return; }
        var starts = Regex.Matches(output, @"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@", RegexOptions.Multiline)
            .Select(m => Math.Max(0, int.Parse(m.Groups[1].Value) - 1)).Distinct().OrderBy(x => x).ToList();
        if (starts.Count == 0) { StatusText.Text = "No uncommitted changes in this file."; return; }
        int line = CaretLine();
        int target = dir > 0 ? starts.FirstOrDefault(x => x > line, starts[0]) : starts.LastOrDefault(x => x < line, starts[^1]);
        MoveCaretTo(target, 0);
        StatusText.Text = $"Change {starts.IndexOf(target) + 1} of {starts.Count}";
    }

    // ---- recent --------------------------------------------------------------------------------------------

    private List<string> LoadRecent(string key)
    {
        try { return JsonSerializer.Deserialize<List<string>>(SettingsService.GetString(key, "[]")) ?? new(); } catch { return new(); }
    }

    private void AddRecent(string key, string path)
    {
        var list = LoadRecent(key);
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        SettingsService.Set(key, JsonSerializer.Serialize(list.Take(key.EndsWith("Folders") ? 12 : 30).ToList()));
        if (key.EndsWith("Folders")) RebuildRecentMenu();
    }

    private void RebuildRecentMenu()
    {
        var menu = TitleBarPart.OpenRecentMenu;
        menu.Items.Clear();
        var folders = LoadRecent("workspace.recentFolders").Where(p => Directory.Exists(p) || File.Exists(p)).ToList();
        if (folders.Count == 0) { menu.Items.Add(new MenuItem { Header = "No recent folders", IsEnabled = false }); return; }
        foreach (var f in folders)
        {
            var mi = new MenuItem { Header = f.EndsWith(WorkspaceExt, StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(f) + " (workspace)" : f };
            mi.Click += async (_, _) => await OpenWorkspacePathAsync(f);
            menu.Items.Add(mi);
        }
    }

    private async Task RecentFilesAsync()
    {
        var files = LoadRecent("workspace.recentFiles").Where(File.Exists).ToList();
        if (files.Count == 0) { StatusText.Text = "No recent files."; return; }
        string? pick = await ChooseAsync("Recent Files", files);
        if (pick != null) OpenDocument(pick, preview: false);
    }

    private async Task RecentlyChangedAsync()
    {
        var changed = OpenDocuments.Where(d => d.IsDirty && !string.IsNullOrEmpty(d.FilePath)).Select(d => d.FilePath)
            .Concat(LoadRecent("workspace.recentFiles")).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Take(20).ToList();
        if (changed.Count == 0) { StatusText.Text = "Nothing changed recently."; return; }
        string? pick = await ChooseAsync("Recently Changed Files", changed);
        if (pick != null) OpenDocument(pick, preview: false);
    }

    private async Task RecentLocationsAsync()
    {
        var locs = _navBack.AsEnumerable().Reverse().Select(l => (l.Path, l.Line, l.Col)).Where(l => l.Path.Length > 0).Take(30).ToList();
        if (locs.Count == 0) { StatusText.Text = "No recent locations."; return; }
        string Label((string Path, int Line, int Col) l) => $"{Path.GetFileName(l.Path)}:{l.Line + 1}   {l.Path}";
        string? pick = await ChooseAsync("Recent Locations", locs.Select(Label).ToList());
        var t = locs.FirstOrDefault(l => Label(l) == pick);
        if (t.Path != null) await GoToLocationAsync((t.Path, t.Line, t.Col));
    }

    private void SwitchGroup()
    {
        if (!IsSplit || _editor2 == null || _editor == null) { StatusText.Text = "Split the editor first."; return; }
        _secondaryFocused = !_secondaryFocused;
        Ed?.FocusEditor();
    }

    // ---- compare -------------------------------------------------------------------------------------------

    private async Task CompareWithFileAsync()
    {
        var doc = SaveTarget();
        if (doc == null) { StatusText.Text = "Open a file first."; return; }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Compare With", AllowMultiple = false });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } other) return;
        string mine = ReferenceEquals(doc, _activeDoc) && _editor != null ? _editor.Text : doc.Content;
        OpenDiff(doc.Name, Path.GetFileName(other), mine, File.ReadAllText(other));
    }

    private async Task CompareWithClipboardAsync()
    {
        var doc = SaveTarget();
        if (doc == null || Clipboard == null) { StatusText.Text = "Open a file first."; return; }
        string clip = await Clipboard.TryGetTextAsync() ?? "";
        string mine = ReferenceEquals(doc, _activeDoc) && _editor != null ? _editor.Text : doc.Content;
        OpenDiff(doc.Name, "clipboard", mine, clip);
    }

    /// <summary>A unified diff (3 lines of context) between two texts, opened in a new untitled tab.</summary>
    private void OpenDiff(string leftName, string rightName, string left, string right)
    {
        string[] a = left.Replace("\r\n", "\n").Split('\n'), b = right.Replace("\r\n", "\n").Split('\n');
        int pre = 0; while (pre < a.Length && pre < b.Length && a[pre] == b[pre]) pre++;
        int suf = 0; while (suf < a.Length - pre && suf < b.Length - pre && a[a.Length - 1 - suf] == b[b.Length - 1 - suf]) suf++;
        int n = a.Length - pre - suf, m = b.Length - pre - suf;
        if (n == 0 && m == 0) { StatusText.Text = "The files are identical."; return; }
        if ((long)n * m > 16_000_000) { StatusText.Text = "Too different to compare (the differing part is over 4000 lines each)."; return; }

        var ops = new List<(char Op, string Line)>();
        for (int i = 0; i < pre; i++) ops.Add((' ', a[i]));
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--) for (int j = m - 1; j >= 0; j--)
            lcs[i, j] = a[pre + i] == b[pre + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[pre + x] == b[pre + y]) { ops.Add((' ', a[pre + x])); x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) { ops.Add(('-', a[pre + x])); x++; }
            else { ops.Add(('+', b[pre + y])); y++; }
        }
        while (x < n) ops.Add(('-', a[pre + x++]));
        while (y < m) ops.Add(('+', b[pre + y++]));
        for (int i = a.Length - suf; i < a.Length; i++) ops.Add((' ', a[i]));

        var sb = new StringBuilder($"--- {leftName}\n+++ {rightName}\n");
        const int ctx = 3;
        var keep = new bool[ops.Count];
        for (int i = 0; i < ops.Count; i++) if (ops[i].Op != ' ') for (int k = Math.Max(0, i - ctx); k <= Math.Min(ops.Count - 1, i + ctx); k++) keep[k] = true;
        int la = 0, lb = 0; bool gap = false;
        for (int i = 0; i < ops.Count; i++)
        {
            if (keep[i]) { if (gap) { sb.AppendLine($"@@ line {la + 1} (left) / {lb + 1} (right) @@"); gap = false; } sb.Append(ops[i].Op).Append(' ').AppendLine(ops[i].Line); }
            else gap = true;
            if (ops[i].Op != '+') la++;
            if (ops[i].Op != '-') lb++;
        }
        CreateNewFile();
        var d = _activeDoc!;
        d.Name = $"Compare-{leftName}.diff";
        d.Content = sb.ToString();
        if (_editor != null) { _suppressEditorEvents = true; _editor.Text = d.Content; _suppressEditorEvents = false; }
        d.SavedContent = d.Content;
        StatusText.Text = $"{ops.Count(o => o.Op == '-')} lines removed, {ops.Count(o => o.Op == '+')} added.";
    }
}
