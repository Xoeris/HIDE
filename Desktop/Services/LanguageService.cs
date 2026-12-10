using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace HIDE.Services;

/// <summary>Maps a file to the native editor's language id (ported from the WPF LanguageService).</summary>
public static class LanguageService
{
    /// <summary>LSP languageId string for a file, or null when no language server applies.</summary>
    public static string? DetectLspId(string? filepath)
    {
        if (string.IsNullOrWhiteSpace(filepath)) return null;
        string name = Path.GetFileName(filepath).ToLowerInvariant();
        if (name == "dockerfile" || name.StartsWith("dockerfile.") || name.EndsWith(".dockerfile")) return "dockerfile";
        return Path.GetExtension(filepath).ToLowerInvariant() switch
        {
            ".c" or ".h" => "c",
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" => "cpp",
            ".cs" or ".csx" => "csharp",
            ".java" => "java",   // not .kt/.kts: jdtls does not understand Kotlin
            ".go" => "go",
            ".rs" => "rust",
            ".py" or ".pyi" or ".pyw" => "python",
            ".ts" or ".tsx" => "typescript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
            ".html" or ".htm" or ".xhtml" => "html",
            ".css" or ".scss" or ".less" or ".sass" => "css",
            ".json" or ".jsonc" => "json",
            ".yaml" or ".yml" => "yaml",
            ".md" or ".markdown" or ".mdx" => "markdown",
            ".txt" or ".text" => "plaintext",
            ".sh" or ".bash" or ".zsh" => "shellscript",
            ".php" or ".phtml" => "php",
            ".toml" => "toml",
            ".xml" or ".xaml" or ".axaml" or ".csproj" or ".vbproj" or ".props" or ".targets" or ".xsd" or ".xsl" or ".svg" or ".plist" => "xml",
            _ => null,
        };
    }

    /// <summary>
    /// Guesses the highlighting language of text that has no file name yet (an untitled tab), from what the code looks
    /// like: a shebang or distinctive statements of each language, scored over the first few KB. Returns 0 (plain text)
    /// unless one language clearly wins, so a few ambiguous lines stay unhighlighted rather than wrongly coloured.
    /// </summary>
    public static int DetectLanguageFromContent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string s = text.Length > 8192 ? text[..8192] : text;
        string head = s.TrimStart();

        // Unambiguous openings first.
        if (head.StartsWith("#!"))
        {
            string first = head.Split('\n', 2)[0];
            if (first.Contains("python")) return 2;
            if (first.Contains("node") || first.Contains("deno") || first.Contains("bun")) return 3;
            if (first.Contains("pwsh") || first.Contains("powershell")) return 7;
            return 11;   // sh, bash, zsh...
        }
        if (head.StartsWith("<?xml") || head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase)) return 4;
        if (head.StartsWith("@echo off", StringComparison.OrdinalIgnoreCase)) return 6;
        if ((head.StartsWith('{') || head.StartsWith('[')) && LooksLikeJson(head)) return 3;

        // NonBacktracking guarantees time linear in the text for every pattern: this runs on the UI thread while the user
        // types, and a backtracking engine can take exponential time on an unlucky line (it hung on plain prose).
        const RegexOptions M = RegexOptions.Multiline;
        int Count(string pattern, RegexOptions o = M)
        {
            try { return Regex.Matches(s, pattern, o | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100)).Count; }
            catch (RegexMatchTimeoutException) { return 0; }
        }
        var score = new Dictionary<int, int>
        {
            // C family (C, C++, C#, Java, Go, Rust, Kotlin, Swift, PHP) share one highlighter.
            [1] = Count(@"^\s*(using|namespace|package|import)\s+[\w.]+\s*;") * 3 + Count(@"^\s*#include\s*[<""]") * 4
                  + Count(@"\b(public|private|protected|internal|static)\s+(class|void|int|string|bool|override|async|readonly|record|interface|struct|enum)\b") * 2
                  + Count(@"^\s*(fn|func|impl|struct|enum)\s+\w+") * 2 + Count(@";\s*$") + Count(@"^\s*[{}]\s*$"),
            [2] = Count(@"^\s*def\s+\w+\s*\(.*\)\s*(->.*)?:\s*$") * 4 + Count(@"^\s*(from\s+[\w.]+\s+)?import\s+[\w.]+(\s+as\s+\w+)?\s*$") * 2
                  + Count(@"^\s*(class\s+\w+(\(.*\))?|if\s+.+|elif\s+.+|else|for\s+.+\s+in\s+.+|while\s+.+|try|except.*|with\s+.+)\s*:\s*$") * 2
                  + Count(@"\b(self|None|True|False|print)\b"),
            [3] = Count(@"\b(function\s*\w*\s*\(|const\s+\w+\s*=|let\s+\w+\s*=|=>|console\.\w+|require\s*\(|export\s+(default|const|function|class))") * 2
                  + Count(@"^\s*import\s+.+\s+from\s+['""]") * 3 + Count(@"\b(interface|type)\s+\w+\s*[={]")
                  + Count(@"[\w)]\s*:\s*(string|number|boolean|any|void|unknown)\b") * 2 + Count(@"`[^`]*\$\{") * 2,
            [4] = Count(@"</?[a-zA-Z][\w:-]*(\s[^<>\n]*)?/?>") * 2,
            // A selector line ("body {", ".card > h1 {") has no parentheses or '=', unlike "if (x) {" or "x = {".
            [5] = Count(@"^\s*[.#@\w-][\w\s.#:>+~,*\[\]""'-]*\{\s*$") * 2 + Count(@"^\s*[\w-]+\s*:\s*[^;{}()=\n]+;\s*$") * 2,
            [7] = Count(@"\$\w+\s*=|\b(Write-Host|Get-\w+|Set-\w+|param\s*\()", RegexOptions.IgnoreCase) * 2,
            [9] = Count(@"^[\w-]+:\s*\S.*$") + Count(@"^\s+-\s+\S") + (head.StartsWith("---") ? 3 : 0),
            [10] = Count(@"^#{1,6}\s+\S") * 2 + Count(@"^\s*[-*]\s+\S") + Count(@"\[[^\]]+\]\([^)]+\)") * 2 + Count(@"^```") * 2,
            [11] = Count(@"^\s*(echo|export|cd|sudo|apt|fi|then|done|esac)\b") * 2 + Count(@"\$\{?\w+\}?") ,
            [12] = Count(@"\b(SELECT\s+.+\s+FROM|INSERT\s+INTO|UPDATE\s+\w+\s+SET|CREATE\s+TABLE|DELETE\s+FROM)\b", RegexOptions.IgnoreCase) * 4,
        };
        // Braces and semicolons also appear in JS/CSS: only count them for C when C-specific evidence exists.
        if (Count(@"^\s*(using|namespace|package|fn|func|impl|struct)\s|#include|\b(public|private)\s") == 0) score[1] /= 3;

        var best = score.OrderByDescending(kv => kv.Value).First();
        int second = score.Where(kv => kv.Key != best.Key).Max(kv => kv.Value);
        return best.Value >= 4 && best.Value >= second + 2 ? best.Key : 0;
    }

    private static bool LooksLikeJson(string s)
    {
        try { using var _ = System.Text.Json.JsonDocument.Parse(s, new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip }); return true; }
        catch { return Regex.IsMatch(s, "^\\s*[\\[{]\\s*\"[\\w-]+\"\\s*:"); }   // still being typed
    }

    public static int DetectLanguage(string? filepath)
    {
        if (string.IsNullOrWhiteSpace(filepath)) return 0;

        string fileName = Path.GetFileName(filepath);
        string ext = Path.GetExtension(filepath).ToLowerInvariant();
        string lower = fileName.ToLowerInvariant();

        if (lower == "dockerfile" || lower.StartsWith("dockerfile.")) return 15;
        if (lower is "makefile" or "gnumakefile" or "gradlew" or "gradlew.bat") return 13;
        if (lower is ".gitignore" or ".gitattributes" or ".editorconfig" or ".env") return 8;

        return ext switch
        {
            ".c" or ".cpp" or ".h" or ".hpp" or ".cc" or ".hh" or ".cs" or ".csx" or ".java" or ".kt" or ".kts" or ".go" or ".rs" or ".swift" or ".dart" or ".php" => 1,
            ".py" or ".pyi" or ".pyc" or ".pyw" => 2,
            ".js" or ".ts" or ".jsx" or ".tsx" or ".mjs" or ".cjs" or ".json" or ".jsonc" => 3,
            ".html" or ".htm" or ".xhtml" or ".xml" or ".xaml" or ".axaml" or ".csproj" or ".sln" or ".plist" or ".svg" => 4,
            ".css" or ".scss" or ".less" or ".sass" => 5,
            ".bat" or ".cmd" => 6,
            ".ps1" or ".psm1" or ".psd1" => 7,
            ".ini" or ".properties" or ".toml" or ".env" or ".cfg" or ".conf" or ".config" => 8,
            ".yaml" or ".yml" => 9,
            ".md" or ".markdown" or ".mdx" or ".txt" or ".log" => 10,
            ".sh" or ".bash" or ".zsh" or ".fish" => 11,
            ".sql" => 12,
            ".gradle" => 1,
            _ => 0,
        };
    }
}
