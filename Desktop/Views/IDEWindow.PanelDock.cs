using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace HIDE.Views;

/// <summary>
/// Bottom-panel tabs (Problems, Output, Debug Console, Terminal) can be dragged onto the left or right side panel, where they get an
/// activity-bar icon and fill the sidebar. Ported in spirit from IDEWindow.Menu.PanelMove (MovePanelLocation); the drag is new.
/// A docked panel's icon has a menu and can be dragged back to the bottom panel.
/// </summary>
public partial class IDEWindow
{
    private enum DockSide { Bottom, Left, Right }

    private sealed record Movable(string Id, string Title, Button Tab, Control Content, string IconPath);

    private List<Movable> _movables = new();
    private readonly Dictionary<string, DockSide> _dockSide = new();
    private readonly Dictionary<string, Button> _dockButtons = new();
    private string? _leftDocked, _rightDocked;
    private bool _restoringDock;

    /// <summary>The terminal's own toolbar shows only while the terminal is docked in a sidebar; at the bottom the panel header has those actions.</summary>
    private void UpdateTerminalDockBar() => BottomPanelPart.TerminalDockBar.IsVisible = !AtBottom("terminal");

    private void SaveDock() { UpdateTerminalDockBar(); if (!_restoringDock) HIDE.Services.SettingsService.Set("panels.docked", string.Join(",", _dockSide.Where(kv => kv.Value != DockSide.Bottom).Select(kv => kv.Key + ":" + kv.Value))); }

    private Button? _dragBtn; private Movable? _dragItem; private Point _dragFrom; private bool _dragging; private DockSide? _dragTarget;
    private IBrush? _leftBorderBackup, _rightBorderBackup;

    private void InitPanelDock()
    {
        var b = BottomPanelPart;
        _movables = new()
        {
            new("problems", "Problems", b.TabProblems, b.ProblemsGrid, "M12,2L1,21H23L12,2ZM12,16A1,1 0 0,1 11,15A1,1 0 0,1 12,14A1,1 0 0,1 13,15A1,1 0 0,1 12,16ZM13,13H11V9H13V13Z"),
            new("output", "Output", b.TabOutput, b.OutputGrid, "M13,9V3.5L18.5,9M6,2C4.89,2 4,2.89 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2H6Z"),
            new("debugConsole", "Debug Console", b.TabDebugConsole, b.DebugConsoleGrid, "M8,3A2,2 0 0,0 6,5V9A2,2 0 0,1 4,11H3V13H4A2,2 0 0,1 6,15V19A2,2 0 0,0 8,21H10V19H8V14A2,2 0 0,0 6,12A2,2 0 0,0 8,10V5H10V3M16,3A2,2 0 0,1 18,5V9A2,2 0 0,0 20,11H21V13H20A2,2 0 0,0 18,15V19A2,2 0 0,1 16,21H14V19H16V14A2,2 0 0,1 18,12A2,2 0 0,1 16,10V5H14V3H16Z"),
            new("terminal", "Terminal", b.TabTerminal, b.TerminalMainGrid, "M20,19V7H4V19H20M20,3A2,2 0 0,1 22,5V19A2,2 0 0,1 20,21H4A2,2 0 0,1 2,19V5C2,3.89 2.9,3 4,3H20M13,17V15H18V17H13M9.58,13L5.57,9H8.4L11.7,12.3C12.09,12.69 12.09,13.33 11.7,13.72L8.42,17H5.59L9.58,13Z"),
        };
        foreach (var m in _movables) { _dockSide[m.Id] = DockSide.Bottom; AttachDrag(m.Tab, m); }
        // restore where the panels were left last time, once the window and its sidebars have their size
        Opened += async (_, _) =>
        {
            await System.Threading.Tasks.Task.Delay(600);
            _restoringDock = true;
            try
            {
                foreach (var part in HIDE.Services.SettingsService.GetString("panels.docked", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split(':');
                    if (kv.Length == 2 && Enum.TryParse<DockSide>(kv[1], out var side) && side != DockSide.Bottom) MovePanelTo(kv[0], side);
                }
            }
            finally { _restoringDock = false; UpdateTerminalDockBar(); }
        };
        // Choosing Assistant (or anything else on the right) gives the right sidebar back to its own content.
        AIBtn.Click += (_, _) => HideRightDocked();
    }

    private void AttachDrag(Button src, Movable m)
    {
        src.AddHandler(InputElement.PointerPressedEvent, (_, e) => DragPress(m, src, e), RoutingStrategies.Tunnel, handledEventsToo: true);
        src.AddHandler(InputElement.PointerMovedEvent, (_, e) => DragMove(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        src.AddHandler(InputElement.PointerReleasedEvent, (_, e) => DragRelease(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        src.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => DragEnd(), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>True while the panel still lives in the bottom panel (its tab is one of the bottom tabs).</summary>
    private bool AtBottom(string id) => !_dockSide.TryGetValue(id, out var s) || s == DockSide.Bottom;

    // ---- dragging a tab or a docked icon ----------------------------------------------------------------------------------

    private void DragPress(Movable m, Button src, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(src).Properties.IsLeftButtonPressed) return;
        _dragBtn = src; _dragItem = m; _dragFrom = e.GetPosition(this); _dragging = false; _dragTarget = null;
    }

    private void DragMove(PointerEventArgs e)
    {
        if (_dragBtn == null || _dragItem == null) return;
        var pos = e.GetPosition(this);
        if (!_dragging)
        {
            if (Math.Abs(pos.X - _dragFrom.X) + Math.Abs(pos.Y - _dragFrom.Y) < 10) return;
            _dragging = true;
            e.Pointer.Capture(_dragBtn);
            _dragBtn.Cursor = new Cursor(StandardCursorType.DragMove);
            _dragBtn.Opacity = 0.6;
        }
        var target = TargetAt(pos);
        if (target != _dragTarget) { _dragTarget = target; HighlightDrop(target); }
        e.Handled = true;
    }

    private void DragRelease(PointerReleasedEventArgs e)
    {
        if (_dragBtn == null) return;
        bool wasDragging = _dragging;
        var item = _dragItem; var target = _dragTarget;
        DragEnd();
        if (!wasDragging) return;
        e.Handled = true;    // tunnelling: keeps the tab from also counting the release as a click
        if (item != null && target is DockSide side && side != _dockSide[item.Id]) MovePanelTo(item.Id, side);
    }

    private void DragEnd()
    {
        if (_dragBtn != null) { _dragBtn.Cursor = null; _dragBtn.Opacity = 1; }
        _dragBtn = null; _dragItem = null; _dragging = false; _dragTarget = null;
        HighlightDrop(null);
    }

    /// <summary>Which side panel (if any) is under the pointer, including its activity bar.</summary>
    private DockSide? TargetAt(Point p)
    {
        bool In(Control c)
        {
            if (!c.IsVisible || c.Bounds.Width <= 0) return false;
            var tl = c.TranslatePoint(new Point(0, 0), this);
            return tl != null && new Rect(tl.Value, c.Bounds.Size).Contains(p);
        }
        if (In(LeftSidebarPart)) return DockSide.Left;
        if (In(RightSidebarPart) || In(RightActivityBorder)) return DockSide.Right;
        if (In(BottomPanelPart) || In(WorkspaceBorder)) return DockSide.Bottom;   // anywhere over the editor area sends it back
        return null;
    }

    private void HighlightDrop(DockSide? side)
    {
        var l = LeftSidebarPart.SidebarContainer; var r = RightSidebarPart.RightSidebarContainer;
        _leftBorderBackup ??= l.BorderBrush; _rightBorderBackup ??= r.BorderBrush;
        var gold = HIDE.Services.Theme.Brush("#32F18A");
        l.BorderBrush = side == DockSide.Left ? gold : _leftBorderBackup;
        r.BorderBrush = side == DockSide.Right ? gold : _rightBorderBackup;
        l.BorderThickness = side == DockSide.Left ? new Thickness(2) : new Thickness(1, 1, 1, 0);
        r.BorderThickness = side == DockSide.Right ? new Thickness(2) : new Thickness(1, 1, 1, 0);
    }

    // ---- moving a panel -----------------------------------------------------------------------------------------

    private void MovePanelTo(string id, DockSide side)
    {
        var m = _movables.FirstOrDefault(x => x.Id == id);
        if (m == null || _dockSide[id] == side) return;
        var from = _dockSide[id];
        _dockSide[id] = side;

        // pull the content out of wherever it lives now
        if (m.Content.Parent is Panel pp) pp.Children.Remove(m.Content);
        else if (m.Content.Parent is ContentControl cc) cc.Content = null;
        else if (m.Content.Parent is Decorator d) d.Child = null;
        if (_leftDocked == id) { _leftDocked = null; LeftSidebarPart.ExtensionPanelHost.Content = null; ShowLeftPanel(LeftSidebarPart.ExplorerBtn); }
        if (_rightDocked == id) HideRightDocked();
        if (_dockButtons.Remove(id, out var old)) (old.Parent as Panel)?.Children.Remove(old);

        if (side == DockSide.Bottom)
        {
            Grid.SetRow(m.Content, 1);
            BottomPanelPart.TerminalContentGrid.Children.Add(m.Content);
            m.Tab.IsVisible = true;
            m.Content.IsVisible = false;
            if (id == "terminal") UpdateSessionList();
            if (BottomPanelPart.TerminalContentGrid.Children.OfType<Control>().Count(c => c.IsVisible) == 0) ShowBottomTab(m.Content);
            if (_panelHidden) SetPanel(true, animate: true);
            SaveDock();
            return;
        }

        m.Tab.IsVisible = false;
        m.Content.IsVisible = true;
        if (id == "terminal") BottomPanelPart.TerminalMainGrid.ColumnDefinitions[3].Width = new GridLength(0);   // no room for the session list beside a sidebar-wide terminal
        var btn = new Button { Classes = { "activity" } };
        var icon = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(m.IconPath), Width = 17, Height = 17, Stretch = Stretch.Uniform, Fill = HIDE.Services.Theme.Brush("#B0B0B8") };
        btn.Content = icon;
        ToolTip.SetTip(btn, m.Title);
        var menu = new ContextMenu();
        foreach (var (label, target) in new[] { ("Move to Bottom Panel", DockSide.Bottom), ("Move to Left Sidebar", DockSide.Left), ("Move to Right Sidebar", DockSide.Right) })
        {
            if (target == side) continue;
            var mi = new MenuItem { Header = label };
            var t = target;
            mi.Click += (_, _) => MovePanelTo(id, t);
            menu.Items.Add(mi);
        }
        btn.ContextMenu = menu;
        _dockButtons[id] = btn;
        AttachDrag(btn, m);
        if (side == DockSide.Left)
        {
            btn.Click += (_, _) => ShowLeftDocked(id);
            LeftSidebarPart.LeftExtensionActivityStack.Children.Add(btn);
            ShowLeftDocked(id);
        }
        else
        {
            btn.Click += (_, _) => ShowRightDocked(id);
            RightExtensionActivityStack.Children.Add(btn);
            ShowRightDocked(id);
        }

        // nothing left at the bottom: close the panel; otherwise land on a tab that still lives there
        var stay = _movables.FirstOrDefault(x => _dockSide[x.Id] == DockSide.Bottom);
        if (stay == null) { if (!_panelHidden) SetPanel(false, animate: true); }
        else ShowBottomTab(stay.Content);
        SaveDock();
    }

    private void ShowLeftDocked(string id)
    {
        var m = _movables.First(x => x.Id == id);
        var l = LeftSidebarPart;
        EnsureLeftVisible();
        foreach (var panel in new Control[] { l.ExplorerGrid, l.SearchPanel, l.GitPanel, l.RunPanel, l.ExtensionsPanel }) panel.IsVisible = false;
        foreach (var bt in new[] { l.ExplorerBtn, l.SearchBtn, l.GitBtn, l.RunBtn, l.ExtensionsSideBtn }) bt.Tag = null;
        foreach (var c in l.LeftExtensionActivityStack.Children.OfType<Button>()) c.Tag = null;
        _dockButtons[id].Tag = "Active";
        _leftDocked = id;
        l.SidebarTitle.Text = m.Title.ToUpperInvariant();
        l.ExtensionPanelHost.Content = m.Content;
        l.ExtensionPanelHost.IsVisible = true;
    }

    private void ShowRightDocked(string id)
    {
        var m = _movables.First(x => x.Id == id);
        var r = RightSidebarPart;
        if (_rightHidden) SetRightSidebar(true, animate: true);
        foreach (var c in RightExtensionActivityStack.Children.OfType<Button>()) c.Tag = null;
        AIBtn.Tag = null;
        _dockButtons[id].Tag = "Active";
        _rightDocked = id;
        r.AssistantHeaderTitle.Text = m.Title.ToUpperInvariant();
        r.RightExtensionPanelHost.Background = HIDE.Services.Theme.Brush("#181818");
        r.RightExtensionPanelHost.Child = m.Content;
        r.RightExtensionPanelHost.IsVisible = true;
    }

    /// <summary>Gives the right sidebar back to Assistant.</summary>
    private void HideRightDocked()
    {
        if (_rightDocked == null) return;
        _rightDocked = null;
        var r = RightSidebarPart;
        r.RightExtensionPanelHost.IsVisible = false;
        r.RightExtensionPanelHost.Child = null;
        r.AssistantHeaderTitle.Text = "Assistant";
        foreach (var c in RightExtensionActivityStack.Children.OfType<Button>()) c.Tag = null;
        AIBtn.Tag = "Active";
    }
}
