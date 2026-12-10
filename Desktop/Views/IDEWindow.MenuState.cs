using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HIDE.Views;

/// <summary>
/// Greys out title-bar menu items that have nothing to act on, the way VS Code (and HENGINE's Hub) do: editing commands need a
/// text editor, workspace commands need an open folder. The state is worked out each time a menu opens, so it always matches what is
/// on screen without every document/folder change having to remember to update the menus. A greyed submenu can't be opened at all.
/// </summary>
public partial class IDEWindow
{
    private enum MenuNeed { TextEditor, AnyEditor, Workspace, DirtyDocument }

    // Keyed by the item's visible label. Labels that appear in more than one menu mean the same kind of action in each.
    private static readonly Dictionary<string, MenuNeed> MenuNeeds = BuildMenuNeeds();

    private static Dictionary<string, MenuNeed> BuildMenuNeeds()
    {
        var d = new Dictionary<string, MenuNeed>(StringComparer.OrdinalIgnoreCase);
        void Add(MenuNeed need, params string[] labels) { foreach (var l in labels) d[l] = need; }

        // File
        Add(MenuNeed.AnyEditor, "Close Editor", "Save As...");
        Add(MenuNeed.TextEditor, "Save", "Revert File");
        Add(MenuNeed.DirtyDocument, "Save All");
        Add(MenuNeed.Workspace, "Save Workspace As...", "Save Workspace As Copy...", "Duplicate Workspace", "Add Folder to Workspace...");

        // Edit (Find in Files / Replace in Files stay on: VS Code opens the search view even without a folder)
        Add(MenuNeed.TextEditor, "Undo", "Redo", "Cut", "Copy", "Paste", "Find", "Replace",
            "Toggle Line Comment", "Toggle Block Comment", "Emmet: Expand Abbreviation",
            "Selection", "Delete", "Search In Selection", "Find Usages", "Toggle Case", "Join Lines", "Fill Paragraph", "Sort Lines",
            "Reverse Lines", "Transpose", "Indent Selection", "Unindent Line or Selection", "Convert Indents", "Bookmarks",
            "Encode XML/HTML Special Characters", "Code", "Refactor");

        // Go (whole-workspace navigation needs a folder; the rest needs an editor)
        Add(MenuNeed.TextEditor, "Last Edit Location", "Go to Symbol in Editor...", "Go to Definition", "Go to Declaration",
            "Go to Type Definition", "Go to Implementations", "Go to References", "Go to Line/Column...", "Go to Bracket",
            "Next Change", "Previous Change");
        Add(MenuNeed.AnyEditor, "Switch Editor");
        Add(MenuNeed.Workspace, "Go to File...", "Go to Symbol in Workspace...");

        // View
        Add(MenuNeed.TextEditor, "Quick Definition", "Show Siblings", "Quick Type Definition", "Quick Documentation", "Parameter Info",
            "Type Info", "Context Info", "Jump to Source", "Compare with Clipboard", "Active Editor", "Word Wrap",
            "Increase Font Size in All Editors", "Decrease Font Size in All Editors", "Reset Font Size in All Editors", "Bidi Text Base Direction");
        return d;
    }

    private void InitMenuState()
    {
        // SubmenuOpened bubbles, so one handler on the menu bar sees every menu and nested submenu as it opens.
        TitleBarPart.TitleBarMenuRoot.AddHandler(MenuItem.SubmenuOpenedEvent, (_, e) =>
        {
            if (e.Source is MenuItem opened) RefreshMenuState(opened);
        }, RoutingStrategies.Bubble);
    }

    private void RefreshMenuState(MenuItem menu)
    {
        bool textEditor = _activeDoc is { ViewerKind: null, IsDualarityTab: false };
        bool anyEditor = _activeDoc != null;
        bool workspace = !string.IsNullOrEmpty(_workspacePath);
        bool dirty = OpenDocuments.Any(d => d.IsDirty);

        foreach (var mi in menu.Items.OfType<MenuItem>())
        {
            var label = HeaderText(mi);
            if (label == null || !MenuNeeds.TryGetValue(label, out var need)) continue;
            mi.IsEnabled = need switch
            {
                MenuNeed.TextEditor => textEditor,
                MenuNeed.AnyEditor => anyEditor,
                MenuNeed.Workspace => workspace,
                MenuNeed.DirtyDocument => dirty,
                _ => true,
            };
        }
    }
}
