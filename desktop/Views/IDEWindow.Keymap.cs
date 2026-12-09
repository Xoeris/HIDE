using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// Keyboard shortcuts driven by the chosen keymap profile (ported from KeymapService / ApplyKeymapScheme). One dispatcher serves both
/// the Avalonia window and the native editor's key filter, and chords such as "Ctrl+K Ctrl+O" work by remembering the first step.
/// Copy / paste / undo / tab and the other basic editing keys are left to the editor itself.
/// </summary>
public partial class IDEWindow
{
    /// <summary>Keymap command id → the command (by title) it runs. Ids not listed here are either handled by the editor or not built yet.</summary>
    private static readonly Dictionary<string, string> KeymapCommandIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["workbench.action.toggleSidebarVisibility"] = "Toggle Left Sidebar",
        ["workbench.action.togglePanel"] = "Toggle Panel",
        ["workbench.action.viewExplorer"] = "Show Explorer",
        ["workbench.action.viewSearch"] = "Show Search",
        ["editor.action.findInFiles"] = "Show Search",
        ["workbench.action.viewSourceControl"] = "Show Source Control",
        ["workbench.action.viewRun"] = "Show Run and Debug",
        ["workbench.action.viewExtensions"] = "Show Extensions",
        ["workbench.action.viewTerminal"] = "Show Terminal",
        ["workbench.action.viewResources"] = "Open Resources Explorer",
        ["dualarity.openPanel"] = "Dualarity Check",
        ["workbench.action.toggleFullScreen"] = "Toggle Full Screen",
        ["workbench.action.zoomIn"] = "Editor: Zoom In",
        ["workbench.action.zoomOut"] = "Editor: Zoom Out",
        ["workbench.action.zoomReset"] = "Editor: Reset Zoom",
        ["workbench.action.quickOpen"] = "Go to File...",
        ["workbench.action.showCommands"] = "Show All Commands",
        ["editor.action.find"] = "Find",
        ["editor.action.replace"] = "Replace",
        ["editor.action.goToDeclaration"] = "Go to Definition",
        ["editor.action.goToImplementation"] = "Go to Definition",
        ["editor.action.goToReferences"] = "Find All References",
        ["editor.action.rename"] = "Rename Symbol",
        ["editor.action.quickFix"] = "Quick Fix...",
        ["editor.action.triggerParameterHints"] = "Show Signature Help",
        ["editor.action.formatDocument"] = "Format Document",
        ["editor.action.showHover"] = "Show Hover Information",
        ["editor.action.triggerSuggest"] = "Trigger Completion",
        ["file.openFile"] = "Open File...",
        ["file.openFolder"] = "Open Folder...",
        ["file.save"] = "Save",
        ["file.saveAll"] = "Save All",
        ["file.closeEditor"] = "Close Editor",
        ["file.closeAll"] = "Close All Editors",
        ["file.exit"] = "Close Window",
        ["editor.action.surroundWith"] = "Surround With...",
        ["editor.action.unwrapRemove"] = "Unwrap/Remove...",
        ["editor.action.insertLiveTemplate"] = "Insert Live Template...",
        ["editor.action.saveLiveTemplate"] = "Save as Live Template...",
        ["editor.action.generate"] = "Generate...",
        ["editor.action.overrideMethods"] = "Override Methods...",
        ["editor.action.implementMethods"] = "Implement Methods...",
        ["editor.action.delegateMethods"] = "Delegate Methods...",
        ["editor.action.organizeImports"] = "Optimize Imports",
        ["editor.action.rearrangeCode"] = "Rearrange Code",
        ["editor.action.updateCopyright"] = "Update Copyright...",
        ["editor.action.inspectCode"] = "Inspect Code...",
        ["editor.action.analyzeCode"] = "Analyze Code",
        ["editor.action.codeCleanup"] = "Code Cleanup...",
        ["editor.action.analyzeStackTrace"] = "Analyze Stack Trace or Thread Dump...",
        ["workbench.action.terminal.split"] = "Split Terminal",
        ["workbench.action.editor.nextChange"] = "Next Change",
        ["workbench.action.editor.previousChange"] = "Previous Change",
        ["workbench.action.openRecent"] = "Recent Files",
        ["editor.action.compareWith"] = "Compare With...",
        ["editor.action.compareWithClipboard"] = "Compare with Clipboard",
        ["refactor.this"] = "Refactor: Refactor This", ["refactor.renameFile"] = "Refactor: Rename File", ["refactor.move"] = "Refactor: Move",
        ["refactor.copy"] = "Refactor: Copy", ["refactor.safeDelete"] = "Refactor: Safe Delete", ["refactor.extract"] = "Refactor: Extract/Introduce",
        ["refactor.inline"] = "Refactor: Inline", ["refactor.invertBoolean"] = "Refactor: Invert Boolean", ["refactor.encapsulateFields"] = "Refactor: Encapsulate Fields",
        ["refactor.makeStatic"] = "Refactor: Make Static", ["refactor.toInstanceMethod"] = "Refactor: Convert To Instance Method",
        ["refactor.findDuplicates"] = "Refactor: Find and Replace Code Duplicates", ["refactor.removeUnusedResources"] = "Refactor: Remove Unused Resources",
        ["macro.record"] = "Record / Stop", ["macro.playback"] = "Playback", ["macro.load"] = "Load from Disk",
        ["file.newFile"] = "New Text File",
        ["file.newWindow"] = "New Window",
        ["file.saveAs"] = "Save As...",
        ["file.closeOthers"] = "Close Other Editors",
        ["file.closeRight"] = "Close Editors to the Right",
        ["file.closeSaved"] = "Close Saved Editors",
        ["file.copyPath"] = "Copy Path of Active File",
        ["file.reopenClosed"] = "Reopen Closed Editor",
        ["workbench.action.nextEditor"] = "Next Editor",
        ["workbench.action.previousEditor"] = "Previous Editor",
        ["workbench.action.navigateBack"] = "Back",
        ["workbench.action.navigateForward"] = "Forward",
        ["workbench.action.toggleZenMode"] = "Zen Mode",
        ["workbench.action.viewProblems"] = "Problems",
        ["workbench.action.viewOutput"] = "Output",
        ["workbench.action.viewDebugConsole"] = "Debug Console",
        ["editor.action.gotoLine"] = "Go to Line/Column...",
        ["editor.action.marker.next"] = "Next Problem",
        ["editor.action.marker.prev"] = "Previous Problem",
        ["editor.action.toggleLineComment"] = "Toggle Line Comment",
        ["editor.action.toggleBlockComment"] = "Toggle Block Comment",
        ["editor.action.expandSelection"] = "Expand Selection",
        ["editor.action.shrinkSelection"] = "Shrink Selection",
        ["editor.action.copyLinesUp"] = "Copy Line Up",
        ["editor.action.copyLinesDown"] = "Copy Line Down",
        ["editor.action.moveLinesUp"] = "Move Line Up",
        ["editor.action.moveLinesDown"] = "Move Line Down",
        ["editor.action.duplicateSelection"] = "Duplicate Selection",
        ["editor.action.insertCursorAbove"] = "Add Cursor Above",
        ["editor.action.insertCursorBelow"] = "Add Cursor Below",
        ["editor.action.insertCursorAtEndOfEachLineSelected"] = "Add Cursors to Line Ends",
        ["editor.action.addSelectionToNextFindMatch"] = "Add Next Occurrence",
        ["editor.action.addSelectionToPreviousFindMatch"] = "Add Previous Occurrence",
        ["editor.action.selectHighlights"] = "Select All Occurrences",
        ["editor.action.toggleColumnSelection"] = "Column Selection Mode",
        ["editor.action.toggleMultiCursorModifier"] = "Switch to Ctrl+Click for Multi-Cursor",
        ["editor.action.toggleCase"] = "Toggle Case",
        ["editor.action.joinLines"] = "Join Lines",
        ["editor.action.sortLines"] = "Sort Lines",
        ["editor.action.reverseLines"] = "Reverse Lines",
        ["editor.action.transpose"] = "Transpose",
        ["editor.action.convertIndents"] = "Convert Indents",
        ["editor.action.fillParagraph"] = "Fill Paragraph",
        ["editor.action.emmetExpand"] = "Emmet: Expand Abbreviation",
        ["editor.action.encodeXml"] = "Encode XML",
        ["editor.action.encodeHtml"] = "Encode HTML",
        ["editor.action.decodeHtml"] = "Decode HTML",
        ["editor.action.toggleBookmark"] = "Toggle Bookmark",
        ["editor.action.nextBookmark"] = "Next Bookmark",
        ["editor.action.prevBookmark"] = "Previous Bookmark",
        ["editor.action.autoIndentLines"] = "Auto-Indent Lines",
        ["editor.action.reformatFile"] = "Format Document",
        ["editor.action.findUsages"] = "Find Usages",
        ["editor.action.replaceInFiles"] = "Replace in Files",
        ["editor.action.searchInSelection"] = "Search In Selection",
        ["editor.action.quickDefinition"] = "Quick Definition",
        ["editor.action.quickDocumentation"] = "Quick Documentation",
        ["editor.action.typeInfo"] = "Type Info",
        ["editor.action.folding"] = "Toggle Fold",
    };

    /// <summary>Editing commands the native editor performs by itself; they are never bound at window level.</summary>
    private static readonly HashSet<string> EditorNativeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "editor.action.copy", "editor.action.cut", "editor.action.paste", "editor.action.undo", "editor.action.redo",
        "editor.action.selectAll", "editor.action.delete", "editor.action.indentSelection", "editor.action.unindentSelection",
    };

    /// <summary>Shortcuts that no profile defines but that the app has always had. A profile wins when it uses the same keys.</summary>
    private static readonly (string Gesture, string Command)[] FixedShortcuts =
    {
        ("Ctrl+P", "Go to File..."), ("Ctrl+Shift+P", "Show All Commands"), ("Ctrl+.", "Quick Fix..."), ("Ctrl+Shift+Space", "Show Signature Help"),
        ("Ctrl+Alt+\\", "Toggle Voltrix Mode"), ("Ctrl+Alt+N", "New Voltrix Task"),
    };

    /// <summary>The commands whose shortcut can be edited in Settings → Keyboard Shortcuts: (command id, command title).</summary>
    internal static IEnumerable<(string Id, string Title)> EditableShortcuts() => KeymapCommandIds.Select(kv => (kv.Key, kv.Value));

    private readonly Dictionary<KeyStep, string> _singleKeys = new();
    private readonly Dictionary<KeyStep, Dictionary<KeyStep, string>> _chordKeys = new();
    private KeyStep? _pendingChord;
    private DateTime _chordDeadline;

    private void InitKeymap()
    {
        AddHandler(KeyDownEvent, OnKeymapKeyDown, RoutingStrategies.Tunnel);
        SettingsService.Changed += key =>
        {
            if (key == "keybindings.keymap" || key == KeymapService.OverridesKey) Dispatcher.UIThread.Post(() => ApplyKeymap(announce: true));
        };
        ApplyKeymap(announce: false);
    }


    private void ApplyKeymap(bool announce)
    {
        var profile = SettingsService.GetString("keybindings.keymap", KeymapService.DefaultProfile);
        var km = KeymapService.Instance;
        km.Load(profile);

        _singleKeys.Clear(); _chordKeys.Clear(); _pendingChord = null;
        void Bind(string gesture, string command)
        {
            var steps = KeymapService.Parse(gesture);
            if (steps == null) return;
            if (steps.Length == 1) _singleKeys[steps[0]] = command;
            else
            {
                if (!_chordKeys.TryGetValue(steps[0], out var second)) _chordKeys[steps[0]] = second = new Dictionary<KeyStep, string>();
                second[steps[1]] = command;
            }
        }
        foreach (var (id, gesture) in km.Gestures)
        {
            if (string.IsNullOrWhiteSpace(gesture) || EditorNativeIds.Contains(id)) continue;
            if (KeymapCommandIds.TryGetValue(id, out var title)) Bind(gesture, title);
        }
        foreach (var (gesture, command) in FixedShortcuts)
        {
            var s = KeymapService.Parse(gesture)![0];
            if (!_singleKeys.ContainsKey(s) && !_chordKeys.ContainsKey(s)) _singleKeys[s] = command;
        }

        UpdateKeybindConflictsUi();
        UpdateMenuGestures();
        if (announce) StatusText.Text = $"Keymap: {profile} applied.";
    }

    private void UpdateKeybindConflictsUi()
    {
        int n = KeymapService.Instance.Conflicts.Count;
        KeybindConflictsPanel.IsVisible = n > 0;
        KeybindConflictsText.Text = $"{n} keybinding conflict{(n == 1 ? "" : "s")}";
        ToolTip.SetTip(KeybindConflictsPanel, string.Join("\n", KeymapService.Instance.Conflicts));
    }

    // ---- dispatch ---------------------------------------------------------------

    private void OnKeymapKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Q)
        {
            TrayService.Exit();
            e.Handled = true;
            return;
        }
        if (e.Handled || SettingsView.RecordingShortcut) return;   // Settings is recording a shortcut: the keys belong to it
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.None) return;
        var mods = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Meta);
        if (mods == KeyModifiers.Control && e.Key == Key.OemTilde && !_singleKeys.ContainsKey(new KeyStep(e.Key, mods)))
        {
            ToggleTerminalFocus(e.Source is Voltrix.Terminal.TerminalView);
            e.Handled = true;
            return;
        }
        // In the terminal, Ctrl/Alt keys and Ctrl+Shift+C/V belong to the shell. Ctrl+` still toggles the panel.
        if (e.Source is Voltrix.Terminal.TerminalView && e.Key != Key.OemTilde
            && (mods is KeyModifiers.Control or KeyModifiers.Alt || (mods == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key is Key.C or Key.V))) return;
        if (HandleKeyStep(new KeyStep(e.Key, mods))) e.Handled = true;
    }

    /// <summary>Runs the command bound to this key press, or starts / finishes a chord. Returns true when the key was consumed.</summary>
    private bool HandleKeyStep(KeyStep step)
    {
        if (_pendingChord is { } first)
        {
            _pendingChord = null;
            if (DateTime.UtcNow <= _chordDeadline && _chordKeys.TryGetValue(first, out var second))
            {
                StatusText.Text = "Ready";
                if (second.TryGetValue(step, out var cmd)) { Run(cmd); return true; }
                return step.Key == Key.Escape;      // a wrong second key cancels the chord; Esc is swallowed
            }
        }
        // A bare letter is typing, not a shortcut: single-step gestures need Ctrl/Alt or a function key.
        bool shortcutLike = step.Mods.HasFlag(KeyModifiers.Control) || step.Mods.HasFlag(KeyModifiers.Alt) || step.IsFunctionKey;
        if (!shortcutLike) return false;

        if (_chordKeys.ContainsKey(step))
        {
            _pendingChord = step;
            _chordDeadline = DateTime.UtcNow.AddSeconds(2);
            StatusText.Text = $"({KeymapService.Format(step)}) was pressed. Waiting for the second key of the chord…";
            return true;
        }
        if (_singleKeys.TryGetValue(step, out var command)) { Run(command); return true; }
        return false;
    }

    // ---- menu hints -------------------------------------------------------------

    /// <summary>Menu label → command title, for the menu items that show a shortcut.</summary>
    private static readonly Dictionary<string, string> MenuGestureCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Open File..."] = "Open File...", ["Open Folder..."] = "Open Folder...", ["Save"] = "Save", ["Save All"] = "Save All",
        ["Close Editor"] = "Close Editor", ["Close Window"] = "Close Window", ["Exit"] = "Close Window",
        ["Find"] = "Find", ["Replace"] = "Replace", ["Find in Files"] = "Show Search",
        ["Command Palette..."] = "Show All Commands", ["Toggle Sidebar"] = "Toggle Left Sidebar", ["Toggle Panel"] = "Toggle Panel",
        ["Explorer"] = "Show Explorer", ["Search"] = "Show Search", ["Source Control"] = "Show Source Control", ["Run"] = "Show Run and Debug",
        ["Extensions"] = "Show Extensions", ["Full Screen"] = "Toggle Full Screen", ["Dualarity"] = "Dualarity Check",
        ["Terminal"] = "Show Terminal", ["Go to Definition"] = "Go to Definition", ["Find All References"] = "Find All References",
        ["Format Document"] = "Format Document", ["Rename Symbol"] = "Rename Symbol",
    };

    private string GestureTextFor(string commandTitle)
    {
        var km = KeymapService.Instance;
        foreach (var (id, title) in KeymapCommandIds)
            if (title == commandTitle && km.Gestures.TryGetValue(id, out var g) && !string.IsNullOrWhiteSpace(g)) return g;
        foreach (var (gesture, command) in FixedShortcuts)
            if (command == commandTitle) return gesture;
        return "";
    }

    private void UpdateMenuGestures()
    {
        void Walk(IEnumerable<object?> items)
        {
            foreach (var o in items)
            {
                if (o is not MenuItem mi) continue;
                var text = HeaderText(mi);
                if (text != null && MenuGestureCommands.TryGetValue(text, out var title) && mi.Items.Count == 0)
                {
                    var gesture = GestureTextFor(title);
                    var steps = gesture == "" ? null : KeymapService.Parse(gesture);
                    if (mi.Header is Panel p && p.Children.OfType<TextBlock>().Skip(1).FirstOrDefault() is { } hint)
                        hint.Text = gesture;                                    // grid-style header: the second TextBlock is the hint
                    else
                        mi.InputGesture = steps is { Length: 1 } ? new KeyGesture(steps[0].Key, steps[0].Mods) : null;
                }
                Walk(mi.Items.Cast<object?>());
            }
        }
        Walk(TitleBarPart.TitleBarMenuRoot.Items.Cast<object?>());
    }
}
