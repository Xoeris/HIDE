using System;
using System.Linq;
using Avalonia.Controls;

namespace HIDE.Views;

public partial class IDEWindow
{
    /// <summary>HIDE-Lite (`HIDE --lite`): the same IDE window reduced to the code editor. No side panels, terminal, AI,
    /// language servers, indexing, tray or session restore.</summary>
    public static bool IsLite { get; } = Environment.GetCommandLineArgs().Skip(1).Contains("--lite");

    private void ApplyLiteLayout()
    {
        Title = "HIDE-Lite";
        TitleBarPart.TitleBarLogoIcon.Source = "avares://HIDE/resources/svgs/xoeris_hide_lite.svg";
        EditorWorkspacePart.WelcomeLogo.Source = ImageAssets.WelcomeLiteLogo();
        EditorWorkspacePart.WelcomeAiShortcuts.IsVisible = false;
        // The editor covers every side column (not only hiding the panels), so shortcuts and saved layouts cannot bring them back.
        Grid.SetColumn(WorkspaceBorder, 0);
        Grid.SetColumnSpan(WorkspaceBorder, ((Grid)WorkspaceBorder.Parent!).ColumnDefinitions.Count);
        WorkspaceBorder.ZIndex = 10;
        for (var i = 1; i < WorkspaceGrid.RowDefinitions.Count; i++)
        {
            WorkspaceGrid.RowDefinitions[i].MinHeight = 0;
            WorkspaceGrid.RowDefinitions[i].MaxHeight = 0;
        }
        foreach (var panel in new Control[] { LeftSidebarPart, LeftSidebarSplitter, RightSidebarSplitter, RightSidebarPart, RightActivityBorder, TerminalSplitter, BottomPanelPart })
            panel.IsVisible = false;

        var t = TitleBarPart;
        foreach (var item in t.TitleBarMenuRoot.Items.OfType<MenuItem>())
            item.IsVisible = item == t.MenuFileItem || item == t.MenuEditItem;
        foreach (var control in new Control[] { t.SidebarToggleBtn, t.TerminalToggleBtn, t.RightSidebarToggleBtn, t.CommandPaletteBtn, t.AccountToggleBtn, StatusBranchText })
            control.IsVisible = false;
    }
}
