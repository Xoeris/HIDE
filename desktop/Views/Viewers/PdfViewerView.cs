using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Docnet.Core;
using Docnet.Core.Models;
using Docnet.Core.Readers;

namespace HIDE.Views.Viewers;

/// <summary>
/// Inline PDF viewer (ported from PdfViewerView). Pages are rasterized by PDFium through Docnet.Core, one at a time and only when
/// they come near the viewport, so a 200-page document opens instantly and stays light.
/// </summary>
public sealed class PdfViewerView : UserControl, IDisposable
{
    // PDFium is not safe to call concurrently through Docnet's singleton DocLib, so every rasterization is serialized.
    private static readonly SemaphoreSlim RenderGate = new(1, 1);
    private const int RenderDpi = 150;          // against the PDF's nominal 72 DPI: legible without huge bitmaps
    private const double DisplayScale = 96.0 / RenderDpi;

    private sealed class Page
    {
        public int Number;
        public Border Frame = null!;
        public Image Picture = null!;
        public int State;                        // 0 = not started, 1 = rendering/done
        public double BaseW, BaseH;              // display size at 100% zoom
    }

    private readonly string _path;
    private readonly List<Page> _pages = new();
    private readonly StackPanel _stack = new() { Spacing = 12, Margin = new Thickness(0, 12) };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    private readonly TextBlock _status = new() { Foreground = HIDE.Services.Theme.Brush("#808080"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0) };
    private readonly TextBox _pageBox = new() { Width = 56, MinHeight = 0, Padding = new Thickness(6, 3), HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _ofText = new() { Foreground = HIDE.Services.Theme.Brush("#808080"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) };
    private double _zoom = 1.0;
    private bool _disposed;
    private int _current = 1;
    private int _pendingPage;                    // a GoToPage that arrived before the pages were laid out

    public PdfViewerView(string path)
    {
        _path = path;
        Background = HIDE.Services.Theme.Brush("#2A2A2E");

        Button Tool(string text, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 3), MinHeight = 0, Margin = new Thickness(2, 0), Classes = { "inactive" } };
            b.Click += (_, _) => click();
            return b;
        }
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6) };
        bar.Children.Add(Tool("◀", () => GoToPage(_current - 1)));
        bar.Children.Add(_pageBox);
        bar.Children.Add(_ofText);
        bar.Children.Add(Tool("▶", () => GoToPage(_current + 1)));
        bar.Children.Add(Tool("−", () => SetZoom(_zoom - 0.1)));
        bar.Children.Add(Tool("+", () => SetZoom(_zoom + 0.1)));
        bar.Children.Add(Tool("Fit width", FitWidth));
        bar.Children.Add(_status);

        _pageBox.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && int.TryParse(_pageBox.Text, out var n)) GoToPage(n);
        };

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(new Border { Background = HIDE.Services.Theme.Brush("#1F1F1F"), BorderBrush = HIDE.Services.Theme.Brush("#2B2B2B"), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar, [DockPanel.DockProperty] = Dock.Top });
        _stack.HorizontalAlignment = HorizontalAlignment.Center;
        _scroll.Content = _stack;
        _scroll.ScrollChanged += (_, _) => OnScrolled();
        root.Children.Add(_scroll);
        Content = root;

        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _status.Text = "Loading…";
        try
        {
            var sizes = await Task.Run(() =>
            {
                RenderGate.Wait();
                try
                {
                    // 1x scale just to learn each page's size, so placeholders have the right shape before rendering.
                    using IDocReader reader = DocLib.Instance.GetDocReader(_path, new PageDimensions(1.0));
                    var list = new List<(int w, int h)>();
                    for (int i = 0; i < reader.GetPageCount(); i++)
                    {
                        using var p = reader.GetPageReader(i);
                        list.Add((p.GetPageWidth(), p.GetPageHeight()));
                    }
                    return list;
                }
                finally { RenderGate.Release(); }
            });

            for (int i = 0; i < sizes.Count; i++)
            {
                var pic = new Image { Stretch = Stretch.Uniform };
                var frame = new Border
                {
                    Background = HIDE.Services.Theme.Brush("#FFFFFF"), Child = pic,
                    Width = sizes[i].w * RenderDpi / 72.0 * DisplayScale * _zoom, Height = sizes[i].h * RenderDpi / 72.0 * DisplayScale * _zoom,
                    BoxShadow = new BoxShadows(new BoxShadow { Blur = 8, Color = Color.FromArgb(120, 0, 0, 0) }),
                };
                _pages.Add(new Page { Number = i + 1, Frame = frame, Picture = pic, BaseW = sizes[i].w * RenderDpi / 72.0 * DisplayScale, BaseH = sizes[i].h * RenderDpi / 72.0 * DisplayScale });
                _stack.Children.Add(frame);
            }
            _ofText.Text = "of " + _pages.Count;
            _pageBox.Text = "1";
            _status.Text = _pages.Count == 0 ? "Empty document" : Path.GetFileName(_path);
            if (_pendingPage > 0) { GoToPage(_pendingPage); _pendingPage = 0; }
            OnScrolled();
        }
        catch (Exception ex) { _status.Text = "Could not open " + Path.GetFileName(_path) + ": " + ex.Message; }
    }

    // ---- navigation ----------------------------------------------------------------

    public int PageCount => _pages.Count;

    public void GoToPage(int number)
    {
        if (_pages.Count == 0) { _pendingPage = number; return; }
        number = Math.Clamp(number, 1, _pages.Count);
        var frame = _pages[number - 1].Frame;
        // Layout may not have run yet (opened from the Dualarity panel straight after creation).
        Dispatcher.UIThread.Post(() =>
        {
            var p = frame.TranslatePoint(new Point(0, 0), _stack);
            if (p != null) _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, p.Value.Y - 8));
            _current = number;
            _pageBox.Text = number.ToString();
            OnScrolled();
        }, DispatcherPriority.Loaded);
    }

    private void OnScrolled()
    {
        if (_pages.Count == 0) return;
        double top = _scroll.Offset.Y, bottom = top + _scroll.Viewport.Height, mid = top + _scroll.Viewport.Height / 2;
        int first = -1, last = -1, focus = _current;
        for (int i = 0; i < _pages.Count; i++)
        {
            var b = _pages[i].Frame.Bounds;
            bool near = b.Bottom > top - b.Height && b.Top < bottom + b.Height;   // one page of look-ahead each way
            if (near) { if (first < 0) first = i; last = i; }
            if (b.Top <= mid && b.Bottom >= mid) focus = i + 1;
        }
        if (first >= 0) for (int i = first; i <= last; i++) _ = RenderAsync(_pages[i]);
        if (focus != _current && !_pageBox.IsFocused) { _current = focus; _pageBox.Text = focus.ToString(); }
    }

    private void SetZoom(double z)
    {
        _zoom = Math.Clamp(z, 0.3, 3.0);
        foreach (var p in _pages) { p.Frame.Width = p.BaseW * _zoom; p.Frame.Height = p.BaseH * _zoom; }
        _status.Text = $"{Math.Round(_zoom * 100)}%";
        Dispatcher.UIThread.Post(OnScrolled, DispatcherPriority.Loaded);
    }

    private void FitWidth()
    {
        var first = _pages.FirstOrDefault()?.Picture.Source as Bitmap;
        if (first == null || _scroll.Viewport.Width <= 0) return;
        SetZoom((_scroll.Viewport.Width - 40) / (first.PixelSize.Width * DisplayScale));
    }

    // ---- rendering -----------------------------------------------------------------

    private async Task RenderAsync(Page page)
    {
        if (_disposed || Interlocked.CompareExchange(ref page.State, 1, 0) != 0) return;
        try
        {
            var (bgra, w, h) = await Task.Run(() =>
            {
                RenderGate.Wait();
                try
                {
                    if (_disposed) return (Array.Empty<byte>(), 0, 0);
                    using IDocReader reader = DocLib.Instance.GetDocReader(_path, new PageDimensions(RenderDpi / 72.0));
                    using IPageReader pr = reader.GetPageReader(page.Number - 1);
                    return (pr.GetImage(), pr.GetPageWidth(), pr.GetPageHeight());
                }
                finally { RenderGate.Release(); }
            });
            if (_disposed || w <= 0 || h <= 0 || bgra.Length == 0) return;

            var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using (var fb = bmp.Lock())
                System.Runtime.InteropServices.Marshal.Copy(bgra, 0, fb.Address, Math.Min(bgra.Length, fb.RowBytes * h));
            page.Picture.Source = bmp;
            page.BaseW = w * DisplayScale; page.BaseH = h * DisplayScale;
            page.Frame.Width = page.BaseW * _zoom;
            page.Frame.Height = page.BaseH * _zoom;
        }
        catch (Exception ex)
        {
            page.State = 0;    // a single unrenderable page should not kill the document
            _status.Text = "Some pages could not be rendered: " + ex.Message;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var p in _pages) p.Picture.Source = null;
        _pages.Clear();
        _stack.Children.Clear();
    }
}
