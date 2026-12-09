using System;
using Avalonia;
using Avalonia.Controls;

namespace HIDE.Views.IDE;

public partial class TitleBarView : UserControl
{
    public TitleBarView()
    {
        InitializeComponent();
        ApplyPlatformCaptionLayout();
    }

    /// <summary>
    /// Where the OS puts the window buttons decides the layout. Windows and Linux get Avalonia's drawn minimize/maximize/close on
    /// the right, over the reserved <c>CaptionButtonsSpace</c> strip. macOS keeps its native traffic lights at the top-left, so the
    /// right strip goes away (the toggles and search move to the edge) and the logo steps right to clear the lights.
    /// </summary>
    private void ApplyPlatformCaptionLayout()
    {
        if (!OperatingSystem.IsMacOS()) return;
        CaptionButtonsSpace.IsVisible = false;
        TitleBarLogoStack.Margin = new Thickness(MacTrafficLightsWidth, 0, 10, 0);
    }

    /// <summary>Width the three macOS traffic lights take from the window's left edge, plus a small gap before the logo.</summary>
    private const double MacTrafficLightsWidth = 78;
}
