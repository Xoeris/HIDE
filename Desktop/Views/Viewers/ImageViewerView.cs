using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using IoPath = System.IO.Path;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using SkiaSharp;

namespace HIDE.Views.Viewers;

/// <summary>
/// Inline image viewer and editor (ported from ImageViewerView). View: zoom (buttons, Ctrl+wheel, Fit, 1:1) and drag to pan.
/// Edit: rotate, flip and crop change the pixels themselves (with undo); nothing touches the file until you
/// <b>Save As…</b> a copy, or <b>Save</b> over the original after a confirmation.
/// </summary>
public sealed class ImageViewerView : UserControl, IDisposable
{
    private readonly string _path;
    private SKBitmap? _sk;
    private readonly Stack<SKBitmap> _undo = new();
    private const int MaxUndo = 10;

    private readonly Image _image = new() { Stretch = Stretch.None };
    private readonly Canvas _overlay = new() { IsHitTestVisible = true, Background = Brushes.Transparent, IsVisible = false };
    private readonly Rectangle _cropRect = new() { Stroke = HIDE.Services.Theme.Brush("#32F18A"), StrokeThickness = 1.5, StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 }, Fill = HIDE.Services.Theme.Brush("#3032F18A"), IsVisible = false };
    private readonly LayoutTransformControl _transform = new();
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    private readonly TextBlock _status = new() { Foreground = HIDE.Services.Theme.Brush("#808080"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0) };
    private readonly Button _crop, _apply, _cancel, _undoBtn, _save;
    private double _zoom = 1.0;
    private bool _fit = true, _cropping, _modified;
    private Point? _cropStart, _panStart;
    private Vector _panOffset;

    public ImageViewerView(string path)
    {
        _path = path;
        Background = HIDE.Services.Theme.Brush("#1E1E1E");

        Button Tool(string text, string tip, Action click, string cls = "inactive")
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 3), MinHeight = 0, Margin = new Thickness(2, 0), Classes = { cls } };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => click();
            return b;
        }
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6) };
        bar.Children.Add(Tool("−", "Zoom out", () => Zoom(_zoom / 1.25)));
        bar.Children.Add(Tool("+", "Zoom in", () => Zoom(_zoom * 1.25)));
        bar.Children.Add(Tool("Fit", "Fit to window", Fit));
        bar.Children.Add(Tool("1:1", "Actual size", () => Zoom(1)));
        bar.Children.Add(new Border { Width = 12 });
        bar.Children.Add(Tool("⟲", "Rotate left", () => Edit(RotateOp(270))));
        bar.Children.Add(Tool("⟳", "Rotate right", () => Edit(RotateOp(90))));
        bar.Children.Add(Tool("⇋", "Flip horizontally", () => Edit(FlipOp(true))));
        bar.Children.Add(Tool("⇅", "Flip vertically", () => Edit(FlipOp(false))));
        _crop = Tool("Crop", "Drag a rectangle on the picture, then apply", BeginCrop);
        _apply = Tool("Apply crop", "Crop to the selected rectangle", ApplyCrop, "primary");
        _cancel = Tool("Cancel", "Leave crop mode", EndCrop);
        _apply.IsVisible = _cancel.IsVisible = false;
        bar.Children.Add(_crop); bar.Children.Add(_apply); bar.Children.Add(_cancel);
        _undoBtn = Tool("Undo", "Undo the last edit", Undo);
        _undoBtn.IsEnabled = false;
        bar.Children.Add(new Border { Width = 12 });
        bar.Children.Add(_undoBtn);
        _save = Tool("Save", "Write the edits into the original file", () => _ = SaveOverAsync());
        _save.IsEnabled = false;
        bar.Children.Add(_save);
        bar.Children.Add(Tool("Save As…", "Save the edited picture as a new file", () => _ = SaveAsAsync()));
        bar.Children.Add(_status);

        // Checkerboard behind the picture so transparency is visible.
        var checker = new DrawingBrush
        {
            TileMode = TileMode.Tile, DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            Drawing = new GeometryDrawing { Brush = HIDE.Services.Theme.Brush("#2A2A2A"), Geometry = Geometry.Parse("M0,0 H8 V8 H0 Z M8,8 H16 V16 H8 Z") },
        };
        // The picture and the crop layer share one coordinate system (image pixels), so a marquee maps straight to a crop.
        var stage = new Grid { Children = { _image, _overlay } };
        _overlay.Children.Add(_cropRect);
        _transform.Child = stage;
        var host = new Grid { Background = checker, Children = { new Border { Child = _transform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } } };
        _scroll.Content = host;

        var root = new DockPanel();
        root.Children.Add(new Border { Background = HIDE.Services.Theme.Brush("#1F1F1F"), BorderBrush = HIDE.Services.Theme.Brush("#2B2B2B"), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar, [DockPanel.DockProperty] = Dock.Top });
        root.Children.Add(_scroll);
        Content = root;

        _scroll.PointerWheelChanged += (_, e) =>
        {
            if ((e.KeyModifiers & KeyModifiers.Control) == 0) return;
            Zoom(e.Delta.Y > 0 ? _zoom * 1.1 : _zoom / 1.1);
            e.Handled = true;
        };
        _scroll.PointerPressed += (_, e) => { if (!_cropping) { _panStart = e.GetPosition(this); _panOffset = _scroll.Offset; } };
        _scroll.PointerMoved += (_, e) =>
        {
            if (_cropping || _panStart is not { } s || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            var d = e.GetPosition(this) - s;
            _scroll.Offset = new Vector(Math.Max(0, _panOffset.X - d.X), Math.Max(0, _panOffset.Y - d.Y));
        };
        _scroll.AddHandler(InputElement.PointerReleasedEvent, (_, _) => _panStart = null, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _scroll.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => _panStart = null, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _overlay.PointerPressed += (_, e) =>
        {
            if (!_cropping || _sk == null) return;
            _cropStart = Clamp(e.GetPosition(_overlay));
            Canvas.SetLeft(_cropRect, _cropStart.Value.X); Canvas.SetTop(_cropRect, _cropStart.Value.Y);
            _cropRect.Width = 0; _cropRect.Height = 0; _cropRect.IsVisible = true;
            e.Pointer.Capture(_overlay); e.Handled = true;
        };
        _overlay.PointerMoved += (_, e) =>
        {
            if (_cropStart is not { } s) return;
            var p = Clamp(e.GetPosition(_overlay));
            Canvas.SetLeft(_cropRect, Math.Min(p.X, s.X)); Canvas.SetTop(_cropRect, Math.Min(p.Y, s.Y));
            _cropRect.Width = Math.Abs(p.X - s.X); _cropRect.Height = Math.Abs(p.Y - s.Y);
        };
        _overlay.PointerReleased += (_, e) => { _cropStart = null; e.Pointer.Capture(null); };
        _overlay.PointerCaptureLost += (_, _) => _cropStart = null;
        SizeChanged += (_, _) => { if (_fit) Fit(); };

        Load();
    }

    private Point Clamp(Point p) => _sk == null ? p : new Point(Math.Clamp(p.X, 0, _sk.Width), Math.Clamp(p.Y, 0, _sk.Height));

    // ---- loading / display ---------------------------------------------------------

    private void Load()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("Unsupported image format.");
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var bmp = new SKBitmap(info);
            if (codec.GetPixels(info, bmp.GetPixels()) != SKCodecResult.Success) throw new InvalidDataException("The image could not be decoded.");
            _sk?.Dispose(); _sk = bmp;
            foreach (var u in _undo) u.Dispose();
            _undo.Clear(); _modified = false; _undoBtn.IsEnabled = false; _save.IsEnabled = false;
            Show();
            Fit();
        }
        catch (Exception ex) { _status.Text = "Could not open " + System.IO.Path.GetFileName(_path) + ": " + ex.Message; }
    }

    private void Show()
    {
        if (_sk == null) return;
        var wb = new WriteableBitmap(new PixelSize(_sk.Width, _sk.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = wb.Lock())
        {
            IntPtr src = _sk.GetPixels();
            int rows = _sk.Height, srcStride = _sk.RowBytes, dstStride = fb.RowBytes, copy = Math.Min(srcStride, dstStride);
            var line = new byte[copy];
            for (int y = 0; y < rows; y++)
            {
                Marshal.Copy(src + y * srcStride, line, 0, copy);
                Marshal.Copy(line, 0, fb.Address + y * dstStride, copy);
            }
        }
        _image.Source = wb;
        _image.Width = _sk.Width; _image.Height = _sk.Height;
        _overlay.Width = _sk.Width; _overlay.Height = _sk.Height;
        long size = File.Exists(_path) ? new FileInfo(_path).Length : 0;
        _status.Text = $"{System.IO.Path.GetFileName(_path)} · {_sk.Width}×{_sk.Height}" + (size > 0 ? " · " + (size < 1048576 ? (size / 1024.0).ToString("0.#") + " KB" : (size / 1048576.0).ToString("0.##") + " MB") : "") + (_modified ? " · edited" : "");
    }

    private void Zoom(double z) { _fit = false; _zoom = Math.Clamp(z, 0.05, 16); ApplyZoom(); }

    private void Fit()
    {
        if (_sk == null || _scroll.Viewport.Width <= 0) { _fit = true; return; }
        _zoom = Math.Min(1.0, Math.Min((_scroll.Viewport.Width - 24) / _sk.Width, (_scroll.Viewport.Height - 24) / _sk.Height));   // fit never enlarges past 100%
        _fit = true;
        ApplyZoom();
    }

    private void ApplyZoom() => _transform.LayoutTransform = new ScaleTransform(_zoom, _zoom);

    // ---- editing -------------------------------------------------------------------

    private void Edit(Func<SKBitmap, SKBitmap> op)
    {
        if (_sk == null) return;
        EndCrop();
        var next = op(_sk);
        _undo.Push(_sk);
        while (_undo.Count > MaxUndo) { var arr = _undo.ToArray(); Array.Reverse(arr); arr[0].Dispose(); _undo.Clear(); for (int i = 1; i < arr.Length; i++) _undo.Push(arr[i]); }
        _sk = next; _modified = true;
        _undoBtn.IsEnabled = true; _save.IsEnabled = true;
        Show();
        if (_fit) Fit();
    }

    private static Func<SKBitmap, SKBitmap> RotateOp(int degrees) => src =>
    {
        bool swap = degrees % 180 != 0;
        var dst = new SKBitmap(new SKImageInfo(swap ? src.Height : src.Width, swap ? src.Width : src.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(dst.Width / 2f, dst.Height / 2f);
        canvas.RotateDegrees(degrees);
        canvas.Translate(-src.Width / 2f, -src.Height / 2f);
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    };

    private static Func<SKBitmap, SKBitmap> FlipOp(bool horizontal) => src =>
    {
        var dst = new SKBitmap(src.Info);
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        if (horizontal) { canvas.Translate(src.Width, 0); canvas.Scale(-1, 1); } else { canvas.Translate(0, src.Height); canvas.Scale(1, -1); }
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    };

    private void BeginCrop()
    {
        _cropping = true;
        _overlay.IsVisible = true; _cropRect.IsVisible = false;
        _crop.IsVisible = false; _apply.IsVisible = _cancel.IsVisible = true;
        _status.Text = "Drag a rectangle on the picture, then choose Apply crop.";
    }

    private void EndCrop()
    {
        if (!_cropping) return;
        _cropping = false;
        _overlay.IsVisible = false; _cropRect.IsVisible = false;
        _crop.IsVisible = true; _apply.IsVisible = _cancel.IsVisible = false;
        Show();
    }

    private void ApplyCrop()
    {
        if (_sk == null || !_cropRect.IsVisible || _cropRect.Width < 2 || _cropRect.Height < 2) { EndCrop(); return; }
        var r = new SKRectI((int)Math.Round(Canvas.GetLeft(_cropRect)), (int)Math.Round(Canvas.GetTop(_cropRect)),
                            (int)Math.Round(Canvas.GetLeft(_cropRect) + _cropRect.Width), (int)Math.Round(Canvas.GetTop(_cropRect) + _cropRect.Height));
        r.Intersect(new SKRectI(0, 0, _sk.Width, _sk.Height));
        if (r.Width < 1 || r.Height < 1) { EndCrop(); return; }
        Edit(src =>
        {
            var dst = new SKBitmap(new SKImageInfo(r.Width, r.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(dst);
            canvas.DrawBitmap(src, r, new SKRect(0, 0, r.Width, r.Height));
            return dst;
        });
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        _sk?.Dispose();
        _sk = _undo.Pop();
        _modified = _undo.Count > 0;
        _undoBtn.IsEnabled = _undo.Count > 0; _save.IsEnabled = _modified;
        EndCrop();
        Show();
        if (_fit) Fit();
    }

    // ---- saving --------------------------------------------------------------------

    private static SKEncodedImageFormat? FormatFor(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => SKEncodedImageFormat.Png,
        ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
        ".webp" => SKEncodedImageFormat.Webp,
        _ => null,
    };

    private void WriteTo(string path, SKEncodedImageFormat format)
    {
        using var image = SKImage.FromBitmap(_sk!);
        using var data = image.Encode(format, 92);
        if (data == null) throw new IOException("The image could not be encoded.");
        // Write to a temp file first so a failure never leaves a half-written picture behind.
        string tmp = path + ".hide-tmp";
        using (var fs = File.Create(tmp)) data.SaveTo(fs);
        File.Move(tmp, path, true);
    }

    private async Task SaveAsAsync()
    {
        if (_sk == null || TopLevel.GetTopLevel(this) is not { } top) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save image as", DefaultExtension = "png", SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(_path) + "-edited",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("PNG") { Patterns = new[] { "*.png" } },
                new FilePickerFileType("JPEG") { Patterns = new[] { "*.jpg", "*.jpeg" } },
                new FilePickerFileType("WebP") { Patterns = new[] { "*.webp" } },
            },
        });
        if (file?.TryGetLocalPath() is not { } target) return;
        var fmt = FormatFor(target) ?? SKEncodedImageFormat.Png;
        try { WriteTo(target, fmt); _status.Text = "Saved " + System.IO.Path.GetFileName(target); }
        catch (Exception ex) { _status.Text = "Save failed: " + ex.Message; }
    }

    private async Task SaveOverAsync()
    {
        if (_sk == null || !_modified) return;
        var fmt = FormatFor(_path);
        if (fmt == null) { _status.Text = "This format cannot be written back. Use Save As… to save a PNG, JPEG or WebP copy."; return; }
        if (!await ViewerDialogs.ConfirmAsync(this, $"Replace {System.IO.Path.GetFileName(_path)} with the edited picture? This cannot be undone.", "Replace")) return;
        try
        {
            WriteTo(_path, fmt.Value);
            Load();       // show what is really on disk and clear the edit state
            _status.Text = "Saved " + System.IO.Path.GetFileName(_path);
        }
        catch (Exception ex) { _status.Text = "Save failed: " + ex.Message; }
    }

    // ---- menu access (Medialux) ----
    public void ZoomIn() => Zoom(_zoom * 1.25);
    public void ZoomOut() => Zoom(_zoom / 1.25);
    public void FitToWindow() => Fit();
    public void ActualSize() => Zoom(1);
    public void RotateLeft() => Edit(RotateOp(270));
    public void RotateRight() => Edit(RotateOp(90));
    public void FlipHorizontal() => Edit(FlipOp(true));
    public void FlipVertical() => Edit(FlipOp(false));
    public void StartCrop() => BeginCrop();
    public Task ExportAsAsync() => SaveAsAsync();

    public void Dispose()
    {
        _image.Source = null;
        _sk?.Dispose(); _sk = null;
        foreach (var u in _undo) u.Dispose();
        _undo.Clear();
    }
}
