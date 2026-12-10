using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace HIDE.Views;

/// <summary>
/// Startup splash: a small borderless window with the logo, the version and a segmented XIME progress bar. It has no chrome and cannot be
/// interacted with; <see cref="SetStatus"/> lets the startup code say what it is doing.
/// </summary>
public sealed class SplashWindow : Window
{
    private readonly TextBlock _status = new() { Text = "Starting…", FontSize = 11.5, Foreground = HIDE.Services.Theme.Brush("#8A8A96"), HorizontalAlignment = HorizontalAlignment.Center };
    // Style 2 (Segments) of the shared XIME progress bar; its own percent label sits at the right end.
    private readonly XimeProgressBar _bar = new() { ProgressStyle = XimeProgressStyle.Segments, Width = TrackWidth, Maximum = 100, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private double _target, _shown;   // 0..1: where the load really is, and what the bar currently shows (it eases toward it)
    private const double TrackWidth = 260;

    public SplashWindow()
    {
        Width = 520; Height = 300;
        CanResize = false; ShowInTaskbar = false; Topmost = true;
        WindowDecorations = WindowDecorations.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // Transparent window background so the rounded corners of the content card below show the
        // desktop through them instead of a hard square edge - WindowDecorations.None alone doesn't round the window itself.
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Title = "HIDE";

        // Icon badge: dark rounded square with a soft amber glow behind it, the logo centered inside.
        var iconBadge = new Border
        {
            Width = 92, Height = 92, CornerRadius = new CornerRadius(20),
            Background = HIDE.Services.Theme.Brush("#1A1A20"),
            BorderThickness = new Thickness(1), BorderBrush = HIDE.Services.Theme.Brush("#2E2E38"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Effect = new Avalonia.Media.DropShadowEffect { Color = Color.Parse("#FFC94A"), BlurRadius = 36, OffsetX = 0, OffsetY = 0, Opacity = 0.45 },
            Child = new Image { Source = new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri("avares://HIDE/Assets/HIDE.ico"))), Width = 60, Height = 60, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };

        var title = new SvgIcon { Source = "resources/svgs/xoeris_hide.svg", Height = 34, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };

        _status.Margin = new Thickness(0, 6, 0, 26);

        var footer = new TextBlock
        {
            Text = "© 2018 - 2026 Xoeris", FontSize = 10.5, FontWeight = FontWeight.SemiBold, LetterSpacing = 0.5,
            Foreground = HIDE.Services.Theme.Brush("#4A4A56"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 20),
        };

        Content = new Border
        {
            Background = HIDE.Services.Theme.Brush("#0A0A0F"),
            BorderThickness = new Thickness(1),
            BorderBrush = HIDE.Services.Theme.Brush("#232329"),
            CornerRadius = new CornerRadius(20),
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 0,
                        Children = { iconBadge, title, _status, _bar },
                    },
                    footer,
                },
            },
        };

        _timer.Tick += (_, _) =>
        {
            _shown += (_target - _shown) * 0.18;
            if (Math.Abs(_target - _shown) < 0.002) _shown = _target;
            _bar.Value = _shown * 100;
        };
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    public void SetStatus(string text) => _status.Text = text;

    /// <summary>What is loading right now and how far along the load is (0..1).</summary>
    public void SetProgress(string text, double fraction) { _status.Text = text; _target = Math.Clamp(fraction, 0, 1); }
}
