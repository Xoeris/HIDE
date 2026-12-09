using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>Explorer file operations (ported from IDEWindow.Explorer.Commands / InlineEdit / Keyboard).</summary>
public partial class IDEWindow
{
    private readonly List<string> _clipPaths = new();
    private bool _clipIsCut;

    // The node currently being created or renamed inline.
    private FileTreeNode? _editingNode;
    private bool _editingIsNew;
    private bool _editingNewIsFolder;
    private FileTreeNode? _editingParent;

    private FileTreeNode? SelectedNode => LeftSidebarPart.FileExplorer.SelectedItem as FileTreeNode;

    private void InitExplorerOps()
    {
        var l = LeftSidebarPart;

        WireMenu(l.FileExplorer.ContextFlyout as MenuFlyout, new()
        {
            ["New File..."] = () => BeginNew(false),
            ["New Folder..."] = () => BeginNew(true),
            ["Open in Integrated Terminal"] = () => StatusText.Text = "Integrated terminal is not migrated yet.",
            ["Reveal in File Explorer"] = RevealSelected,
            ["Cut"] = () => CopySelection(cut: true),
            ["Copy"] = () => CopySelection(cut: false),
            ["Paste"] = () => _ = PasteIntoAsync(SelectedNode),
            ["Copy Path"] = () => _ = CopyPathAsync(),
            ["Rename..."] = BeginRename,
            ["Delete"] = () => _ = DeleteSelectedAsync(),
        });
        WireMenu(l.ExplorerMoreBtn.ContextFlyout as MenuFlyout, new()
        {
            ["Open Folder..."] = () => _ = PickAndOpenFolderAsync(),
            ["New File..."] = () => BeginNew(false),
            ["New Folder..."] = () => BeginNew(true),
            ["Collapse Folders"] = CollapseAllFolders,
            ["Refresh Explorer"] = RefreshExplorer,
        });
        l.NewFileBtn.Click += (_, _) => BeginNew(false);
        l.NewFolderBtn.Click += (_, _) => BeginNew(true);

        // Keyboard: F2 / Delete / Ctrl+C,X,V on the tree; Enter/Escape inside the inline editor.
        l.FileExplorer.AddHandler(KeyDownEvent, Explorer_KeyDown, RoutingStrategies.Tunnel);
        l.FileExplorer.AddHandler(LostFocusEvent, Explorer_LostFocus, RoutingStrategies.Bubble);
    }

    private static void WireMenu(MenuFlyout? flyout, Dictionary<string, Action> map)
    {
        if (flyout == null) return;
        void Walk(IEnumerable<object?> items)
        {
            foreach (var o in items)
            {
                if (o is not MenuItem mi) continue;
                if (mi.Header is string h && map.TryGetValue(h, out var act)) mi.Click += (_, _) => act();
                Walk(mi.Items.Cast<object?>());
            }
        }
        Walk(flyout.Items.Cast<object?>());
    }

    // ---- inline create / rename -------------------------------------------------

    private string? TargetDirectory()
    {
        var n = SelectedNode;
        if (n == null) return _workspacePath;
        return n.IsFolder ? n.FullPath : Path.GetDirectoryName(n.FullPath) ?? _workspacePath;
    }

    private FileTreeNode? FindNodeByPath(string path) =>
        _workspaceRoot == null ? null : _workspaceRoot.Descendants().FirstOrDefault(n => string.Equals(n.FullPath, path, StringComparison.OrdinalIgnoreCase));

    private void BeginNew(bool folder)
    {
        if (_workspacePath == null || _workspaceRoot == null || _editingNode != null) return;
        var dir = TargetDirectory();
        if (dir == null) return;

        FileTreeNode parent = string.Equals(dir, _workspacePath, StringComparison.OrdinalIgnoreCase) && _workspaceFolders.Count <= 1
            ? _workspaceRoot
            : FindNodeByPath(dir) ?? _workspaceRoot;
        if (parent.IsFolder && parent != _workspaceRoot) parent.IsExpanded = true;

        var node = new FileTreeNode { Name = "", FullPath = "", IsFolder = folder, Parent = parent, IsEditing = true, EditText = "" };
        _editingNode = node; _editingIsNew = true; _editingNewIsFolder = folder; _editingParent = parent;
        var target = parent == _workspaceRoot ? _explorerRoots : parent.Children;
        target.Insert(0, node);
        FocusEditor(node);
    }

    private void BeginRename()
    {
        var n = SelectedNode;
        if (n == null || _editingNode != null || string.IsNullOrEmpty(n.FullPath)) return;
        n.EditText = n.Name;
        n.IsEditing = true;
        _editingNode = n; _editingIsNew = false; _editingParent = n.Parent;
        FocusEditor(n);
    }

    private void FocusEditor(FileTreeNode node)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var tb = LeftSidebarPart.FileExplorer.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => ReferenceEquals(t.DataContext, node) && t.IsVisible);
            if (tb == null) return;
            tb.Focus();
            if (!_editingIsNew && !node.IsFolder)
            {
                int dot = node.EditText.LastIndexOf('.');
                tb.SelectionStart = 0; tb.SelectionEnd = dot > 0 ? dot : node.EditText.Length;
            }
            else tb.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void Explorer_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (_editingNode != null && e.Source is TextBox tb && ReferenceEquals(tb.DataContext, _editingNode)) CommitEdit();
    }

    private void Explorer_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_editingNode != null && e.Source is TextBox)
        {
            if (e.Key == Key.Enter) { CommitEdit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CancelEdit(); e.Handled = true; }
            return;
        }
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.F2: BeginRename(); e.Handled = true; break;
            case Key.Delete: _ = DeleteSelectedAsync(); e.Handled = true; break;
            case Key.C when ctrl: CopySelection(false); e.Handled = true; break;
            case Key.X when ctrl: CopySelection(true); e.Handled = true; break;
            case Key.V when ctrl: _ = PasteIntoAsync(SelectedNode); e.Handled = true; break;
        }
    }

    private void CancelEdit()
    {
        var n = _editingNode;
        if (n == null) return;
        _editingNode = null;
        if (_editingIsNew)
        {
            _explorerRoots.Remove(n);
            n.Parent?.Children.Remove(n);
        }
        else { n.IsEditing = false; }
    }

    private void CommitEdit()
    {
        var n = _editingNode;
        if (n == null) return;
        var name = (n.EditText ?? "").Trim();
        _editingNode = null;

        if (_editingIsNew)
        {
            _explorerRoots.Remove(n);
            n.Parent?.Children.Remove(n);
            if (name.Length == 0) return;
            var dir = _editingParent == null || _editingParent == _workspaceRoot ? _workspacePath! : _editingParent.FullPath;
            if (!ValidName(name)) { StatusText.Text = $"Invalid name: {name}"; return; }
            var path = Path.Combine(dir, name);
            if (File.Exists(path) || Directory.Exists(path)) { StatusText.Text = $"'{name}' already exists."; return; }
            try
            {
                if (_editingNewIsFolder) Directory.CreateDirectory(path); else File.WriteAllText(path, "");
            }
            catch (Exception ex) { StatusText.Text = "Create failed: " + ex.Message; return; }
            RefreshExplorer();
            if (!_editingNewIsFolder) OpenDocument(path, preview: false);
            SelectPath(path);
            return;
        }

        n.IsEditing = false;
        if (name.Length == 0 || name == n.Name) return;
        if (!ValidName(name)) { StatusText.Text = $"Invalid name: {name}"; return; }
        var oldPath = n.FullPath;
        var newPath = Path.Combine(Path.GetDirectoryName(oldPath) ?? "", name);
        if (File.Exists(newPath) || Directory.Exists(newPath)) { StatusText.Text = $"'{name}' already exists."; return; }
        try
        {
            if (n.IsFolder) Directory.Move(oldPath, newPath); else File.Move(oldPath, newPath);
        }
        catch (Exception ex) { StatusText.Text = "Rename failed: " + ex.Message; return; }
        RetargetDocuments(oldPath, newPath);
        RefreshExplorer();
        SelectPath(newPath);
    }

    private static bool ValidName(string name) =>
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name != "." && name != "..";

    private void SelectPath(string path)
    {
        var node = FindNodeByPath(path);
        if (node != null) LeftSidebarPart.FileExplorer.SelectedItem = node;
    }

    // ---- open documents follow file changes ------------------------------------

    private void RetargetDocuments(string oldPath, string newPath)
    {
        foreach (var d in OpenDocuments)
        {
            if (string.Equals(d.FilePath, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                d.FilePath = newPath; d.Name = Path.GetFileName(newPath); d.IconBrush = ExplorerIcons.GetFileBrush(d.Name);
            }
            else if (d.FilePath.StartsWith(oldPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                d.FilePath = newPath + d.FilePath.Substring(oldPath.Length);
            }
        }
    }

    private void CloseDocumentsUnder(string path)
    {
        foreach (var d in OpenDocuments.ToList())
        {
            bool under = string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase)
                || d.FilePath.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (!under) continue;
            d.IsDirty = false; // the file is gone, nothing to save
            _ = CloseDocumentAsync(d);
        }
    }

    // ---- delete / copy / paste / reveal ----------------------------------------

    private async Task DeleteSelectedAsync()
    {
        var nodes = SelectedNodes;
        if (nodes.Count == 0) return;
        string message = nodes.Count == 1 ? $"Are you sure you want to delete '{nodes[0].Name}'?" : $"Are you sure you want to delete these {nodes.Count} items?";
        if (!await ConfirmAsync(message, "Confirm Delete", "Delete")) return;
        foreach (var n in nodes)
        {
            try
            {
                if (File.Exists(n.FullPath)) File.Delete(n.FullPath);
                else if (Directory.Exists(n.FullPath)) Directory.Delete(n.FullPath, true);
            }
            catch (Exception ex) { StatusText.Text = $"Failed to delete '{n.Name}': {ex.Message}"; continue; }
            CloseDocumentsUnder(n.FullPath);
        }
        LeftSidebarPart.FileExplorer.SelectedItems?.Clear();
        RefreshExplorer();
    }

    private void CopySelection(bool cut)
    {
        var nodes = SelectedNodes;
        if (nodes.Count == 0) return;
        _clipPaths.Clear();
        _clipPaths.AddRange(nodes.Select(n => n.FullPath));
        _clipIsCut = cut;
        StatusText.Text = cut ? "Cut." : "Copied.";
    }

    private async Task PasteIntoAsync(FileTreeNode? target)
    {
        if (_workspacePath == null || _clipPaths.Count == 0) return;
        string dir = target == null ? _workspacePath : (target.IsFolder ? target.FullPath : Path.GetDirectoryName(target.FullPath) ?? _workspacePath);

        foreach (var src in _clipPaths.ToList())
        {
            if (!File.Exists(src) && !Directory.Exists(src)) continue;
            if (dir.StartsWith(src, StringComparison.OrdinalIgnoreCase)) continue; // can't paste into itself

            string dest = Path.Combine(dir, Path.GetFileName(src));
            string ext = Path.GetExtension(src), baseName = Path.GetFileNameWithoutExtension(src);
            for (int i = 1; File.Exists(dest) || Directory.Exists(dest); i++)
                dest = Path.Combine(dir, $"{baseName} - Copy{(i > 1 ? $" ({i})" : "")}{ext}");
            try
            {
                if (_clipIsCut)
                {
                    if (Directory.Exists(src)) Directory.Move(src, dest); else File.Move(src, dest);
                    RetargetDocuments(src, dest);
                }
                else if (Directory.Exists(src)) CopyDirectory(src, dest);
                else File.Copy(src, dest, true);
            }
            catch (Exception ex) { StatusText.Text = "Paste failed: " + ex.Message; }
        }
        if (_clipIsCut) _clipPaths.Clear();
        RefreshExplorer();
        await Task.CompletedTask;
    }

    private static void CopyDirectory(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src)) CopyDirectory(d, Path.Combine(dest, Path.GetFileName(d)));
    }

    private async Task CopyPathAsync()
    {
        var nodes = SelectedNodes;
        if (nodes.Count == 0 || Clipboard == null) return;
        await Clipboard.SetTextAsync(string.Join(Environment.NewLine, nodes.Select(n => n.FullPath)));
        StatusText.Text = "Path copied to clipboard.";
    }

    private void RevealSelected()
    {
        var n = SelectedNode;
        if (n == null) return;
        try
        {
            if (File.Exists(n.FullPath)) Process.Start("explorer.exe", $"/select,\"{n.FullPath}\"");
            else Process.Start("explorer.exe", $"\"{n.FullPath}\"");
        }
        catch { }
    }

    // ---- generic confirm dialog -------------------------------------------------

    private async Task<bool> ConfirmAsync(string message, string title, string okText)
    {
        bool ok = false;
        var dlg = new Window
        {
            Title = title, Width = 420, Height = 150, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = HIDE.Services.Theme.Brush("#1F1F1F"),
        };
        var yes = new Button { Content = okText, MinWidth = 84 }; yes.Classes.Add("primary");
        var no = new Button { Content = "Cancel", MinWidth = 84 }; no.Classes.Add("inactive");
        yes.Click += (_, _) => { ok = true; dlg.Close(); };
        no.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 18,
            Children =
            {
                new TextBlock { Text = message, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } },
            }
        };
        await dlg.ShowDialog(this);
        return ok;
    }
}
