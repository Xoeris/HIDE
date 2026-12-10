using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Mouse behaviour ported from WPF: explorer multi-select with drag and drop (move, or copy with Ctrl or from outside the workspace),
/// dropping files from the OS onto the editor, and the tab right-click menu.
/// </summary>
public partial class IDEWindow
{
    private PointerPressedEventArgs? _expPress;
    private Point _expPressPt;
    private FileTreeNode? _expPressNode;
    private bool _expDragBusy, _expHoldSelection;
    private KeyModifiers _expMods;

    private List<FileTreeNode> SelectedNodes =>
        LeftSidebarPart.FileExplorer.SelectedItems?.OfType<FileTreeNode>().Where(n => !string.IsNullOrEmpty(n.FullPath)).ToList() ?? new();

    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    /// <summary>
    /// A native child window (the web page, the code editor) keeps Win32 keyboard focus after it is used, and while it does, Avalonia menus and popups
    /// open and are dismissed at once. A press on any Avalonia control therefore hands focus back to the main window first.
    /// </summary>
    private void ReclaimFocusFromNativeChild(PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (e.Source is Visual v && v.FindAncestorOfType<NativeControlHost>() != null) return;   // the press is on the native surface itself
        var main = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (main == IntPtr.Zero) return;
        var f = GetFocus();
        if (f != IntPtr.Zero && f != main && IsChild(main, f)) SetFocus(main);   // only real child windows: a menu popup is its own top-level window and must keep focus
    }

    private void InitMouseExtras()
    {
        AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) => ReclaimFocusFromNativeChild(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        var tree = LeftSidebarPart.FileExplorer;
        DragDrop.SetAllowDrop(tree, true);
        tree.AddHandler(InputElement.PointerPressedEvent, Explorer_PointerPressed, RoutingStrategies.Tunnel);
        tree.AddHandler(InputElement.PointerMovedEvent, Explorer_PointerMoved, RoutingStrategies.Tunnel);
        tree.AddHandler(InputElement.PointerReleasedEvent, Explorer_PointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        tree.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => { _expPress = null; _expHoldSelection = false; }, RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.AddDragOverHandler(tree, Explorer_DragOver);
        DragDrop.AddDropHandler(tree, Explorer_Drop);

        // files dropped from the OS onto the editor area or the tab strip open (a folder becomes the workspace)
        var ws = EditorWorkspacePart;
        foreach (Control c in new Control[] { ws.EditorArea, ws.TabScrollViewer, ws.WelcomeScreen })
        {
            DragDrop.SetAllowDrop(c, true);
            DragDrop.AddDragOverHandler(c, (_, e) => { e.DragEffects = DroppedPaths(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; });
            DragDrop.AddDropHandler(c, (_, e) => { e.Handled = true; Fire(() => OpenDroppedAsync(DroppedPaths(e))); });
        }
    }

    // ---- selection + drag start -------------------------------------------------

    private static FileTreeNode? NodeAt(Visual v) =>
        ((v as Control)?.DataContext as FileTreeNode) ?? v.FindAncestorOfType<TreeViewItem>()?.DataContext as FileTreeNode;

    private void Explorer_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var tree = LeftSidebarPart.FileExplorer;
        _expMods = e.KeyModifiers; _expPress = null; _expPressNode = null; _expHoldSelection = false;
        if (!e.GetCurrentPoint(tree).Properties.IsLeftButtonPressed || e.Source is TextBox || e.Source is not Visual src) return;
        var node = NodeAt(src);
        if (node == null || string.IsNullOrEmpty(node.FullPath)) return;
        _expPress = e; _expPressPt = e.GetPosition(this); _expPressNode = node;

        // pressing an already selected item of a multi-selection must not collapse it: a drag should carry all of them, and a plain click selects on release
        if (e.KeyModifiers == KeyModifiers.None && tree.SelectedItems?.Count > 1 && tree.SelectedItems.Contains(node))
        {
            _expHoldSelection = true;
            e.Handled = true;
            tree.Focus();
        }
    }

    private void Explorer_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_expPress == null || _expDragBusy) return;
        var tree = LeftSidebarPart.FileExplorer;
        if (!e.GetCurrentPoint(tree).Properties.IsLeftButtonPressed) { _expPress = null; _expHoldSelection = false; return; }
        var d = e.GetPosition(this) - _expPressPt;
        if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;

        var press = _expPress; var node = _expPressNode;
        _expPress = null; _expHoldSelection = false; _expDragBusy = true;
        if (node != null && tree.SelectedItems != null && !tree.SelectedItems.Contains(node)) tree.SelectedItem = node;   // dragging an unselected item drags just that item
        var paths = SelectedNodes.Select(n => n.FullPath).Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        _ = DragPathsAsync(press, paths);
    }

    private void Explorer_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var tree = LeftSidebarPart.FileExplorer;
        if (_expHoldSelection && _expPressNode != null)
        {
            tree.SelectedItems?.Clear();
            tree.SelectedItem = _expPressNode;   // a plain click inside a multi-selection narrows it to that item
        }
        _expPress = null; _expHoldSelection = false;
    }

    private async Task DragPathsAsync(PointerPressedEventArgs press, List<string> paths)
    {
        try
        {
            var data = new DataTransfer();
            foreach (var p in paths)
            {
                IStorageItem? item = Directory.Exists(p) ? await StorageProvider.TryGetFolderFromPathAsync(p) : await StorageProvider.TryGetFileFromPathAsync(p);
                if (item != null) data.Add(DataTransferItem.CreateFile(item));
            }
            if (data.Items.Count == 0) return;
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        catch (Exception ex) { StatusText.Text = "Drag failed: " + ex.Message; }
        finally { _expDragBusy = false; }
    }

    // ---- drop targets ------------------------------------------------------------

    private static List<string> DroppedPaths(DragEventArgs e) =>
        (e.DataTransfer.TryGetFiles() ?? Array.Empty<IStorageItem>()).Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToList();

    private string? DropDirectory(DragEventArgs e, out FileTreeNode? node)
    {
        node = e.Source is Visual v ? NodeAt(v) : null;
        if (node != null && !string.IsNullOrEmpty(node.FullPath)) return node.IsFolder ? node.FullPath : Path.GetDirectoryName(node.FullPath);
        return _workspacePath;
    }

    private bool IsInWorkspace(string path) =>
        _workspaceFolders.Any(f => path.StartsWith(f.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static bool IsSameOrInside(string dir, string root) =>
        dir.Equals(root, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Moving is the default for items already in the workspace; Ctrl, or items from outside it, copy.</summary>
    private DragDropEffects DropEffect(DragEventArgs e, string dir, List<string> sources)
    {
        if (sources.Count == 0) return DragDropEffects.None;
        foreach (var s in sources)
        {
            if (IsSameOrInside(dir, s)) return DragDropEffects.None;   // a folder cannot go into itself
        }
        bool copy = e.KeyModifiers.HasFlag(KeyModifiers.Control) || sources.Any(s => !IsInWorkspace(s));
        if (!copy && sources.All(s => string.Equals(Path.GetDirectoryName(s), dir, StringComparison.OrdinalIgnoreCase))) return DragDropEffects.None;   // already there
        return copy ? DragDropEffects.Copy : DragDropEffects.Move;
    }

    private void Explorer_DragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var dir = DropDirectory(e, out var node);
        e.DragEffects = dir == null ? DragDropEffects.None : DropEffect(e, dir, DroppedPaths(e));
        if (e.DragEffects != DragDropEffects.None && node is { IsFolder: true, IsExpanded: false }) node.IsExpanded = true;   // open a folder while hovering, like WPF
    }

    private void Explorer_Drop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var dir = DropDirectory(e, out _);
        var sources = DroppedPaths(e);
        if (dir == null || DropEffect(e, dir, sources) == DragDropEffects.None) return;
        bool copy = e.KeyModifiers.HasFlag(KeyModifiers.Control) || sources.Any(s => !IsInWorkspace(s));

        foreach (var src in sources)
        {
            if (IsSameOrInside(dir, src)) continue;
            string dest = Path.Combine(dir, Path.GetFileName(src.TrimEnd('\\', '/')));
            if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(dest) || Directory.Exists(dest)) dest = UniquePath(dir, src);
            try
            {
                if (copy) { if (Directory.Exists(src)) CopyDirectory(src, dest); else File.Copy(src, dest); }
                else
                {
                    if (Directory.Exists(src)) Directory.Move(src, dest); else File.Move(src, dest);
                    RetargetDocuments(src, dest);
                }
            }
            catch (Exception ex) { StatusText.Text = $"{(copy ? "Copy" : "Move")} failed: {ex.Message}"; }
        }
        RefreshExplorer();
    }

    private static string UniquePath(string dir, string src)
    {
        string ext = Path.GetExtension(src), name = Path.GetFileNameWithoutExtension(src);
        string dest;
        for (int i = 1; ; i++)
        {
            dest = Path.Combine(dir, $"{name} - Copy{(i > 1 ? $" ({i})" : "")}{ext}");
            if (!File.Exists(dest) && !Directory.Exists(dest)) return dest;
        }
    }

    private async Task OpenDroppedAsync(List<string> paths)
    {
        var dirs = paths.Where(Directory.Exists).ToList();
        if (dirs.Count > 0) { await OpenWorkspaceFoldersAsync(dirs, null); return; }
        foreach (var p in paths)
        {
            if (p.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)) { await OpenWorkspacePathAsync(p); return; }
            OpenDocument(p, preview: false);
        }
    }

    // ---- tab right-click menu ----------------------------------------------------

    private void ShowTabMenu(TabDocument doc, Control anchor)
    {
        var menu = new ContextMenu();
        void Item(string header, Action run, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => run();
            menu.Items.Add(mi);
        }
        int idx = OpenDocuments.IndexOf(doc);
        bool hasFile = !string.IsNullOrWhiteSpace(doc.FilePath);

        if (IsBrowserTab(doc)) AddBrowserTabItems(menu, doc);
        Item("Close", () => { doc.IsPinned = false; _ = CloseDocumentAsync(doc); });
        Item("Close Others", () => Fire(() => CloseManyAsync(OpenDocuments.Where(d => d != doc && !d.IsPinned).ToList(), "other")), OpenDocuments.Count > 1);
        Item("Close to the Right", () => Fire(() => CloseManyAsync(OpenDocuments.Skip(idx + 1).Where(d => !d.IsPinned).ToList(), "right")), idx >= 0 && idx < OpenDocuments.Count - 1);
        Item("Close Saved", () => Fire(() => CloseManyAsync(OpenDocuments.Where(d => !d.IsDirty && !d.IsPinned).ToList(), "saved")));
        Item("Close All", () => Fire(() => CloseManyAsync(OpenDocuments.Where(d => !d.IsPinned).ToList(), "all")));
        menu.Items.Add(new Separator());
        Item("Copy Path", () => Fire(() => CopyTabPathAsync(doc)));
        Item("Reveal in File Explorer", () =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{doc.FilePath}\"") { UseShellExecute = true }); }
            catch (Exception ex) { StatusText.Text = "Reveal failed: " + ex.Message; }
        }, hasFile && File.Exists(doc.FilePath));
        menu.Open(anchor);
    }

    private async Task CloseManyAsync(List<TabDocument> docs, string what)
    {
        if (docs.Count == 0) { StatusText.Text = what == "all" ? "No tabs to close." : $"No {what} tabs to close."; return; }
        int before = OpenDocuments.Count;
        foreach (var d in docs) await CloseDocumentAsync(d);
        int closed = before - OpenDocuments.Count;
        StatusText.Text = closed == docs.Count ? $"Closed {closed} tab(s)." : $"Closed {closed} of {docs.Count} tab(s).";
    }

    private async Task CopyTabPathAsync(TabDocument doc)
    {
        if (Clipboard == null) return;
        string value = !string.IsNullOrWhiteSpace(doc.FilePath) ? doc.FilePath : doc.Name;   // untitled tabs have no path: copy the name so the click is never dead
        await Clipboard.SetTextAsync(value);
        StatusText.Text = string.IsNullOrWhiteSpace(doc.FilePath) ? $"Copied tab name '{value}' (unsaved, no file path)." : "Path copied to clipboard.";
    }
}
