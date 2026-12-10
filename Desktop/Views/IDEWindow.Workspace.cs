using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>Workspace / Explorer logic (ported from IDEWindow.Explorer.Workspace + Explorer.Tree).</summary>
public partial class IDEWindow
{
    private string? _workspacePath;
    private readonly ObservableCollection<FileTreeNode> _explorerRoots = new();
    private FileTreeNode? _workspaceRoot;

    public string? WorkspacePath => _workspacePath;

    private static bool IsIgnoredName(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".hide", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("obj", StringComparison.OrdinalIgnoreCase);

    private void InitWorkspace()
    {
        var left = LeftSidebarPart;
        left.FileExplorer.ItemsSource = _explorerRoots;
        left.FileExplorer.SelectionChanged += FileExplorer_SelectionChanged;
        left.FileExplorer.DoubleTapped += (_, _) =>
        {
            if (left.FileExplorer.SelectedItem is FileTreeNode { IsFolder: true } n) { n.IsExpanded = !n.IsExpanded; return; }
            if (left.FileExplorer.SelectedItem is FileTreeNode { IsFolder: false, FullPath.Length: > 0 } f) OpenDocument(f.FullPath, preview: false);   // double-click pins the preview tab
        };
        // a right-click selects the node under it first (as WPF does), so a menu acts on what was clicked
        left.FileExplorer.AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (!e.GetCurrentPoint(left.FileExplorer).Properties.IsRightButtonPressed || e.Source is not Visual src) return;
            var node = ((src as Control)?.DataContext as FileTreeNode) ?? src.FindAncestorOfType<TreeViewItem>()?.DataContext as FileTreeNode;
            if (node != null && left.FileExplorer.SelectedItems?.Contains(node) != true) left.FileExplorer.SelectedItem = node;   // inside a multi-selection the right-click keeps it
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        left.OpenFolderBtn.Click += async (_, _) => await PickAndOpenFolderAsync();
        left.ExplorerRefreshBtn.Click += (_, _) => RefreshExplorer();
        left.ExplorerCollapseBtn.Click += (_, _) => CollapseAllFolders();

        TitleBarPart.FileOpenFolderItem.Click += async (_, _) => await PickAndOpenFolderAsync();
        TitleBarPart.FileOpenFileItem.Click += async (_, _) => await PickAndOpenFileAsync();
    }

    private async System.Threading.Tasks.Task PickAndOpenFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Open Folder", AllowMultiple = false });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (!string.IsNullOrEmpty(path)) await OpenFolderAsync(path);
    }

    private async System.Threading.Tasks.Task PickAndOpenFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open File", AllowMultiple = true });
        foreach (var f in files)
        {
            var p = f.TryGetLocalPath();
            if (!string.IsNullOrEmpty(p)) OpenDocument(p, preview: false);
        }
    }

    public System.Threading.Tasks.Task OpenFolderAsync(string path) => OpenWorkspaceFoldersAsync(new[] { path }, null);

    /// <summary>Opens one or more folders as the workspace (a .code-workspace file when <paramref name="workspaceFile"/> is given).</summary>
    public async System.Threading.Tasks.Task OpenWorkspaceFoldersAsync(IReadOnlyList<string> folders, string? workspaceFile)
    {
        var list = folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return;
        // Opening a folder closes all open editors (the empty-state text warns about exactly this).
        if (!await CloseAllDocumentsAsync()) return;

        string path = list[0];
        _workspaceFolders = list;
        _workspaceFile = workspaceFile;
        AddRecent("workspace.recentFolders", workspaceFile ?? path);
        ConfigureAgentWorkspace(path);
        RebuildWorkspaceTree();
        ResetLspForWorkspace();   // needs _workspacePath, which RebuildWorkspaceTree sets
        UpdateWorkspaceChip();   // _workspacePath is only set by now
        StatusText.Text = "Ready";
        StartIndexing();
        RestartMcp();
        RefreshGitStatus();
    }

    private void LoadNodeChildren(FileTreeNode node)
    {
        if (ReferenceEquals(node, _workspaceRoot) && _workspaceFolders.Count > 1) { LoadWorkspaceRoots(node); return; }
        node.Children.Clear();
        node.IsLoaded = true;
        try
        {
            var dirs = Directory.EnumerateDirectories(node.FullPath)
                .Where(d => !IsIgnoredName(Path.GetFileName(d)))
                .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase);
            foreach (var d in dirs)
            {
                var child = new FileTreeNode { Name = Path.GetFileName(d), FullPath = d, IsFolder = true, Parent = node, ChildrenLoader = LoadNodeChildren };
                // A placeholder makes the expander arrow appear before the folder is loaded.
                child.Children.Add(new FileTreeNode { Name = "", Parent = child });
                node.Children.Add(child);
            }
            var files = Directory.EnumerateFiles(node.FullPath).OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
                node.Children.Add(new FileTreeNode { Name = Path.GetFileName(f), FullPath = f, IsFolder = false, Parent = node });
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
    }

    private void RefreshExplorer()
    {
        if (_workspaceRoot == null || _workspacePath == null || !Directory.Exists(_workspacePath)) return;

        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(FileTreeNode n)
        {
            foreach (var c in n.Children)
            {
                if (c.IsFolder && c.IsExpanded) expanded.Add(c.FullPath);
                Collect(c);
            }
        }
        Collect(_workspaceRoot);

        LoadNodeChildren(_workspaceRoot);
        void Restore(FileTreeNode n)
        {
            foreach (var c in n.Children.ToList())
            {
                if (c.IsFolder && expanded.Contains(c.FullPath)) { c.IsExpanded = true; Restore(c); }
            }
        }
        Restore(_workspaceRoot);

        _explorerRoots.Clear();
        foreach (var c in _workspaceRoot.Children) _explorerRoots.Add(c);
    }

    private void CollapseAllFolders()
    {
        void Collapse(FileTreeNode n)
        {
            n.IsExpanded = false;
            foreach (var c in n.Children) Collapse(c);
        }
        foreach (var c in _explorerRoots) Collapse(c);
    }

    private void FileExplorer_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Ctrl/Shift clicks and multi-selections build a selection; only a plain click or arrow key on one file opens it
        var mods = _expMods; _expMods = KeyModifiers.None;
        if (mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Shift) || LeftSidebarPart.FileExplorer.SelectedItems?.Count != 1) return;
        if (LeftSidebarPart.FileExplorer.SelectedItem is FileTreeNode { IsFolder: false, FullPath.Length: > 0 } node)
            OpenDocument(node.FullPath, preview: true);
    }
}
