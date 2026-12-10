using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace HIDE.Views;

/// <summary>
/// Avalonia only recomputes ":pointerover" and ":pressed" when the pointer moves. A control that is hidden (a dismissed banner, a
/// closed popup or menu) while the mouse rests on it keeps that state, so its hover highlight is still on the next time it appears.
/// This clears both states on everything inside a subtree that is hidden or closed; the next mouse move sets them again where they belong.
/// </summary>
internal static class HoverReset
{
    public static void Install()
    {
        Visual.IsVisibleProperty.Changed.AddClassHandler<Visual>((v, e) => { if (e.NewValue is false) Clear(v); });
        Popup.IsOpenProperty.Changed.AddClassHandler<Popup>((p, e) => { if (e.NewValue is false && p.Child is Visual c) Clear(c); });
    }

    private static void Clear(Visual root)
    {
        Reset(root);
        foreach (var d in root.GetVisualDescendants()) Reset(d);
    }

    private static void Reset(Visual v)
    {
        if (v is StyledElement { Classes: IPseudoClasses pc })
        {
            pc.Set(":pointerover", false);
            pc.Set(":pressed", false);
        }
    }
}
