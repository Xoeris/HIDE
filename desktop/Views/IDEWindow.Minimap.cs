using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using HIDE.Editor;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Breadcrumbs above the editor, plus the minimap and the custom scroll bar beside it (ported from IDEWindow.EditorTabs.Breadcrumbs /
/// Minimap). The native editor draws the minimap image itself; this code only hosts it and maps clicks and scrolling.
/// </summary>
public partial class IDEWindow
{
    // The minimap is drawn at 3 px per text line; the editor lines are about 19.5 px tall.
    private const double MinimapScale = 3.0 / 19.5;

    private WriteableBitmap? _mmBitmap;
    private DispatcherTimer? _mmTimer;
    private double _mmOffset, _mmMax;
    private bool _mmDragging;

    private double RenderScale => (this as TopLevel).RenderScaling;

    private void InitMinimap()
    {
        var w = EditorWorkspacePart;
        w.MinimapBorder.SizeChanged += (_, _) => ScheduleMinimapRender();
        w.MinimapCanvas.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(w.MinimapCanvas).Properties.IsLeftButtonPressed) return;
            _mmDragging = true; e.Pointer.Capture(w.MinimapCanvas);
            ScrollFromMinimap(e.GetPosition(w.MinimapCanvas).Y);
        };
        w.MinimapCanvas.PointerMoved += (_, e) => { if (_mmDragging) ScrollFromMinimap(e.GetPosition(w.MinimapCanvas).Y); };
        w.MinimapCanvas.PointerReleased += (_, e) => { _mmDragging = false; e.Pointer.Capture(null); };
        w.MinimapCanvas.PointerCaptureLost += (_, _) => _mmDragging = false;
        w.MinimapBorder.PointerWheelChanged += (_, e) => { ScrollBy(-e.Delta.Y); e.Handled = true; };
        w.EditorScrollBarBorder.PointerWheelChanged += (_, e) => { ScrollBy(-e.Delta.Y); e.Handled = true; };
        w.EditorScrollBarCanvas.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(w.EditorScrollBarCanvas).Properties.IsLeftButtonPressed) return;
            e.Pointer.Capture(w.EditorScrollBarCanvas);   // keeps following the drag when the pointer leaves the thin bar
            ScrollFromScrollbar(e.GetPosition(w.EditorScrollBarCanvas).Y);
        };
        w.EditorScrollBarCanvas.PointerReleased += (_, e) => e.Pointer.Capture(null);
        w.EditorScrollBarCanvas.PointerMoved += (_, e) => { if (e.GetCurrentPoint(w.EditorScrollBarCanvas).Properties.IsLeftButtonPressed) ScrollFromScrollbar(e.GetPosition(w.EditorScrollBarCanvas).Y); };
        ApplyMinimapVisibility();
        HIDE.Services.SettingsService.Changed += k => { if (k == "editor.minimap.enabled") Dispatcher.UIThread.Post(ApplyMinimapVisibility); };
    }

    private void ApplyMinimapVisibility()
    {
        var w = EditorWorkspacePart;
        bool on = HIDE.Services.SettingsService.GetBool("editor.minimap.enabled", true);
        w.MinimapBorder.IsVisible = on;
        if (w.MinimapBorder.Parent is Grid g && g.ColumnDefinitions.Count >= 2) g.ColumnDefinitions[1].Width = new GridLength(on ? 60 : 0);
        if (on) ScheduleMinimapRender();
    }

    /// <summary>Called when the primary editor is attached: follow its scrolling and text.</summary>
    private void WireMinimap(IEditorSurface surface)
    {
        if (surface is not NativeEditorHost native) return;
        native.ScrollChanged += (offset, max) => { _mmOffset = offset; _mmMax = max; UpdateMinimapViewport(); UpdateScrollbarThumb(); };
        native.TextChanged += ScheduleMinimapRender;
        native.SizeChanged += (_, _) => ScheduleMinimapRender();
    }

    private void ScheduleMinimapRender()
    {
        _mmTimer ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(80) };
        _mmTimer.Tick -= OnMinimapTimer;
        _mmTimer.Tick += OnMinimapTimer;
        _mmTimer.Stop();
        _mmTimer.Start();
    }

    private void OnMinimapTimer(object? s, EventArgs e) { _mmTimer!.Stop(); RenderMinimapNow(); }

    private void RenderMinimapNow()
    {
        var w = EditorWorkspacePart;
        if (_editor is not NativeEditorHost host || !w.MinimapBorder.IsVisible || !host.IsNative) return;
        double rs = RenderScale;
        int pw = (int)(w.MinimapCanvas.Bounds.Width * rs);
        if (pw <= 0) pw = (int)(60 * rs);
        double viewportPx = host.Bounds.Height * rs;
        _mmMax = host.ScrollMax; _mmOffset = host.ScrollOffset;
        int ph = (int)Math.Clamp((_mmMax + viewportPx) * MinimapScale, 1, 16000);

        if (_mmBitmap == null || _mmBitmap.PixelSize.Width != pw || _mmBitmap.PixelSize.Height != ph)
        {
            _mmBitmap = new WriteableBitmap(new PixelSize(pw, ph), new Vector(96 * rs, 96 * rs), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            w.MinimapImage.Source = _mmBitmap;
            host.ResizeMinimap(pw, ph);
        }
        using (var fb = _mmBitmap.Lock()) host.RenderMinimap(fb.Address, pw, ph);
        w.MinimapImage.InvalidateVisual();
        UpdateMinimapViewport();
        UpdateScrollbarThumb();
    }

    private void UpdateMinimapViewport()
    {
        var w = EditorWorkspacePart;
        if (_editor is not NativeEditorHost host) return;
        double rs = RenderScale, viewport = host.Bounds.Height;
        double content = _mmMax / rs + viewport;
        if (content <= 0) return;
        double mmContent = content * MinimapScale, mmViewport = viewport * MinimapScale;
        double offset = _mmOffset / rs;
        w.MinimapViewport.Height = mmViewport;
        double thumbTop = offset / content * mmContent;
        double canvasH = w.MinimapCanvas.Bounds.Height;
        double shift = 0;
        if (mmContent > canvasH && _mmMax > 0) shift = -(_mmOffset / _mmMax) * (mmContent - canvasH);   // the image scrolls with the editor
        Canvas.SetTop(w.MinimapImage, shift);
        Canvas.SetTop(w.MinimapViewport, shift + thumbTop);
    }

    private void UpdateScrollbarThumb()
    {
        var w = EditorWorkspacePart;
        if (_editor is not NativeEditorHost host) return;
        double track = w.EditorScrollBarCanvas.Bounds.Height, rs = RenderScale, viewport = host.Bounds.Height;
        double content = _mmMax / rs + viewport;
        if (track <= 0 || content <= 0) return;
        double thumb = Math.Max(24, Math.Min(track, viewport / content * track));
        w.EditorScrollThumb.Height = thumb;
        Canvas.SetTop(w.EditorScrollThumb, (_mmMax > 0 ? Math.Clamp(_mmOffset / _mmMax, 0, 1) : 0) * Math.Max(0, track - thumb));
    }

    private void ScrollFromMinimap(double y)
    {
        var w = EditorWorkspacePart;
        if (_editor is not NativeEditorHost host) return;
        double rs = RenderScale, viewport = host.Bounds.Height;
        double content = _mmMax / rs + viewport, mmContent = content * MinimapScale, canvasH = w.MinimapCanvas.Bounds.Height;
        double shift = mmContent > canvasH && _mmMax > 0 ? -(_mmOffset / _mmMax) * (mmContent - canvasH) : 0;
        double docY = (y - shift) / MinimapScale;
        host.SetScrollOffset(Math.Clamp((docY - viewport / 2) * rs, 0, Math.Max(0, _mmMax)));
    }

    private void ScrollFromScrollbar(double y)
    {
        if (_editor is not NativeEditorHost host) return;
        double track = EditorWorkspacePart.EditorScrollBarCanvas.Bounds.Height;
        if (track > 0) host.SetScrollOffset(Math.Clamp(y / track, 0, 1) * _mmMax);
    }

    private void ScrollBy(double wheelDelta)
    {
        if (_editor is NativeEditorHost host) host.SetScrollOffset(Math.Clamp(_mmOffset + wheelDelta * 60 * RenderScale, 0, Math.Max(0, _mmMax)));
    }

    // ---- breadcrumbs ---------------------------------------------------------------

    private void UpdateBreadcrumbs()
    {
        var panel = EditorWorkspacePart.BreadcrumbsPanel;
        panel.Children.Clear();
        var doc = _activeDoc;
        bool show = doc != null && !doc.IsDualarityTab && !string.IsNullOrEmpty(doc.FilePath);
        EditorWorkspacePart.TopAreaPanel.IsVisible = show;
        if (!show) return;

        string file = doc!.FilePath;
        var segments = new List<(string Name, string Path, bool IsFile)>();
        if (_workspacePath != null && file.StartsWith(_workspacePath, StringComparison.OrdinalIgnoreCase))
        {
            string root = _workspacePath.TrimEnd('\\', '/');
            segments.Add((Path.GetFileName(root) is { Length: > 0 } n ? n : root, root, false));
            string cur = root;
            var parts = Path.GetRelativePath(root, file).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) { cur = Path.Combine(cur, parts[i]); segments.Add((parts[i], cur, i == parts.Length - 1)); }
        }
        else
        {
            string cur = "";
            var parts = file.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                cur = cur.Length == 0 ? parts[i] + Path.DirectorySeparatorChar : Path.Combine(cur, parts[i]);
                segments.Add((parts[i], cur, i == parts.Length - 1));
            }
        }

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (seg.IsFile)
                stack.Children.Add(new Avalonia.Controls.Shapes.Path { Data = ExplorerIcons.FileOutline, Fill = ExplorerIcons.GetFileBrush(seg.Name), Width = 12, Height = 12, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(new TextBlock { Text = seg.Name, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.Parse(seg.IsFile ? "#CCCCCC" : "#969696")) });
            var item = new Border { Child = stack, Padding = new Thickness(3, 2), Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent, CornerRadius = new CornerRadius(3) };
            string target = seg.Path;
            item.PointerPressed += (_, _) => RevealBreadcrumb(target);
            item.PointerEntered += (_, _) => item.Background = HIDE.Services.Theme.Brush("#26FFFFFF");
            item.PointerExited += (_, _) => item.Background = Brushes.Transparent;
            panel.Children.Add(item);
            if (i < segments.Count - 1)
                panel.Children.Add(new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M 0 0 L 3.5 3.5 L 0 7"), Stroke = HIDE.Services.Theme.Brush("#646464"), StrokeThickness = 1, Margin = new Thickness(4, 0), VerticalAlignment = VerticalAlignment.Center });
        }
    }

    /// <summary>Clicking a breadcrumb selects it in the Explorer when it is in the tree, otherwise shows it in the OS file manager.</summary>
    private void RevealBreadcrumb(string path)
    {
        var node = FindNodeByPath(path);
        if (node != null)
        {
            ShowLeftPanel(LeftSidebarPart.ExplorerBtn);
            EnsureLeftVisible();
            LeftSidebarPart.FileExplorer.SelectedItem = node;
            return;
        }
        try { if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\""); else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\""); } catch { }
    }
}
