using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;


namespace HIDE.AI.Agent.Tools
{
    public class FileSystemTool : IAgentTool
    {
        public string Name => "file_system";
        public ToolRiskLevel RiskLevel => ToolRiskLevel.Destructive; // conservative: tool handles both reads and writes
        public string Description => "Read, write, edit, list, search, replace, read/insert/delete/replace by line number, create directories, delete, rename, move, copy, and render files in the workspace.";
        public string ParametersJsonSchema => @"{
            ""type"": ""object"",
            ""properties"": {
                ""action"": { ""type"": ""string"", ""enum"": [""list"", ""read"", ""search"", ""write"", ""edit"", ""replace"", ""create_dir"", ""delete"", ""rename"", ""move"", ""copy"", ""read_lines"", ""insert"", ""delete_lines"", ""replace_lines"", ""render_xtf""] },
                ""path"": { ""type"": ""string"" },
                ""source"": { ""type"": ""string"" },
                ""destination"": { ""type"": ""string"" },
                ""new_name"": { ""type"": ""string"" },
                ""query"": { ""type"": ""string"" },
                ""content"": { ""type"": ""string"" },
                ""old_str"": { ""type"": ""string"" },
                ""new_str"": { ""type"": ""string"" },
                ""from_marker"": { ""type"": ""string"" },
                ""to_marker"": { ""type"": ""string"" },
                ""start_line"": { ""type"": ""integer"" },
                ""end_line"": { ""type"": ""integer"" },
                ""line"": { ""type"": ""integer"" },
                ""context"": { ""type"": ""integer"" },
                ""text"": { ""type"": ""string"" }
            },
            ""required"": [""action""]
        }";

        public static event Action? OnFileSystemChanged;

        private string _workspacePath;
        public string WorkspacePath
        {
            get => _workspacePath;
            set => _workspacePath = value;
        }

        public FileSystemTool(string workspacePath)
        {
            _workspacePath = workspacePath;
        }

        private bool IsScratchWorkspace => _workspacePath != null && _workspacePath.Contains("assistant-scratch", StringComparison.OrdinalIgnoreCase);

        private ToolResult? ValidateScopeForPath(string? requestedPath)
        {
            if (string.IsNullOrWhiteSpace(requestedPath)) return null;
            string path = requestedPath.Trim();
            // If no workspace (scratch mode), absolute paths outside scratch must be rejected
            if (IsScratchWorkspace && Path.IsPathRooted(path))
            {
                string fullReq = Path.GetFullPath(path);
                string scratchRoot = Path.GetFullPath(_workspacePath);
                if (!fullReq.StartsWith(scratchRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return ToolResult.Fail($"No workspace is open. The requested path '{requestedPath}' is outside the session scratch directory. I will not use a stale prior-session path. Please either ask the user where to create the file, or confirm to use scratch: {scratchRoot}");
                }
            }
            // Detect stale absolute bleed: if path looks like D:\Home\... but workspace is different and not under workspace
            if (!IsScratchWorkspace && Path.IsPathRooted(path) && !string.IsNullOrEmpty(_workspacePath))
            {
                string fullReq = Path.GetFullPath(path);
                string wsRoot = Path.GetFullPath(_workspacePath);
                if (!fullReq.StartsWith(wsRoot, StringComparison.OrdinalIgnoreCase))
                {
                    // Allow if it's under scratch? But for real workspace, absolute outside should be flagged
                    // Check if it's a temp path from previous session that is not under current workspace
                    // We don't auto-fail here, but we could warn. For now, allow but log.
                    System.Diagnostics.Debug.WriteLine($"[Assistant SCOPE] Absolute path outside current workspace: '{fullReq}' vs ws '{wsRoot}'");
                }
            }
            return null;
        }

        public async Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default)
        {
            if (!args.TryGetValue("action", out var actionObj)) return ToolResult.Fail("Error: Missing action.");
            string action = actionObj.ToString();

            // §1: Scope discipline - validate any path arg before execution
            string? scopePathToCheck = null;
            if (args.TryGetValue("path", out var p)) scopePathToCheck = p?.ToString();
            else if (args.TryGetValue("source", out var s)) scopePathToCheck = s?.ToString();
            var scopeFail = ValidateScopeForPath(scopePathToCheck);
            if (scopeFail != null) return scopeFail;
            if (args.TryGetValue("destination", out var d))
            {
                var destFail = ValidateScopeForPath(d?.ToString());
                if (destFail != null) return destFail;
            }

            try
            {
                switch (action)
                {
                    case "list":
                        string relPath = args.ContainsKey("path") ? args["path"].ToString() : "";
                        string fullPath = Path.Combine(_workspacePath, relPath);
                        if (!Directory.Exists(fullPath)) return ToolResult.Fail(
                            $"Error: Directory '{relPath}' not found.",
                            suggestion: $"Use action='list' with an empty path to list the workspace root, or check the path spelling.");
                        var entries = Directory.GetFileSystemEntries(fullPath)
                            .Select(p => Path.GetRelativePath(_workspacePath, p));
                        return ToolResult.Ok("Files in " + (relPath == "" ? "root" : relPath) + ":\n" + string.Join("\n", entries));

                    case "read":
                        if (!args.TryGetValue("path", out var pathObj)) return ToolResult.Fail("Error: Missing path.");
                        string filePath = Path.Combine(_workspacePath, pathObj.ToString());
                        // Bypass any stale cache: retry briefly if file was just created (read-after-write race)
                        for (int attempt = 0; attempt < 4; attempt++)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (File.Exists(filePath))
                            {
                                try { return ToolResult.Ok(await File.ReadAllTextAsync(filePath, ct)); }
                                catch (IOException) { await Task.Delay(20, ct); continue; }
                            }
                            if (attempt < 3) await Task.Delay(25, ct);
                        }
                        return ToolResult.Fail(
                            $"Error: File '{pathObj}' not found.",
                            suggestion: $"Use action='list' with the parent directory to discover what files exist.");

                    case "search":
                        if (!args.TryGetValue("query", out var queryObj)) return ToolResult.Fail("Error: Missing query.");
                        string query = queryObj.ToString();
                        var files = Directory.EnumerateFiles(_workspacePath, "*.*", SearchOption.AllDirectories)
                            .Where(f => Path.GetFileName(f).Contains(query, StringComparison.OrdinalIgnoreCase))
                            .Select(p => Path.GetRelativePath(_workspacePath, p))
                            .Take(20);
                        return ToolResult.Ok("Search results:\n" + string.Join("\n", files));

                    case "write":
                        if (!args.TryGetValue("path", out var writePathObj)) return ToolResult.Fail("Error: Missing path.");
                        if (!args.TryGetValue("content", out var contentObj)) return ToolResult.Fail("Error: Missing content.");
                        string writePath = Path.Combine(_workspacePath, writePathObj.ToString() ?? "");
                        string content = contentObj?.ToString() ?? "";
                        if (content.Length == 0 && File.Exists(writePath) && new FileInfo(writePath).Length > 0)
                            return ToolResult.Fail("ERROR: refusing to overwrite a non-empty file with empty content.",
                                suggestion: "To remove lines use action='delete_lines'; to replace text use action='edit'; to rewrite the file pass its full new content.");
                        Directory.CreateDirectory(Path.GetDirectoryName(writePath) ?? _workspacePath);
                        await File.WriteAllTextAsync(writePath, content, ct);
                        await EnsureFileDurableAsync(writePath, ct);
                        OnFileSystemChanged?.Invoke();
                        // Invalidate any directory cache synchronously
                        try { File.GetLastWriteTimeUtc(writePath); } catch { }
                        // Include absolute path for auditability (chip vs actual target)
                        string displayPath = Path.IsPathRooted(writePathObj.ToString() ?? "") ? writePath : $"{writePath} (relative '{writePathObj}' in workspace '{_workspacePath}')";
                        return ToolResult.Ok($"OK: wrote {content.Length} bytes to {displayPath}");

                    case "create_dir":
                        if (!args.TryGetValue("path", out var mkDirObj)) return ToolResult.Fail("Error: Missing path.");
                        string dirToCreate = Path.Combine(_workspacePath, mkDirObj.ToString() ?? "");
                        Directory.CreateDirectory(dirToCreate);
                        OnFileSystemChanged?.Invoke();
                        return ToolResult.Ok($"OK: created directory {mkDirObj}");

                    case "delete":
                        if (!args.TryGetValue("path", out var delObj)) return ToolResult.Fail("Error: Missing path.");
                        string delPath = Path.Combine(_workspacePath, delObj.ToString() ?? "");
                        if (File.Exists(delPath))
                        {
                            File.Delete(delPath);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: deleted file {delObj}");
                        }
                        if (Directory.Exists(delPath))
                        {
                            Directory.Delete(delPath, true);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: deleted directory {delObj}");
                        }
                        return ToolResult.Fail($"Error: path '{delObj}' not found.");

                    case "rename":
                        if (!args.TryGetValue("path", out var renObj) || !args.TryGetValue("new_name", out var newNameObj))
                            return ToolResult.Fail("Error: Missing path or new_name.");
                        string renSrc = Path.Combine(_workspacePath, renObj.ToString() ?? "");
                        string renDst = Path.Combine(Path.GetDirectoryName(renSrc) ?? _workspacePath, newNameObj.ToString() ?? "");
                        if (File.Exists(renSrc))
                        {
                            File.Move(renSrc, renDst, true);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: renamed file to {newNameObj}");
                        }
                        if (Directory.Exists(renSrc))
                        {
                            Directory.Move(renSrc, renDst);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: renamed directory to {newNameObj}");
                        }
                        return ToolResult.Fail($"Error: '{renObj}' not found.");

                    case "move":
                        if (!args.TryGetValue("source", out var mvSrcObj) || !args.TryGetValue("destination", out var mvDstObj))
                            return ToolResult.Fail("Error: Missing source or destination.");
                        string mvSrc = Path.Combine(_workspacePath, mvSrcObj.ToString() ?? "");
                        string mvDst = Path.Combine(_workspacePath, mvDstObj.ToString() ?? "");
                        if (File.Exists(mvSrc))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(mvDst) ?? _workspacePath);
                            File.Move(mvSrc, mvDst, true);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: moved file from {mvSrcObj} to {mvDstObj}");
                        }
                        if (Directory.Exists(mvSrc))
                        {
                            Directory.Move(mvSrc, mvDst);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: moved directory from {mvSrcObj} to {mvDstObj}");
                        }
                        return ToolResult.Fail($"Error: source '{mvSrcObj}' not found.");

                    case "copy":
                        if (!args.TryGetValue("source", out var cpSrcObj) || !args.TryGetValue("destination", out var cpDstObj))
                            return ToolResult.Fail("Error: Missing source or destination.");
                        string cpSrc = Path.Combine(_workspacePath, cpSrcObj.ToString() ?? "");
                        string cpDst = Path.Combine(_workspacePath, cpDstObj.ToString() ?? "");
                        if (File.Exists(cpSrc))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(cpDst) ?? _workspacePath);
                            File.Copy(cpSrc, cpDst, true);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: copied file from {cpSrcObj} to {cpDstObj}");
                        }
                        if (Directory.Exists(cpSrc))
                        {
                            CopyDirRecursive(cpSrc, cpDst);
                            OnFileSystemChanged?.Invoke();
                            return ToolResult.Ok($"OK: copied directory from {cpSrcObj} to {cpDstObj}");
                        }
                        return ToolResult.Fail($"Error: source '{cpSrcObj}' not found.");

                    case "edit":
                        // Ported from xalme_cli/tools.py::edit_file (unique find/replace)
                        if (!args.TryGetValue("path", out var editPathObj)) return ToolResult.Fail("Error: Missing path.");
                        if (!args.TryGetValue("old_str", out var oldStrObj)) return ToolResult.Fail("Error: Missing old_str.");
                        if (!args.TryGetValue("new_str", out var newStrObj)) return ToolResult.Fail("Error: Missing new_str.");
                        string editPath = Path.Combine(_workspacePath, editPathObj.ToString() ?? "");
                        if (!File.Exists(editPath)) return ToolResult.Fail(
                            $"ERROR: file not found: {editPathObj}",
                            suggestion: $"Use action='list' on the parent directory to verify the file path.");
                        string text = await File.ReadAllTextAsync(editPath, ct);
                        string oldStr = oldStrObj?.ToString() ?? "";
                        string newStr = newStrObj?.ToString() ?? "";
                        if (oldStr.Length == 0) return ToolResult.Fail("ERROR: old_str must not be empty.",
                            suggestion: "Use action='insert' to add lines, or pass the exact text to replace.");
                        int count = CountOccurrences(text, oldStr);
                        if (count == 0)
                        {
                            // the model writes LF; a Windows file has CRLF - retry with the file's own line endings
                            string fileEol = text.Contains("\r\n") ? "\r\n" : "\n";
                            string o2 = ToEol(oldStr, fileEol);
                            if (o2 != oldStr && CountOccurrences(text, o2) > 0) { oldStr = o2; newStr = ToEol(newStr, fileEol); count = CountOccurrences(text, oldStr); }
                        }
                        if (count == 0) return ToolResult.Fail(
                            "ERROR: old_str not found in file",
                            suggestion: "Use action='read' to view the current file content and find the exact text to replace.");
                        if (count > 1) return ToolResult.Fail(
                            $"ERROR: old_str is not unique ({count} occurrences). Provide more context.",
                            suggestion: "Expand old_str to include surrounding lines so it uniquely identifies the target block.");
                        await File.WriteAllTextAsync(editPath, text.Replace(oldStr, newStr), ct);
                        await EnsureFileDurableAsync(editPath, ct);
                        OnFileSystemChanged?.Invoke();
                        try { File.GetLastWriteTimeUtc(editPath); } catch { }
                        return ToolResult.Ok($"OK: edited {editPathObj}");

                    case "replace":
                        // XCU-style replace: supports simple replace-all and between-markers mode
                        if (!args.TryGetValue("path", out var repPathObj)) return ToolResult.Fail("Error: Missing path.");
                        string repPath = Path.Combine(_workspacePath, repPathObj.ToString() ?? "");
                        if (!File.Exists(repPath)) return ToolResult.Fail(
                            $"ERROR: file not found: {repPathObj}",
                            suggestion: $"Use action='list' on the parent directory to verify the file path.");
                        string repText = await File.ReadAllTextAsync(repPath, ct);
                        if (args.TryGetValue("from_marker", out var fromObj) && args.TryGetValue("to_marker", out var toObj))
                        {
                            string from = fromObj?.ToString() ?? "";
                            string to = toObj?.ToString() ?? "";
                            string withBlock = args.TryGetValue("content", out var wb) ? wb?.ToString() ?? "" : (args.TryGetValue("new_str", out var ns2) ? ns2?.ToString() ?? "" : "");
                            var lines = repText.Split('\n');
                            int start = Array.FindIndex(lines, l => l.Trim() == from);
                            int end = start >= 0 ? Array.FindIndex(lines, start + 1, l => l.Trim() == to) : -1;
                            if (start < 0) return ToolResult.Fail($"ERROR: start marker '{from}' not found");
                            if (end < 0) return ToolResult.Fail($"ERROR: end marker '{to}' not found after line {start + 1}");
                            var outLines = new System.Collections.Generic.List<string>();
                            for (int i = 0; i <= start; i++) outLines.Add(lines[i]);
                            if (!string.IsNullOrEmpty(withBlock)) foreach (var l in withBlock.Split('\n')) outLines.Add(l);
                            for (int i = end; i < lines.Length; i++) outLines.Add(lines[i]);
                            string newRep = string.Join("\n", outLines);
                            await File.WriteAllTextAsync(repPath, newRep, ct);
                            await EnsureFileDurableAsync(repPath, ct);
                            OnFileSystemChanged?.Invoke();
                            try { File.GetLastWriteTimeUtc(repPath); } catch { }
                            return ToolResult.Ok($"OK: replaced between '{from}' and '{to}' in {repPathObj}");
                        }
                        if (!args.TryGetValue("old_str", out var repOldObj)) return ToolResult.Fail("Error: Missing old_str.");
                        if (!args.TryGetValue("new_str", out var repNewObj)) return ToolResult.Fail("Error: Missing new_str.");
                        string repOld = repOldObj?.ToString() ?? "";
                        string repNew = repNewObj?.ToString() ?? "";
                        if (repOld.Length == 0) return ToolResult.Fail("ERROR: old_str must not be empty.");
                        int repCount = CountOccurrences(repText, repOld);
                        if (repCount == 0)
                        {
                            string fileEol2 = repText.Contains("\r\n") ? "\r\n" : "\n";
                            string ro2 = ToEol(repOld, fileEol2);
                            if (ro2 != repOld && CountOccurrences(repText, ro2) > 0) { repOld = ro2; repNew = ToEol(repNew, fileEol2); repCount = CountOccurrences(repText, repOld); }
                        }
                        if (repCount == 0) return ToolResult.Fail($"ERROR: '{repOld}' not found");
                        await File.WriteAllTextAsync(repPath, repText.Replace(repOld, repNew), ct);
                        await EnsureFileDurableAsync(repPath, ct);
                        OnFileSystemChanged?.Invoke();
                        try { File.GetLastWriteTimeUtc(repPath); } catch { }
                        return ToolResult.Ok($"OK: replaced {repCount} occurrence(s) in {repPathObj}");

                    case "read_lines":
                    case "insert":
                    case "delete_lines":
                    case "replace_lines":
                        return await LineActionAsync(action, args, ct);

                    case "render_xtf":
                        if (!args.TryGetValue("path", out var xtfPathObj)) return ToolResult.Fail("Error: Missing path.");
                        string xtfPath = Path.Combine(_workspacePath, xtfPathObj.ToString() ?? "");
                        if (!File.Exists(xtfPath)) return ToolResult.Fail($"ERROR: file not found: {xtfPathObj}");
                        try
                        {
                            // Native C# renderer (mirrors engine/xalme_xe/xtf.py)
                            return ToolResult.Ok(HIDE.AI.Xalme.XtfDocument.RenderFile(xtfPath));
                        }
                        catch (Exception ex)
                        {
                            return ToolResult.Fail($"ERROR rendering .xtf: {ex.Message}");
                        }

                    default:
                        return ToolResult.Fail("Error: Unknown action.");
                }
            }
            catch (Exception ex)
            {
                return ToolResult.Fail($"Error: {ex.Message}");
            }
        }

        private static async Task EnsureFileDurableAsync(string path, CancellationToken ct = default)
        {
            // Ensure the file is flushed and visible on disk before returning success
            for (int i = 0; i < 10; i++)
            {
                if (ct.IsCancellationRequested) return;
                if (File.Exists(path))
                {
                    try
                    {
                        // Try to open for read to ensure handle closed and data flushed
                        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            fs.Flush(true);
                            if (fs.Length >= 0) return;
                        }
                    }
                    catch { }
                }
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
        }

        private static string ToEol(string s, string eol)
        {
            string lf = s.Replace("\r\n", "\n");
            return eol == "\n" ? lf : lf.Replace("\n", eol);
        }

        private static int ArgInt(Dictionary<string, object> a, string key, int fallback) =>
            a.TryGetValue(key, out var v) && int.TryParse(v?.ToString(), out var n) ? n : fallback;

        /// <summary>Splits a file into lines, remembering its line ending and whether it ends with one, so a line edit leaves the rest of the file untouched.</summary>
        private static (List<string> Lines, string Eol, bool Trailing) SplitLines(string text)
        {
            string eol = text.Contains("\r\n") ? "\r\n" : "\n";
            bool trailing = text.EndsWith("\n");
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            if (trailing && lines.Count > 0) lines.RemoveAt(lines.Count - 1);
            if (text.Length == 0) lines.Clear();
            return (lines, eol, trailing);
        }

        private static string JoinLines(List<string> lines, string eol, bool trailing) =>
            string.Join(eol, lines) + (trailing && lines.Count > 0 ? eol : "");

        /// <summary>Line-number based tools: read a range (or a window around a line), insert after a line, delete a range, replace a range.</summary>
        private async Task<ToolResult> LineActionAsync(string action, Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj)) return ToolResult.Fail("Error: Missing path.");
            string path = Path.Combine(_workspacePath, pathObj?.ToString() ?? "");
            if (!File.Exists(path)) return ToolResult.Fail($"ERROR: file not found: {pathObj}",
                suggestion: "Use action='list' on the parent directory to verify the file path.");

            var (lines, eol, trailing) = SplitLines(await File.ReadAllTextAsync(path, ct));
            int total = lines.Count;

            if (action == "read_lines")
            {
                int start, end;
                if (args.ContainsKey("line"))
                {
                    int line = ArgInt(args, "line", 1), ctx = Math.Max(0, ArgInt(args, "context", 5));
                    start = line - ctx; end = line + ctx;
                }
                else { start = ArgInt(args, "start_line", 1); end = ArgInt(args, "end_line", start + 199); }
                start = Math.Max(1, start); end = Math.Min(total, end);
                if (total == 0) return ToolResult.Ok($"{pathObj} is empty (0 lines).");
                if (start > total) return ToolResult.Fail($"ERROR: line {start} is past the end; {pathObj} has {total} lines.");
                var sbl = new System.Text.StringBuilder($"{pathObj} ({total} lines) - lines {start}-{end}:\n");
                for (int i = start; i <= end; i++) sbl.Append(i.ToString().PadLeft(5)).Append(" | ").Append(lines[i - 1]).Append('\n');
                return ToolResult.Ok(sbl.ToString().TrimEnd('\n'));
            }

            string text = args.TryGetValue("text", out var tObj) ? tObj?.ToString() ?? "" : (args.TryGetValue("content", out var cObj) ? cObj?.ToString() ?? "" : "");
            var newLines = text.Length == 0 ? new List<string>() : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();

            string done;
            if (action == "insert")
            {
                int after = ArgInt(args, "line", -1);
                if (after < 0 || after > total) return ToolResult.Fail($"ERROR: 'line' must be 0..{total} (insert after that line; 0 = at the top); {pathObj} has {total} lines.");
                if (newLines.Count == 0) return ToolResult.Fail("ERROR: 'text' is empty; nothing to insert.");
                lines.InsertRange(after, newLines);
                done = $"OK: inserted {newLines.Count} line(s) after line {after} of {pathObj}; it now has {lines.Count} lines.";
            }
            else
            {
                int start = ArgInt(args, "start_line", -1), end = ArgInt(args, "end_line", start);
                if (start < 1 || start > total) return ToolResult.Fail($"ERROR: 'start_line' must be 1..{total}; {pathObj} has {total} lines.");
                if (end < start || end > total) return ToolResult.Fail($"ERROR: 'end_line' must be {start}..{total}.");
                lines.RemoveRange(start - 1, end - start + 1);
                if (action == "delete_lines") done = $"OK: deleted lines {start}-{end} of {pathObj}; it now has {lines.Count} lines.";
                else
                {
                    lines.InsertRange(start - 1, newLines);
                    done = $"OK: replaced lines {start}-{end} of {pathObj} with {newLines.Count} line(s); it now has {lines.Count} lines.";
                }
            }

            await File.WriteAllTextAsync(path, JoinLines(lines, eol, trailing || total == 0), ct);
            await EnsureFileDurableAsync(path, ct);
            OnFileSystemChanged?.Invoke();
            return ToolResult.Ok(done);
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(needle)) return 0;
            int count = 0, idx = 0;
            while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) != -1)
            {
                count++;
                idx += needle.Length;
            }
            return count;
        }

        private static void CopyDirRecursive(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), true);
            }
            foreach (var subDir in Directory.GetDirectories(sourceDir))
            {
                CopyDirRecursive(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
            }
        }
    }
}
