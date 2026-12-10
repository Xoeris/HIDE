using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HIDE.Editor;
using HIDE.Lsp;
using HIDE.Models;
using HIDE.Services;
using HIDE.Views.Viewers;

namespace HIDE.Views;

/// <summary>
/// Menu entries that had no behaviour yet: Terminal tasks (tasks.json), Medialux (picture and video), XoArx (archives), and a few View/Navigate items.
/// Each menu is bound by the header text of its own items, scoped to that menu so identical wording elsewhere is not affected.
/// </summary>
public partial class IDEWindow
{
    private void InitMenuGaps()
    {
        BindMenu(TitleBarPart.MenuTerminalItem, new()
        {
            ["Run Task..."] = () => _ = RunTaskPickerAsync(buildOnly: false),
            ["Run Build Task..."] = () => _ = RunBuildTaskAsync(),
            ["Run Active File"] = () => _ = RunActiveFileAsync(),
            ["Run Selected Text"] = RunSelectedText,
            ["Show Running Tasks..."] = () => _ = ShowRunningTasksAsync(),
            ["Restart Running Task..."] = () => _ = RestartTaskAsync(),
            ["Terminate Task..."] = () => _ = TerminateTaskAsync(),
            ["Configure Tasks..."] = ConfigureTasks,
            ["Configure Default Build Task..."] = () => _ = ConfigureDefaultBuildAsync(),
        });
        BindMenu(TitleBarPart.MenuMedialuxItem, new()
        {
            ["Open Image..."] = () => _ = OpenMediaAsync("Open Image", "Pictures", new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp", "*.ico", "*.tif", "*.tiff" }),
            ["Open Video..."] = () => _ = OpenMediaAsync("Open Video", "Videos", new[] { "*.mp4", "*.mkv", "*.avi", "*.mov", "*.wmv", "*.webm", "*.m4v", "*.flv", "*.mpg", "*.mpeg" }),
            ["Zoom In"] = () => Image()?.ZoomIn(),
            ["Zoom Out"] = () => Image()?.ZoomOut(),
            ["Fit to Window"] = () => Image()?.FitToWindow(),
            ["Actual Size"] = () => Image()?.ActualSize(),
            ["Rotate Left"] = () => Image()?.RotateLeft(),
            ["Rotate Right"] = () => Image()?.RotateRight(),
            ["Flip Horizontal"] = () => Image()?.FlipHorizontal(),
            ["Flip Vertical"] = () => Image()?.FlipVertical(),
            ["Crop..."] = () => Image()?.StartCrop(),
            ["Trim..."] = TrimVideo,
            ["Extract Frame..."] = () => _ = ExtractFrameAsync(),
            ["Export As..."] = () => _ = ExportImageAsync(),
        });
        BindMenu(TitleBarPart.MenuArchiverItem, new()
        {
            ["Archive Viewer"] = () => _ = OpenMediaAsync("Open Archive", "Archives", new[] { "*.zip", "*.jar", "*.apk", "*.iso" }),
            ["Open Archive..."] = () => _ = OpenMediaAsync("Open Archive", "Archives", new[] { "*.zip", "*.jar", "*.apk", "*.iso" }),
            ["Extract All"] = () => Archive()?.ExtractAllNow(),
            ["Extract Selected"] = () => Archive()?.ExtractSelectedNow(),
            ["View Selected"] = () => Archive()?.ViewSelectedNow(),
            ["Refresh"] = () => Archive()?.RefreshNow(),
        });

        // View / Navigate / Aurevia
        BindMenu(TitleBarPart, new()
        {
            ["Reformat File..."] = LspFormatDocument,
            ["Open View..."] = () => _ = OpenViewAsync(),
            ["Show Siblings"] = () => _ = ShowSiblingsAsync(),
            ["Quick Type Definition"] = LspGoToTypeDefinition,
            ["Browser Settings..."] = () => OpenSettings("Browser"),
        });
    }

    /// <summary>Binds items of <paramref name="scope"/> (and its submenus) by header text. An entry with no matching item is ignored.</summary>
    private void BindMenu(Control scope, Dictionary<string, Action> actions)
    {
        var bound = new HashSet<string>();
        foreach (var mi in scope.GetLogicalDescendants().OfType<MenuItem>())
        {
            string? h = MenuHeaderText(mi);
            if (h == null || !bound.Add(h) || !actions.TryGetValue(h, out var run)) continue;
            mi.Click += (_, _) => { try { run(); } catch (Exception ex) { StatusText.Text = h.TrimEnd('.') + ": " + ex.Message; } };
        }
    }

    private ImageViewerView? Image() =>
        _activeDoc != null && _viewers.TryGetValue(_activeDoc, out var v) && v is ImageViewerView i ? i : Notice<ImageViewerView>("Open a picture first (Medialux → Open Image…).");

    private ArchiveViewerView? Archive() =>
        _activeDoc != null && _viewers.TryGetValue(_activeDoc, out var v) && v is ArchiveViewerView a ? a : Notice<ArchiveViewerView>("Open an archive first (XoArx → Open Archive…).");

    private T? Notice<T>(string text) where T : class { StatusText.Text = text; return null; }

    private async Task OpenMediaAsync(string title, string kind, string[] patterns)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType(kind) { Patterns = patterns }, FilePickerFileTypes.All },
        });
        foreach (var f in files) if (f.TryGetLocalPath() is { } p) OpenDocument(p, preview: false);
    }

    private async Task ExportImageAsync()
    {
        if (Image() is { } img) await img.ExportAsAsync();
        else if (_activeDoc != null && _viewers.TryGetValue(_activeDoc, out var v) && v is VideoViewerView vid)
        {
            StatusText.Text = "Exporting video...";
            await vid.ExportAsAsync(this);
            StatusText.Text = vid.LastExportMessage ?? "Export finished.";
        }
        else StatusText.Text = "Export As applies to an image or video tab.";
    }

    private void TrimVideo()
    {
        if (_activeDoc == null || !_viewers.TryGetValue(_activeDoc, out var v) || v is not VideoViewerView) { StatusText.Text = "Trim applies to a video tab."; return; }
        // said up front, not after the user has marked points and pressed Export
        if (!HIDE.Services.VideoExportService.IsAvailable) { StatusText.Text = HIDE.Services.VideoExportService.UnavailableMessage; return; }
        StatusText.Text = "Trim: play to the start and press [ In, then to the end and press Out ], then Medialux → Export As... to write the trimmed file.";
    }

    private async Task ExtractFrameAsync()
    {
        if (_activeDoc == null || !_viewers.TryGetValue(_activeDoc, out var v) || v is not VideoViewerView vid) { StatusText.Text = "Open a video first (Medialux → Open Video…)."; return; }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Frame", SuggestedFileName = Path.GetFileNameWithoutExtension(_activeDoc.FilePath) + "-frame.png", DefaultExtension = "png",
            FileTypeChoices = new[] { new FilePickerFileType("PNG picture") { Patterns = new[] { "*.png" } } },
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        StatusText.Text = vid.TakeSnapshot(path) ? "Saved frame to " + path : "Could not capture a frame; play the video first.";
    }

    // ---- View / Navigate ------------------------------------------------------------------------------------

    private async Task OpenViewAsync()
    {
        var views = _commands.Where(c => c.Category == "View" && c.Title.StartsWith("Show ", StringComparison.Ordinal)).ToList();
        var pick = await ChooseAsync("Open View", views.Select(c => c.Title.Substring(5)).ToList());
        if (pick != null) views.FirstOrDefault(c => c.Title == "Show " + pick)?.Run();
    }

    private async Task ShowSiblingsAsync()
    {
        if (_activeDoc == null || string.IsNullOrEmpty(_activeDoc.FilePath)) { StatusText.Text = "Open a file first."; return; }
        var dir = Path.GetDirectoryName(_activeDoc.FilePath);
        if (dir == null || !Directory.Exists(dir)) return;
        var files = Directory.GetFiles(dir).Select(Path.GetFileName).Where(n => n != null).Cast<string>().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var pick = await ChooseAsync("Siblings of " + Path.GetFileName(_activeDoc.FilePath), files);
        if (pick != null) OpenDocument(Path.Combine(dir, pick), preview: false);
    }

    private void LspGoToTypeDefinition()
    {
        var c = CurrentLspContext();
        if (c == null) { StatusText.Text = "No language server for this file."; return; }
        var (uri, lang, pos) = c.Value;
        _ = RunLspAsync("Quick Type Definition", async m =>
        {
            var locs = await m.RequestTypeDefinitionAsync(lang, uri, pos);
            Dispatcher.UIThread.Post(() =>
            {
                if (locs.Count == 0) { StatusText.Text = "No type definition found."; return; }
                var l = locs[0];
                GoTo(FromFileUri(l.Uri), l.Range.Start.Line, l.Range.Start.Character);
            });
        });
    }

    // ---- Terminal: tasks -------------------------------------------------------------------------------------

    private sealed record TaskDef(string Label, string CommandLine, string? Cwd, bool IsBuild);

    private readonly Dictionary<string, TerminalSession> _runningTasks = new();

    private string? TasksFile()
    {
        if (_workspacePath == null) return null;
        foreach (var rel in new[] { Path.Combine(".hide", "tasks.json"), Path.Combine(".vscode", "tasks.json") })
        {
            var p = Path.Combine(_workspacePath, rel);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private List<TaskDef> LoadTasks()
    {
        var list = new List<TaskDef>();
        var file = TasksFile();
        if (file == null) return list;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return list;
            string Sub(string s) => s.Replace("${workspaceFolder}", _workspacePath).Replace("${file}", _activeDoc?.FilePath ?? "")
                                     .Replace("${fileBasename}", Path.GetFileName(_activeDoc?.FilePath ?? ""));
            foreach (var t in tasks.EnumerateArray())
            {
                string label = t.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                string cmd = t.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
                if (label.Length == 0 || cmd.Length == 0) continue;
                var line = new StringBuilder(Sub(cmd));
                if (t.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array)
                    foreach (var x in a.EnumerateArray()) { var s = Sub(x.ToString()); line.Append(' ').Append(s.Contains(' ') && !s.StartsWith('"') ? "\"" + s + "\"" : s); }
                string? cwd = t.TryGetProperty("options", out var o) && o.TryGetProperty("cwd", out var w) ? Sub(w.GetString() ?? "") : null;
                bool build = t.TryGetProperty("group", out var g) && (g.ValueKind == JsonValueKind.String ? g.GetString() == "build" : g.ValueKind == JsonValueKind.Object && g.TryGetProperty("kind", out var k) && k.GetString() == "build");
                list.Add(new TaskDef(label, line.ToString(), cwd, build));
            }
        }
        catch (Exception ex) { StatusText.Text = "tasks.json: " + ex.Message; }
        return list;
    }

    /// <summary>Runs one command line as its own process, streaming into a terminal tab titled after it, and tracks it while it runs.</summary>
    private void StartTask(string label, string commandLine, string? cwd)
    {
        if (_runningTasks.TryGetValue(label, out var old)) { KillProcess(old); _runningTasks.Remove(label); }
        var session = new TerminalSession { Id = TerminalSessions.Count == 0 ? 1 : TerminalSessions.Max(s => s.Id) + 1, Title = "Task: " + label, ShellBadge = "task", ShellType = "task" };
        try
        {
            bool win = OperatingSystem.IsWindows();
            var psi = new ProcessStartInfo(win ? "cmd.exe" : "/bin/sh")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = cwd != null && Directory.Exists(cwd) ? cwd : (_workspacePath ?? Environment.CurrentDirectory),
            };
            // cmd gets the line whole (wrapped in one pair of quotes for /s); ArgumentList would escape the quotes inside it and break paths
            if (win) psi.Arguments = "/d /s /c \"" + commandLine + "\"";
            else { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(commandLine); }
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => { if (e.Data != null) AppendTerminal(session, e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendTerminal(session, e.Data); };
            p.Exited += (_, _) =>
            {
                AppendTerminal(session, $"[task '{label}' finished with code {SafeExit(p)}]");
                Dispatcher.UIThread.Post(() => { if (_runningTasks.TryGetValue(label, out var s) && ReferenceEquals(s, session)) _runningTasks.Remove(label); });
            };
            session.Output = "> " + commandLine + "\n";
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            session.Process = p;
            _runningTasks[label] = session;
        }
        catch (Exception ex) { session.Output += $"Failed to start task: {ex.Message}\n"; }
        TerminalSessions.Add(session);
        EnsurePanelVisible();
        ShowBottomTab(BottomPanelPart.TerminalMainGrid);
        ActivateTerminal(session);
    }

    private bool NeedWorkspace() { if (_workspacePath != null) return false; StatusText.Text = "Open a folder first; tasks live in the workspace."; return true; }

    private async Task RunTaskPickerAsync(bool buildOnly)
    {
        if (NeedWorkspace()) return;
        var tasks = LoadTasks().Where(t => !buildOnly || t.IsBuild).ToList();
        if (tasks.Count == 0) { StatusText.Text = TasksFile() == null ? "No tasks yet. Use Configure Tasks… to create tasks.json." : "No matching tasks in tasks.json."; return; }
        var pick = await ChooseAsync(buildOnly ? "Run Build Task" : "Run Task", tasks.Select(t => t.Label).ToList());
        var task = tasks.FirstOrDefault(t => t.Label == pick);
        if (task != null) StartTask(task.Label, task.CommandLine, task.Cwd);
    }

    private async Task RunBuildTaskAsync()
    {
        if (NeedWorkspace()) return;
        var def = SettingsService.GetString("tasks.defaultBuild", "");
        var task = LoadTasks().FirstOrDefault(t => t.Label == def);
        if (task != null) StartTask(task.Label, task.CommandLine, task.Cwd);
        else await RunTaskPickerAsync(buildOnly: true);
    }

    private async Task ConfigureDefaultBuildAsync()
    {
        if (NeedWorkspace()) return;
        var tasks = LoadTasks();
        if (tasks.Count == 0) { StatusText.Text = "No tasks to choose from. Use Configure Tasks… first."; return; }
        var pick = await ChooseAsync("Default Build Task", tasks.Select(t => t.Label).ToList());
        if (pick != null) { SettingsService.Set("tasks.defaultBuild", pick); StatusText.Text = "Default build task: " + pick; }
    }

    private void ConfigureTasks()
    {
        if (NeedWorkspace()) return;
        var file = TasksFile();
        if (file == null)
        {
            var dir = Path.Combine(_workspacePath!, ".hide");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, "tasks.json");
            File.WriteAllText(file, "{\n  // Run with Terminal → Run Task…. ${workspaceFolder} and ${file} are available.\n  \"version\": \"1.0.0\",\n  \"tasks\": [\n    {\n      \"label\": \"build\",\n      \"command\": \"dotnet\",\n      \"args\": [\"build\"],\n      \"group\": \"build\"\n    }\n  ]\n}\n");
        }
        OpenDocument(file, preview: false);
    }

    private async Task<TerminalSession?> PickRunningAsync(string title)
    {
        if (_runningTasks.Count == 0) { StatusText.Text = "No tasks are running."; return null; }
        var pick = await ChooseAsync(title, _runningTasks.Keys.OrderBy(k => k).ToList());
        return pick != null && _runningTasks.TryGetValue(pick, out var s) ? s : null;
    }

    private async Task ShowRunningTasksAsync()
    {
        var s = await PickRunningAsync("Running Tasks");
        if (s != null) { EnsurePanelVisible(); ShowBottomTab(BottomPanelPart.TerminalMainGrid); ActivateTerminal(s); }
    }

    private async Task TerminateTaskAsync()
    {
        var s = await PickRunningAsync("Terminate Task");
        if (s == null) return;
        var label = _runningTasks.First(kv => ReferenceEquals(kv.Value, s)).Key;
        KillProcess(s);
        _runningTasks.Remove(label);
        AppendTerminal(s, $"[task '{label}' terminated]");
    }

    private async Task RestartTaskAsync()
    {
        var s = await PickRunningAsync("Restart Task");
        if (s == null) return;
        var label = _runningTasks.First(kv => ReferenceEquals(kv.Value, s)).Key;
        var def = LoadTasks().FirstOrDefault(t => t.Label == label);
        if (def == null) { StatusText.Text = "That task is no longer in tasks.json."; return; }
        StartTask(def.Label, def.CommandLine, def.Cwd);
    }

    private async Task RunActiveFileAsync()
    {
        var doc = _activeDoc;
        if (doc == null || string.IsNullOrEmpty(doc.FilePath)) { StatusText.Text = "Open a file to run."; return; }
        if (doc.IsDirty) await SaveDocumentAsync(doc);
        string f = doc.FilePath, q = "\"" + f + "\"";
        string? cmd = Path.GetExtension(f).ToLowerInvariant() switch
        {
            ".py" => $"python {q}", ".js" or ".mjs" => $"node {q}", ".ts" => $"npx ts-node {q}", ".ps1" => $"powershell -NoProfile -ExecutionPolicy Bypass -File {q}",
            ".bat" or ".cmd" => q, ".sh" => $"bash {q}", ".rb" => $"ruby {q}", ".go" => $"go run {q}", ".php" => $"php {q}", ".lua" => $"lua {q}",
            ".java" => $"java {q}", ".exe" => q, ".csproj" or ".sln" => $"dotnet run --project {q}", _ => null,
        };
        if (cmd == null) { StatusText.Text = "Don't know how to run " + Path.GetExtension(f) + " files."; return; }
        StartTask("Run " + Path.GetFileName(f), cmd, Path.GetDirectoryName(f));
    }

    private void RunSelectedText()
    {
        var ed = Ed;
        if (ed == null) { StatusText.Text = "Open a file first."; return; }
        var text = ed.Text ?? "";
        int a = Math.Min(ed.Selection.Start, ed.Selection.End), b = Math.Max(ed.Selection.Start, ed.Selection.End);
        string sel = b > a ? text.Substring(a, b - a) : text.Substring(LineStart(text, a), LineEnd(text, a) - LineStart(text, a));   // no selection: the current line
        sel = sel.Trim();
        if (sel.Length == 0) { StatusText.Text = "Nothing to run."; return; }
        var t = _activeTerminal is { View: not null } or { Input: not null } ? _activeTerminal : NewTerminal(_selectedTerminal);
        EnsurePanelVisible();
        ShowBottomTab(BottomPanelPart.TerminalMainGrid);
        ActivateTerminal(t);
        if (t.View is Voltrix.Terminal.TerminalView view)
        {
            view.Send(sel.Replace("\r", "").Replace('\n', '\r') + "\r");
            return;
        }
        foreach (var line in sel.Replace("\r", "").Split('\n'))
        {
            AppendTerminal(t, "> " + line);
            try { t.Input?.WriteLine(line); } catch (Exception ex) { AppendTerminal(t, "[write failed: " + ex.Message + "]"); }
        }
    }
}
