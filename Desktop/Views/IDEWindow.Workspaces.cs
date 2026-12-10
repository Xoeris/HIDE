using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Multi-root workspaces (ported from IDEWindow.Menu.File): a workspace is one or more folders, optionally stored in a
/// <c>.code-workspace</c> file (JSON with a "folders" list, the same format VS Code uses). Add Folder to Workspace, Open Workspace from File,
/// Save Workspace As, Save Workspace As Copy and Duplicate Workspace work on that list. The first folder is the primary one: git, the language
/// servers, indexing and the agent's tools follow it; the explorer and Find in Files cover every folder.
/// </summary>
public partial class IDEWindow
{
    private const string WorkspaceExt = ".code-workspace";

    private List<string> _workspaceFolders = new();
    private string? _workspaceFile;

    private static readonly JsonDocumentOptions LenientJson = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private string WorkspaceDisplayName =>
        _workspaceFile != null ? Path.GetFileNameWithoutExtension(_workspaceFile)
        : _workspaceFolders.Count == 1 ? Path.GetFileName(_workspaceFolders[0].TrimEnd('\\', '/'))
        : _workspaceFolders.Count > 1 ? "Workspace" : "";

    private void InitWorkspaces()
    {
        var actions = new (string Header, Action Run)[]
        {
            ("Add Folder to Workspace...", () => _ = AddFolderToWorkspaceAsync()),
            ("Open Workspace from File...", () => _ = OpenWorkspaceFromFileAsync()),
            ("Save Workspace As...", () => _ = SaveWorkspaceAsAsync(switchTo: true)),
            ("Save Workspace As Copy...", () => _ = SaveWorkspaceAsAsync(switchTo: false)),
            ("Duplicate Workspace", () => _ = SaveWorkspaceAsAsync(switchTo: false, duplicate: true)),
        };
        foreach (var a in actions) if (!_commands.Any(c => c.Title == a.Header)) _commands.Add(new Cmd(a.Header, "File", a.Run));
        _commands.Add(new Cmd("Remove Folder from Workspace...", "File", () => _ = RemoveFolderFromWorkspaceAsync()));

        foreach (var mi in TitleBarPart.GetLogicalDescendants().OfType<MenuItem>())
        {
            var a = actions.FirstOrDefault(x => x.Header == MenuHeaderText(mi));
            if (a.Run != null && mi.Items.Count == 0) mi.Click += (_, _) => a.Run();
        }
    }

    // ---- the explorer for several roots -----------------------------------------------------------------

    /// <summary>With more than one folder the explorer's root is a synthetic node whose children are the folders themselves.</summary>
    private void LoadWorkspaceRoots(FileTreeNode root)
    {
        root.Children.Clear();
        root.IsLoaded = true;
        foreach (var f in _workspaceFolders.Where(Directory.Exists))
        {
            var node = new FileTreeNode { Name = Path.GetFileName(f.TrimEnd('\\', '/')), FullPath = f, IsFolder = true, Parent = root, ChildrenLoader = LoadNodeChildren };
            node.Children.Add(new FileTreeNode { Name = "", Parent = node });   // shows the expander arrow before the folder is read
            root.Children.Add(node);
        }
    }

    /// <summary>Rebuilds the explorer after the folder list changed (a folder was added or removed).</summary>
    private void RebuildWorkspaceTree()
    {
        if (_workspaceFolders.Count == 0) return;
        _workspacePath = _workspaceFolders[0];
        _workspaceRoot = new FileTreeNode
        {
            Name = WorkspaceDisplayName, FullPath = _workspaceFolders.Count == 1 ? _workspaceFolders[0] : "", IsFolder = true, ChildrenLoader = LoadNodeChildren,
        };
        LoadNodeChildren(_workspaceRoot);
        _explorerRoots.Clear();
        foreach (var c in _workspaceRoot.Children) _explorerRoots.Add(c);
        if (_workspaceFolders.Count > 1) foreach (var c in _explorerRoots) if (_explorerRoots.Count == 1 || c == _explorerRoots[0]) c.IsExpanded = true;

        var left = LeftSidebarPart;
        left.WorkspaceSectionTitle.Text = WorkspaceDisplayName.ToUpperInvariant();
        left.ExplorerEmptyPanel.IsVisible = false;
        left.WorkspaceTreeHost.IsVisible = true;
        Title = $"{WorkspaceDisplayName} - HIDE";
        _fileCache = null;
    }

    // ---- workspace files --------------------------------------------------------------------------------------

    private static string RelOrAbs(string fromDir, string folder)
    {
        try
        {
            if (Path.GetPathRoot(fromDir)?.Equals(Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase) == true)
                return Path.GetRelativePath(fromDir, folder).Replace('\\', '/');
        }
        catch { }
        return folder.Replace('\\', '/');
    }

    private void WriteWorkspaceFile(string path, IEnumerable<string> folders)
    {
        string dir = Path.GetDirectoryName(path)!;
        // Anything else in an existing file (settings, extensions...) is kept; only the folder list is rewritten.
        var settings = "{}"; var extras = new Dictionary<string, JsonElement>();
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path), LenientJson);
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Name != "folders") extras[p.Name] = p.Value.Clone();
            }
        }
        catch { extras.Clear(); }
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteStartArray("folders");
            foreach (var f in folders) { w.WriteStartObject(); w.WriteString("path", RelOrAbs(dir, f)); w.WriteEndObject(); }
            w.WriteEndArray();
            foreach (var kv in extras) { w.WritePropertyName(kv.Key); kv.Value.WriteTo(w); }
            if (!extras.ContainsKey("settings")) { w.WritePropertyName("settings"); w.WriteStartObject(); w.WriteEndObject(); }
            w.WriteEndObject();
        }
        _ = settings;
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static List<string> ReadWorkspaceFolders(string file)
    {
        string dir = Path.GetDirectoryName(file)!;
        string text = File.ReadAllText(file);
        var raw = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(text, LenientJson);
            if (doc.RootElement.TryGetProperty("folders", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray())
                {
                    string? p = e.ValueKind == JsonValueKind.String ? e.GetString() : e.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(p)) raw.Add(p!);
                }
        }
        catch (JsonException)
        {
            // A damaged or half-written file (e.g. cut off inside "settings") still names its folders before the damage: recover them.
            int end = text.IndexOf(']');
            string head = end >= 0 ? text.Substring(0, end) : text;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(head, @"""path""\s*:\s*""((?:[^""\\]|\\.)*)"""))
                raw.Add(System.Text.RegularExpressions.Regex.Unescape(m.Groups[1].Value));
        }
        return raw.Select(p => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(dir, p))).ToList();
    }

    // ---- menu actions -----------------------------------------------------------------------------------------

    private async Task AddFolderToWorkspaceAsync()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add Folder to Workspace", AllowMultiple = true });
        var paths = picked.Select(p => p.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToList();
        if (paths.Count == 0) return;

        if (_workspacePath == null) { await OpenWorkspaceFoldersAsync(paths, null); return; }
        int added = 0;
        foreach (var p in paths)
            if (!_workspaceFolders.Any(f => string.Equals(f.TrimEnd('\\', '/'), p.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))) { _workspaceFolders.Add(p); added++; }
        if (added == 0) { StatusText.Text = "That folder is already in the workspace."; return; }
        RebuildWorkspaceTree();
        PersistWorkspaceFile();
        StatusText.Text = $"Added {added} folder{(added == 1 ? "" : "s")} to the workspace.";
    }

    private async Task RemoveFolderFromWorkspaceAsync()
    {
        if (_workspaceFolders.Count < 2) { StatusText.Text = "The workspace has only one folder."; return; }
        string? pick = await ChooseAsync("Remove Folder from Workspace", _workspaceFolders);
        if (pick == null) return;
        _workspaceFolders.Remove(pick);
        RebuildWorkspaceTree();
        PersistWorkspaceFile();
        StatusText.Text = "Folder removed from the workspace (nothing was deleted).";
    }

    /// <summary>When the workspace came from (or was saved to) a file, folder changes are written back to it.</summary>
    private void PersistWorkspaceFile()
    {
        if (_workspaceFile == null) return;
        try { WriteWorkspaceFile(_workspaceFile, _workspaceFolders); }
        catch (Exception ex) { StatusText.Text = "Could not update the workspace file: " + ex.Message; }
    }

    private async Task OpenWorkspaceFromFileAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Workspace from File", AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Workspace") { Patterns = new[] { "*" + WorkspaceExt } }, FilePickerFileTypes.All },
            });
            if (files.Count == 0) return;
            string? path = files[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) { StatusText.Text = "Could not resolve the selected file's path."; return; }
            StatusText.Text = "Opening workspace " + Path.GetFileName(path) + "…";
            await OpenWorkspacePathAsync(path);
        }
        catch (Exception ex) { StatusText.Text = "Open Workspace from File failed: " + ex.Message; }
    }

    /// <summary>Opens a .code-workspace file, or the folder a file sits in.</summary>
    private async Task OpenWorkspacePathAsync(string path)
    {
        if (Directory.Exists(path)) { await OpenFolderAsync(path); return; }
        if (!File.Exists(path)) { StatusText.Text = "That workspace no longer exists."; return; }
        if (!path.EndsWith(WorkspaceExt, StringComparison.OrdinalIgnoreCase)) { await OpenFolderAsync(Path.GetDirectoryName(path)!); return; }
        try
        {
            var folders = ReadWorkspaceFolders(path);
            var missing = folders.Where(f => !Directory.Exists(f)).ToList();
            folders = folders.Where(Directory.Exists).ToList();
            if (folders.Count == 0) { StatusText.Text = "That workspace has no folders that exist."; return; }
            await OpenWorkspaceFoldersAsync(folders, path);
            if (missing.Count > 0) StatusText.Text = $"Opened the workspace; {missing.Count} folder{(missing.Count == 1 ? " was" : "s were")} missing and skipped.";
        }
        catch (Exception ex) { StatusText.Text = "Could not read the workspace: " + ex.Message; }
    }

    private async Task SaveWorkspaceAsAsync(bool switchTo, bool duplicate = false)
    {
        if (_workspaceFolders.Count == 0) { StatusText.Text = "Open a folder first."; return; }
        string dir = _workspaceFile != null ? Path.GetDirectoryName(_workspaceFile)! : _workspaceFolders[0];
        string name = WorkspaceDisplayName + (switchTo ? "" : " copy") + WorkspaceExt;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = duplicate ? "Duplicate Workspace" : switchTo ? "Save Workspace As" : "Save Workspace As Copy",
            SuggestedFileName = name, DefaultExtension = "code-workspace",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(dir),
            FileTypeChoices = new[] { new FilePickerFileType("Workspace") { Patterns = new[] { "*" + WorkspaceExt } } },
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        if (!path.EndsWith(WorkspaceExt, StringComparison.OrdinalIgnoreCase)) path += WorkspaceExt;
        try
        {
            // A copy of a workspace file keeps its settings; a fresh file only lists the folders.
            if (_workspaceFile != null && File.Exists(_workspaceFile) && !string.Equals(_workspaceFile, path, StringComparison.OrdinalIgnoreCase))
            {
                if (!switchTo) File.Copy(_workspaceFile, path, overwrite: true);
            }
            WriteWorkspaceFile(path, _workspaceFolders);
        }
        catch (Exception ex) { StatusText.Text = "Could not save the workspace: " + ex.Message; return; }

        AddRecent("workspace.recentFolders", path);
        if (switchTo)
        {
            _workspaceFile = path;
            RebuildWorkspaceTree();
            StatusText.Text = "Workspace saved.";
        }
        else StatusText.Text = duplicate ? "Workspace duplicated: " + Path.GetFileName(path) : "Workspace copy saved.";
    }
}
