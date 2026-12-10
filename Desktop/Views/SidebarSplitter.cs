using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace HIDE;

/// <summary>
/// A GridSplitter that does not resize anything itself. It reports each drag step together with where the pointer is in the window,
/// so the window can apply its own rules (minimum widths, snapping a panel shut when it is dragged too narrow, opening it again).
/// It keeps the "accent" splitter look because it presents itself as a plain GridSplitter to the styles.
/// </summary>
public sealed class SidebarSplitter : GridSplitter
{
    protected override Type StyleKeyOverride => typeof(GridSplitter);

    /// <summary>(horizontal change, vertical change, pointer position in the window) for one drag step.</summary>
    public event Action<double, double, Point>? Dragged;

    private Point _pointer;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (TopLevel.GetTopLevel(this) is { } top) _pointer = e.GetPosition(top);
    }

    protected override void OnDragDelta(VectorEventArgs e)
    {
        Dragged?.Invoke(e.Vector.X, e.Vector.Y, _pointer);
        e.Handled = true;
    }
}
