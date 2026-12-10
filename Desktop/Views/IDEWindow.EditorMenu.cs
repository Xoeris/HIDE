using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using HIDE.Editor;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>The editor's right-click menu. The native editor window reports the click; the menu itself is an ordinary Avalonia popup.</summary>
public partial class IDEWindow
{
    private ContextMenu? _editorMenu;

    private void ShowEditorMenu(NativeEditorHost host, PixelPoint screen)
    {
        _editorMenu?.Close();
        var gestures = KeymapService.Instance.Gestures;
        var menu = new ContextMenu();
        void Item(string title, string? command = null, string? gestureId = null)
        {
            command ??= title;
            if (!_commands.Any(c => c.Title == command)) return;
            var mi = new MenuItem { Header = title };
            if (gestureId != null && gestures.TryGetValue(gestureId, out var g) && g.Length > 0) mi.InputGesture = Avalonia.Input.KeyGesture.Parse(g.Replace("Win", "Meta"));
            mi.Click += (_, _) => { host.FocusEditor(); Run(command); };
            menu.Items.Add(mi);
        }
        void Sep() { if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); }

        Item("Cut", gestureId: "editor.action.cut"); Item("Copy", gestureId: "editor.action.copy"); Item("Paste", gestureId: "editor.action.paste"); Sep();
        Item("Select All", gestureId: "editor.action.selectAll"); Sep();
        Item("Go to Definition", gestureId: "editor.action.revealDefinition"); Item("Rename Symbol", gestureId: "editor.action.rename"); Item("Quick Fix...", gestureId: "editor.action.quickFix"); Item("Show Hover Information", gestureId: "editor.action.showHover"); Sep();
        Item("Format Document", gestureId: "editor.action.formatDocument"); Item("Toggle Line Comment", gestureId: "editor.action.commentLine"); Item("Toggle Block Comment", gestureId: "editor.action.blockComment");
        if (menu.Items[^1] is Separator) menu.Items.RemoveAt(menu.Items.Count - 1);

        var pt = host.PointToClient(screen);
        menu.Placement = PlacementMode.AnchorAndGravity;
        menu.PlacementAnchor = PopupAnchor.TopLeft;
        menu.PlacementGravity = PopupGravity.BottomRight;
        menu.PlacementRect = new Rect(pt.X, pt.Y, 1, 1);
        menu.Closed += (_, _) => { if (ReferenceEquals(_editorMenu, menu)) _editorMenu = null; };
        _editorMenu = menu;
        menu.Open(host);
    }
}
