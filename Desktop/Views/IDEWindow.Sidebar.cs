using System.Linq;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace HIDE.Views;

/// <summary>Left sidebar panel switching (ported from IDEWindow.Sidebar.Panels / Activation).</summary>
public partial class IDEWindow
{
    private void InitSidebar()
    {
        var l = LeftSidebarPart;
        l.ExplorerBtn.Click += (_, _) => ShowLeftPanel(l.ExplorerBtn);
        l.SearchBtn.Click += (_, _) => ShowLeftPanel(l.SearchBtn);
        l.GitBtn.Click += (_, _) => ShowLeftPanel(l.GitBtn);
        l.RunBtn.Click += (_, _) => ShowLeftPanel(l.RunBtn);
        l.ExtensionsSideBtn.Click += (_, _) => ShowLeftPanel(l.ExtensionsSideBtn);

        // Section headers toggle their chevron when the row (not just the arrow) is clicked.
        Wire(l.OpenEditorsHeader, l.OpenEditorsChevron);
        Wire(l.EmptyStateHeader, l.EmptyStateChevron);
        Wire(l.WorkspaceHeader, l.WorkspaceChevron);
        Wire(l.OutlineHeader, l.OutlineChevron);
        Wire(l.TimelineHeader, l.TimelineChevron);
    }

    private static void Wire(Control header, ToggleButton chevron)
    {
        header.PointerPressed += (_, e) =>
        {
            if (e.Source is Avalonia.Visual v && (v is Button || v.FindAncestorOfType<Button>() != null || v is ToggleButton || v.FindAncestorOfType<ToggleButton>() != null)) return;
            chevron.IsChecked = !chevron.IsChecked;
        };
    }

    private void ShowLeftPanel(Button active)
    {
        var l = LeftSidebarPart;
        var map = new List<(Button btn, Control panel, string title)>
        {
            (l.ExplorerBtn, l.ExplorerGrid, "EXPLORER"),
            (l.SearchBtn, l.SearchPanel, "SEARCH"),
            (l.GitBtn, l.GitPanel, "SOURCE CONTROL"),
            (l.RunBtn, l.RunPanel, "RUN AND DEBUG"),
            (l.ExtensionsSideBtn, l.ExtensionsPanel, "EXTENSIONS"),
        };
        l.ExtensionPanelHost.IsVisible = false;
        foreach (var c in l.LeftExtensionActivityStack.Children.OfType<Button>()) c.Tag = null;
        foreach (var (btn, panel, title) in map)
        {
            bool on = ReferenceEquals(btn, active);
            panel.IsVisible = on;
            btn.Tag = on ? "Active" : null;
            if (on) l.SidebarTitle.Text = title;
        }
        // Voltrix mode shows the same choice on the mini rail above the docked Explorer.
        l.VoltrixRailExplorerBtn.Tag = ReferenceEquals(active, l.ExplorerBtn) ? "Active" : null;
        l.VoltrixRailSearchBtn.Tag = ReferenceEquals(active, l.SearchBtn) ? "Active" : null;
        l.VoltrixRailGitBtn.Tag = ReferenceEquals(active, l.GitBtn) ? "Active" : null;
        l.VoltrixRailRunBtn.Tag = ReferenceEquals(active, l.RunBtn) ? "Active" : null;
        l.VoltrixRailExtensionsBtn.Tag = ReferenceEquals(active, l.ExtensionsSideBtn) ? "Active" : null;
    }
}
