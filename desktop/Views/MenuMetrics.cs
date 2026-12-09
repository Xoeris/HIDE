using System;
using Avalonia.Controls;

namespace HIDE.Views;

/// <summary>Height available to a menu popup below the title bar, so a long menu scrolls instead of being pushed up over the window edge.</summary>
public static class MenuMetrics
{
    public static double MaxHeight { get; private set; } = 600;

    public static void Track(Window w)
    {
        void Update()
        {
            var screen = w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary;
            if (screen == null) return;
            double scale = screen.Scaling;
            double below = (screen.WorkingArea.Bottom - w.Position.Y) / scale - 48;
            MaxHeight = Math.Max(200, Math.Min(below, screen.WorkingArea.Height / scale - 60));
        }
        w.Opened += (_, _) => Update();
        w.PositionChanged += (_, _) => Update();
    }
}
