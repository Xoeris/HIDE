using Avalonia.Controls;

namespace HIDE.Views.IDE;

public partial class LeftSidebarView : UserControl
{
    public LeftSidebarView() => InitializeComponent();

    /// <summary>The activity-bar column of this view's own grid. Voltrix mode widens it (with the outer column) to hold the task panel.</summary>
    public ColumnDefinition InnerLeftActivityCol => LeftSidebarRootGrid.ColumnDefinitions[0];
}
