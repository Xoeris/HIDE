using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Models;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// One command table drives the menus, the keyboard shortcuts and the command palette, so they cannot drift apart
/// (ported from IDEWindow.Commands / Misc.CommandPalette / Sidebar.Toggle).
/// </summary>
public partial class IDEWindow
{
    private sealed record Cmd(string Title, string Category, Action Run);

    private readonly List<Cmd> _commands = new();
    private List<string>? _fileCache;

    private void InitCommands()
    {
        void Add(string title, string category, Action run) => _commands.Add(new Cmd(title, category, run));

        Add("Toggle Left Sidebar", "View", ToggleLeftSidebar);
        Add("Toggle Right Sidebar", "View", ToggleRightSidebar);
        Add("Toggle Panel", "View", TogglePanel);
        Add("Show Explorer", "View", () => { EnsureLeftVisible(); ShowLeftPanel(LeftSidebarPart.ExplorerBtn); });
        Add("Show Search", "View", () => { EnsureLeftVisible(); ShowLeftPanel(LeftSidebarPart.SearchBtn); LeftSidebarPart.SearchInputBox.Focus(); });
        Add("Show Source Control", "View", () => { EnsureLeftVisible(); ShowLeftPanel(LeftSidebarPart.GitBtn); RefreshGitStatus(); });
        Add("Show Run and Debug", "View", () => { EnsureLeftVisible(); ShowLeftPanel(LeftSidebarPart.RunBtn); });
        Add("Show Extensions", "View", () => { EnsureLeftVisible(); ShowLeftPanel(LeftSidebarPart.ExtensionsSideBtn); });
        Add("Dualarity Check", "Tools", OpenDualarityTab);
        Add("Real-Time Preview", "Tools", ToggleRealTimePreview);
        Add("Open Settings", "Preferences", () => OpenSettings());
        Add("Open Browser Homepage", "Browser", () => OpenBrowserTab(HomepageUrl));
        Add("New Browser Tab...", "Browser", () => _ = OpenBrowserPromptAsync());
        Add("Search the Web...", "Browser", () => ShowCommandPalette("?"));
        Add("Open Documentation", "Help", () => OpenInBrowser(DocsUrl));
        Add("Open Resources Explorer", "Tools", () => OpenResourcesExplorer());
        Add("Show Terminal", "View", () => { EnsurePanelVisible(); ShowBottomTab(BottomPanelPart.TerminalMainGrid); });
        Add("Go to File...", "Go", () => ShowCommandPalette(""));
        Add("Show All Commands", "Go", () => ShowCommandPalette(">"));
        Add("Toggle Full Screen", "View", () => WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen);
        Add("Undo", "Edit", () => _editor?.Undo());
        Add("Redo", "Edit", () => _editor?.Redo());
        Add("Cut", "Edit", () => _editor?.Cut());
        Add("Copy", "Edit", () => _editor?.Copy());
        Add("Paste", "Edit", () => _editor?.Paste());
        Add("Select All", "Edit", () => _editor?.SelectAll());
        Add("Find", "Edit", () => OpenFind(false));
        Add("Replace", "Edit", () => OpenFind(true));
        Add("Editor: Zoom In", "View", () => ZoomEditor(0.1));
        Add("Editor: Zoom Out", "View", () => ZoomEditor(-0.1));
        Add("Editor: Reset Zoom", "View", () => ZoomEditor(0));
        Add("Toggle Word Wrap", "View", ToggleWordWrap);
        Add("Split Editor", "View", ToggleSplit);
        Add("Open Settings File", "Preferences", OpenSettingsFile);
        Add("Go to Definition", "Go", LspGoToDefinition);
        Add("Rename Symbol", "Edit", () => _ = RenameSymbolAsync());
        Add("Quick Fix...", "Edit", () => _ = QuickFixAsync());
        Add("Find All References", "Go", () => _ = FindReferencesAsync());
        Add("Go to Symbol in File...", "Go", () => _ = DocumentSymbolsAsync());
        Add("Show Signature Help", "Edit", () => _ = SignatureHelpAsync());
        Add("Format Document", "Edit", LspFormatDocument);
        Add("Show Hover Information", "Edit", LspHover);
        Add("Trigger Completion", "Edit", () => TriggerCompletion(null));
        Add("Open File...", "File", () => _ = PickAndOpenFileAsync());
        Add("Open Folder...", "File", () => _ = PickAndOpenFolderAsync());
        Add("Save", "File", SaveActive);
        Add("Save All", "File", SaveAll);
        Add("Close Editor", "File", () => { if (_activeDoc != null) _ = CloseDocumentAsync(_activeDoc); });
        Add("Close All Editors", "File", () => _ = CloseAllDocumentsAsync());
        Add("Close Window", "File", Close);
        Add("Quit", "File", TrayService.Exit);
        Add("Split Terminal", "Terminal", () => { EnsurePanelVisible(); if (AtBottom("terminal")) ShowBottomTab(BottomPanelPart.TerminalMainGrid); SplitTerminal(); });
        Add("New Terminal", "Terminal", () => { EnsurePanelVisible(); ShowBottomTab(BottomPanelPart.TerminalMainGrid); NewTerminal(_selectedTerminal); });
        Add("Clear Terminal", "Terminal", ClearTerminal);
        Add("Kill Terminal", "Terminal", () => { if (FocusedTerminal is { } f) KillTerminal(f); });
        Add("Refresh Explorer", "Explorer", RefreshExplorer);
        Add("Collapse Folders in Explorer", "Explorer", CollapseAllFolders);
        Add("New File...", "Explorer", () => BeginNew(false));
        Add("New Folder...", "Explorer", () => BeginNew(true));
        Add("Refresh Source Control", "Git", RefreshGitStatus);
        Add("Pull", "Git", () => _ = GitSimpleAsync("Pull", "pull", "--ff-only"));
        Add("Push", "Git", () => _ = GitSimpleAsync("Push", "push"));
        Add("Welcome", "Help", () => { while (OpenDocuments.Count > 0 && false) { } EditorWorkspacePart.WelcomeScreen.IsVisible = OpenDocuments.Count == 0; });
        Add("About HIDE", "Help", () => _ = ShowAboutAsync());

        // Keyboard shortcuts come from the keymap profile (IDEWindow.Keymap.cs).

        // Title-bar toggle buttons + palette button.
        TitleBarPart.SidebarToggleBtn.Click += (_, _) => ToggleLeftSidebar();
        TitleBarPart.RightSidebarToggleBtn.Click += (_, _) => ToggleRightSidebar();
        TitleBarPart.TerminalToggleBtn.Click += (_, _) => TogglePanel();
        TitleBarPart.CommandPaletteBtn.Click += (_, _) => ShowCommandPalette("");

        WireTitleMenus();
        InitMenuState();
        InitPaletteUi();
    }

    private void Run(string title) => _commands.FirstOrDefault(c => c.Title == title)?.Run();

    // ---- menus ------------------------------------------------------------------

    private static string? HeaderText(MenuItem mi) => mi.Header switch
    {
        string s => s,
        Panel p => p.Children.OfType<TextBlock>().FirstOrDefault()?.Text,
        _ => null,
    };

    private void WireTitleMenus()
    {
        // Menu label → command title. Items already wired elsewhere (Open/Save/…) are skipped here.
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Command Palette..."] = "@palette", ["Toggle Sidebar"] = "Toggle Left Sidebar",
            ["Explorer"] = "Show Explorer", ["Search"] = "Show Search", ["Source Control"] = "Show Source Control",
            ["Run"] = "Show Run and Debug", ["Extensions"] = "Show Extensions", ["Full Screen"] = "Toggle Full Screen",
            ["Dualarity"] = "Dualarity Check", ["Close Editor"] = "Close Editor", ["Close Window"] = "Close Window", ["Exit"] = "Quit",
            ["Welcome"] = "Welcome", ["About"] = "About HIDE", ["Terminal"] = null!, ["New Terminal"] = "New Terminal",
            ["Find"] = "Find", ["Replace"] = "Replace", ["Toggle Word Wrap"] = "Toggle Word Wrap",
            ["Undo"] = "Undo", ["Redo"] = "Redo", ["Cut"] = "Cut", ["Copy"] = "Copy", ["Paste"] = "Paste", ["Select All"] = "Select All",
            ["Toggle Panel"] = "Toggle Panel", ["Clear Terminal"] = "Clear Terminal", ["Kill Terminal"] = "Kill Terminal",
        };
        void Walk(IEnumerable<object?> items)
        {
            foreach (var o in items)
            {
                if (o is not MenuItem mi) continue;
                var text = HeaderText(mi);
                if (text != null && map.TryGetValue(text, out var cmd) && cmd != null && mi.Items.Count == 0)
                {
                    if (cmd == "@palette") mi.Click += (_, _) => ShowCommandPalette(">");
                    else mi.Click += (_, _) => Run(cmd);
                }
                Walk(mi.Items.Cast<object?>());
            }
        }
        Walk(TitleBarPart.TitleBarMenuRoot.Items.Cast<object?>());
    }

    // ---- layout toggles ---------------------------------------------------------

    // Sidebar / panel show, hide, resize and drag logic lives in IDEWindow.SidebarLayout.cs.

    // ---- command palette --------------------------------------------------------

    private void InitPaletteUi()
    {
        var m = ModalOverlaysPart;
        m.CommandPaletteInput.TextChanged += (_, _) => FilterPalette();
        m.CommandPaletteInput.KeyDown += PaletteInput_KeyDown;
        m.CommandPaletteList.DoubleTapped += (_, _) => ExecutePaletteSelection();
        m.CommandPaletteOverlay.PointerPressed += (_, e) => { if (ReferenceEquals(e.Source, m.CommandPaletteOverlay)) HideCommandPalette(); };
    }

    private void ShowCommandPalette(string prefix)
    {
        var m = ModalOverlaysPart;
        // A native child window always paints above Avalonia content, so the editor steps aside while the palette is open.
        _editorHiddenForPalette = EditorWorkspacePart.CodeEditor.IsVisible;
        if (_editorHiddenForPalette) EditorWorkspacePart.CodeEditor.IsVisible = false;
        HideVideoSurface();
        m.CommandPaletteOverlay.IsVisible = true;
        m.CommandPaletteInput.Text = prefix;
        m.CommandPaletteInput.Focus();
        m.CommandPaletteInput.CaretIndex = prefix.Length;
        FilterPalette();
    }

    private bool _editorHiddenForPalette;

    private void HideCommandPalette()
    {
        ModalOverlaysPart.CommandPaletteOverlay.IsVisible = false;
        _paletteCustom = null;
        if (_paletteWatermark != null) { ModalOverlaysPart.CommandPaletteInput.Watermark = _paletteWatermark; _paletteWatermark = null; }
        ShowVideoSurface();
        if (_editorHiddenForPalette) { EditorWorkspacePart.CodeEditor.IsVisible = true; _editorHiddenForPalette = false; _editor?.FocusEditor(); }
    }

    private void PaletteInput_KeyDown(object? sender, KeyEventArgs e)
    {
        var list = ModalOverlaysPart.CommandPaletteList;
        switch (e.Key)
        {
            case Key.Escape: HideCommandPalette(); e.Handled = true; break;
            case Key.Enter: ExecutePaletteSelection(); e.Handled = true; break;
            case Key.Down: list.SelectedIndex = Math.Min(list.ItemCount - 1, list.SelectedIndex + 1); list.ScrollIntoView(list.SelectedIndex); e.Handled = true; break;
            case Key.Up: list.SelectedIndex = Math.Max(0, list.SelectedIndex - 1); list.ScrollIntoView(list.SelectedIndex); e.Handled = true; break;
        }
    }

    private void ExecutePaletteSelection()
    {
        if (ModalOverlaysPart.CommandPaletteList.SelectedItem is not CommandPaletteItem item) return;
        HideCommandPalette();
        item.Action?.Invoke();
    }

    private void FilterPalette()
    {
        var m = ModalOverlaysPart;
        string q = m.CommandPaletteInput.Text ?? "";
        List<CommandPaletteItem> results;
        if (_paletteCustom != null)
        {
            string f = q.Trim();
            results = _paletteCustom.Where(i => f.Length == 0 || i.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || i.Subtext.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
            m.CommandPaletteList.ItemsSource = results;
            if (results.Count > 0) m.CommandPaletteList.SelectedIndex = 0;
            return;
        }
        if (q.StartsWith('>'))
        {
            string s = q.Substring(1).Trim();
            results = _commands
                .Where(c => s.Length == 0 || c.Title.Contains(s, StringComparison.OrdinalIgnoreCase) || c.Category.Contains(s, StringComparison.OrdinalIgnoreCase))
                .Select(c => new CommandPaletteItem { Name = c.Title, Subtext = c.Category, Action = c.Run }).ToList();
        }
        else if (q.StartsWith('?'))
        {
            results = WebSearchResults(q.Substring(1).Trim());
        }
        else if (q.StartsWith('#'))
        {
            results = SymbolResults(q.Substring(1).Trim());
        }
        else
        {
            results = QuickOpenFiles(q.Trim());
        }
        m.CommandPaletteList.ItemsSource = results;
        if (results.Count > 0) m.CommandPaletteList.SelectedIndex = 0;
    }

    private List<CommandPaletteItem> QuickOpenFiles(string query)
    {
        if (_workspacePath == null)
            return new() { new CommandPaletteItem { Name = "No folder open", Subtext = "Open a folder to search its files" } };

        _fileCache ??= ListWorkspaceFiles(_workspacePath, 20000);
        IEnumerable<string> files = _fileCache;
        if (query.Length > 0)
        {
            files = files
                .Select(f => (f, name: Path.GetFileName(f)))
                .Where(x => x.name.Contains(query, StringComparison.OrdinalIgnoreCase) || x.f.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(x => x.name.Length)
                .Select(x => x.f);
        }
        return files.Take(100).Select(f => new CommandPaletteItem
        {
            Name = Path.GetFileName(f), Subtext = Path.GetRelativePath(_workspacePath, f), Action = () => OpenDocument(f, preview: false),
        }).ToList();
    }

    private static List<string> ListWorkspaceFiles(string root, int limit)
    {
        var list = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0 && list.Count < limit)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    var n = Path.GetFileName(d);
                    if (!IsIgnoredName(n) && !n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) stack.Push(d);
                }
                foreach (var f in Directory.EnumerateFiles(dir)) { list.Add(f); if (list.Count >= limit) break; }
            }
            catch { }
        }
        return list;
    }

    // ---- about ------------------------------------------------------------------

    private async Task ShowAboutAsync()
    {
        var ver = typeof(IDEWindow).Assembly.GetName().Version?.ToString() ?? "dev";
        var ok = new Button { Content = "OK", MinWidth = 84, HorizontalAlignment = HorizontalAlignment.Right };
        ok.Classes.Add("primary");
        var dlg = new Window
        {
            Title = "About HIDE", Width = 380, Height = 170, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = HIDE.Services.Theme.Brush("#1F1F1F"),
        };
        ok.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = "HIDE", Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), FontSize = 20, FontWeight = FontWeight.Bold },
                new TextBlock { Text = $"Version {ver}\nYours to run, yours to own.", Foreground = HIDE.Services.Theme.Brush("#CCCCCC") },
                ok,
            }
        };
        await dlg.ShowDialog(this);
    }
}
