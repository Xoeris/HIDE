using System;
using Avalonia.Controls;
using Avalonia.Threading;

namespace HIDE.Views;

/// <summary>
/// The drifting colour glows behind the panels (APEX style). The blobs are radial gradients that already fade to transparent, so no blur
/// effect is needed; without one, moving them is a cheap re-composite instead of five full-window blur passes per frame.
/// </summary>
public partial class IDEWindow
{
    private DispatcherTimer? _blobTimer;
    private double _blobT;

    private void InitBlobAnimation()
    {
        var b1 = this.FindControl<Control>("Blob1"); var b2 = this.FindControl<Control>("Blob2"); var b3 = this.FindControl<Control>("Blob3");
        var b4 = this.FindControl<Control>("Blob4"); var b5 = this.FindControl<Control>("Blob5");
        if (b1 == null || b2 == null || b3 == null || b4 == null || b5 == null) return;
        // Lite mode keeps the glows where the layout put them: moving them re-composites the whole window 20 times a
        // second, which on a board without a GPU driver is software rendering of every pixel.
        if (HIDE.Services.PerformanceMode.IsLite) return;

        _blobTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _blobTimer.Tick += (_, _) =>
        {
            if (WindowState == WindowState.Minimized || !IsVisible) return;
            _blobT += 0.02;   // the WPF step per 66 ms tick, scaled to this interval

            Canvas.SetLeft(b1, -100 + Math.Sin(_blobT * 0.7) * 400 + Math.Cos(_blobT * 0.4) * 200);
            Canvas.SetTop(b1, -100 + Math.Cos(_blobT * 0.6) * 300 + Math.Sin(_blobT * 0.3) * 150);
            Canvas.SetLeft(b2, 600 + Math.Sin(_blobT * 0.5 + 2) * 350);
            Canvas.SetTop(b2, 100 + Math.Cos(_blobT * 0.8 + 1) * 400);
            Canvas.SetLeft(b3, 100 + Math.Cos(_blobT * 0.6 + 4) * 500);
            Canvas.SetTop(b3, 300 + Math.Sin(_blobT * 0.7 + 3) * 250);
            Canvas.SetLeft(b4, 500 + Math.Sin(_blobT * 0.4 + 5) * 450 + Math.Cos(_blobT * 0.2 + 1) * 200);
            Canvas.SetTop(b4, -50 + Math.Cos(_blobT * 0.5 + 6) * 250);
            Canvas.SetLeft(b5, 300 + Math.Cos(_blobT * 0.8 + 7) * 400);
            Canvas.SetTop(b5, 200 + Math.Sin(_blobT * 0.4 + 8) * 350 + Math.Cos(_blobT * 0.5) * 150);
        };
        _blobTimer.Start();
    }
}
