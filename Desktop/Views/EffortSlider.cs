using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace HIDE.Views;

/// <summary>
/// The Effort slider: a dark 24 px track with four stops and a white thumb. At the top stop (Ultra) the track comes alive - a dithered
/// pixel field that shimmers, an occasional lightning strike, and light that spills onto the track and the thumb. The field and the
/// bolt are simulated in the native core (Electric.cpp, the same kernel the WPF build used); each frame this control only steps it
/// and paints what comes back.
/// </summary>
public sealed class EffortSlider : RangeBase
{
    private const string CoreDll = "HIDEEditorElectric.dll";   // the electric effect is its own native DLL (HIDEEditorElectric.vcxproj)

    [StructLayout(LayoutKind.Sequential)] private struct ElectricPixel { public float X, Y, Size; }
    [StructLayout(LayoutKind.Sequential)] private struct ElectricStrand { public int Start, Count; public float Intensity; public int Kind; }

    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr HideElectric_Create(float w, float h, uint seed);
    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern void HideElectric_Destroy(IntPtr h);
    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern int HideElectric_GetCount(IntPtr h);
    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern int HideElectric_GetPixels(IntPtr h, [Out] ElectricPixel[] pixels, int capacity);
    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern void HideElectric_Step(IntPtr h, float dt, [Out] uint[] argb, int count);
    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern void HideElectric_GetGlow(IntPtr h, out float energy, out float centerT);
    [DllImport(CoreDll, CallingConvention = CallingConvention.Cdecl)] private static extern int HideElectric_GetBolt(IntPtr h, [Out] float[] xy, int xyCapacity, [Out] ElectricStrand[] strands, int strandCapacity, out int version);

    private const double TrackHeight = 24, ControlHeight = 52, ThumbWidth = 16, Radius = 6, Inset = 14;   // the track sits Inset px inside the control so its glow has room to fade out instead of being clipped
    private const int BoltXyCap = 256, BoltStrandCap = 16;
    private const uint Seed = 0x5EED1CE7u;

    private static readonly Color Lavender = Color.FromRgb(0x8B, 0x7B, 0xFF);
    private static readonly Color Strike = Color.FromRgb(0x6E, 0xC8, 0xFF);
    private static readonly IBrush TrackBrush = new ImmutableSolidColorBrush(Color.Parse("#333333"));
    private static readonly IBrush StopBrush = new ImmutableSolidColorBrush(Color.Parse("#666666"));
    private static readonly IBrush ThumbBrush = HIDE.Services.Theme.Brush("#FFFFFF");

    private IntPtr _electric;
    private SolidColorBrush[]? _brushes;
    private ElectricPixel[]? _layout;
    private uint[]? _argb;
    private readonly float[] _boltXy = new float[BoltXyCap * 2];
    private readonly ElectricStrand[] _strands = new ElectricStrand[BoltStrandCap];
    private int _boltCount;
    private double _strikeLight, _glowEnergy, _glowCenter = 0.85;
    private bool _unavailable, _running, _dragging;
    private readonly Stopwatch _clock = new();
    private TimeSpan _last;

    static EffortSlider()
    {
        AffectsRender<EffortSlider>(ValueProperty, MinimumProperty, MaximumProperty);
        FocusableProperty.OverrideDefaultValue<EffortSlider>(true);
    }

    public EffortSlider()
    {
        Minimum = 0; Maximum = 3; Value = 1; Height = ControlHeight; Cursor = new Cursor(StandardCursorType.Hand);
    }

    private bool Ultra => Math.Round(Value) >= Maximum;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == IsVisibleProperty) Sync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Sync(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { Stop(); base.OnDetachedFromVisualTree(e); }
    protected override Size MeasureOverride(Size availableSize) => new(double.IsInfinity(availableSize.Width) ? 160 : availableSize.Width, ControlHeight);

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Stop(); Sync();   // the field is laid out for one width, and the first size arrives after attach
    }

    // ---- lifecycle ---------------------------------------------------------------

    private void Sync()
    {
        bool want = IsEffectivelyVisible && VisualRoot != null && Ultra && !_unavailable && Bounds.Width > 2 * Inset + 20;
        if (want && !_running) Start();
        else if (!want && (_running || _electric != IntPtr.Zero)) Stop();
    }

    private void Start()
    {
        try
        {
            _electric = HideElectric_Create((float)(Bounds.Width - 2 * Inset), (float)TrackHeight, Seed);
            if (_electric == IntPtr.Zero) return;
            int count = HideElectric_GetCount(_electric);
            if (count <= 0) { Stop(); return; }
            _layout = new ElectricPixel[count];
            count = HideElectric_GetPixels(_electric, _layout, count);
            _brushes = new SolidColorBrush[count];
            for (int i = 0; i < count; i++) _brushes[i] = new SolidColorBrush(Colors.Transparent);
            _argb = new uint[count];
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _unavailable = true;   // older or missing core: the slider just stays plain
            Stop();
            return;
        }

        _running = true;
        _last = TimeSpan.Zero;
        _clock.Restart();
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
    }

    private void Stop()
    {
        _running = false;
        if (_electric != IntPtr.Zero) { try { HideElectric_Destroy(_electric); } catch { } _electric = IntPtr.Zero; }
        _brushes = null; _layout = null; _argb = null; _boltCount = 0; _strikeLight = 0; _glowEnergy = 0;
        InvalidateVisual();
    }

    private void Frame(TimeSpan timestamp)
    {
        if (!_running || _electric == IntPtr.Zero || _brushes == null || _argb == null) return;
        var now = _clock.Elapsed;
        double dt = Math.Min(0.1, (now - _last).TotalSeconds);
        _last = now;
        if (dt > 0)
        {
            try
            {
                HideElectric_Step(_electric, (float)dt, _argb, _argb.Length);
                for (int i = 0; i < _brushes.Length; i++)
                {
                    uint v = _argb[i];
                    _brushes[i].Color = Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
                }
                HideElectric_GetGlow(_electric, out float energy, out float centerT);
                _glowEnergy = energy; _glowCenter = Math.Clamp(centerT, 0, 1);
                _boltCount = HideElectric_GetBolt(_electric, _boltXy, BoltXyCap, _strands, BoltStrandCap, out _);
                double target = 0;
                for (int i = 0; i < _boltCount; i++) if (_strands[i].Kind == 0) target = Math.Max(target, _strands[i].Intensity);
                _strikeLight += (target - _strikeLight) * (1 - Math.Exp(-dt * (target > _strikeLight ? 30.0 : 5.0)));
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
            {
                _unavailable = true; Stop(); return;
            }
        }
        InvalidateVisual();
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
    }

    // ---- input -------------------------------------------------------------------

    private void SetFromX(double x)
    {
        double span = Math.Max(1, Bounds.Width - 2 * Inset - ThumbWidth);
        double t = Math.Clamp((x - Inset - ThumbWidth / 2) / span, 0, 1);
        Value = Math.Round(Minimum + t * (Maximum - Minimum));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true; e.Pointer.Capture(this); Focus(); SetFromX(e.GetPosition(this).X); e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (_dragging) SetFromX(e.GetPosition(this).X); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _dragging = false; e.Pointer.Capture(null); }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _dragging = false; }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Left or Key.Down) { Value = Math.Max(Minimum, Value - 1); e.Handled = true; }
        else if (e.Key is Key.Right or Key.Up) { Value = Math.Min(Maximum, Value + 1); e.Handled = true; }
    }

    // ---- painting ----------------------------------------------------------------

    private double StopX(double index) => ThumbWidth / 2 + index / Math.Max(1, Maximum - Minimum) * (Bounds.Width - 2 * Inset - ThumbWidth);

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width - 2 * Inset, top = (ControlHeight - TrackHeight) / 2;
        using var inset = ctx.PushTransform(Matrix.CreateTranslation(Inset, 0));
        var track = new Rect(0, top, w, TrackHeight);
        bool live = _running && _brushes != null && _layout != null;
        if (live)
        {
            // Soft light spilling out of the whole track. It fades to nothing well inside the control's padding, so it is never cut off.
            var lit = Lerp(Lavender, Strike, Math.Clamp(_strikeLight, 0, 1));
            byte a = (byte)(255 * Math.Clamp(0.18 + 0.45 * _glowEnergy, 0, 0.7));
            ctx.DrawRectangle(Brushes.Transparent, null, new RoundedRect(track, Radius),
                new BoxShadows(new BoxShadow { Blur = 12, Spread = 1, Color = Color.FromArgb(a, lit.R, lit.G, lit.B) }));
        }
        ctx.DrawRectangle(TrackBrush, null, new RoundedRect(track, Radius));
        if (live)
        {
            // The field only exists up to the thumb; whatever lies beyond it is cropped away.
            double thumbLeft = (Value - Minimum) / Math.Max(1, Maximum - Minimum) * (w - ThumbWidth);
            using (ctx.PushClip(new RoundedRect(track, Radius)))
            using (ctx.PushClip(new Rect(0, top, Math.Max(0, thumbLeft + ThumbWidth / 2), TrackHeight)))
            using (ctx.PushTransform(Matrix.CreateTranslation(0, top)))
            {
                DrawHalo(ctx, w);
                for (int i = 0; i < _brushes!.Length; i++)
                {
                    var p = _layout![i];
                    ctx.FillRectangle(_brushes[i], new Rect(p.X, p.Y, p.Size, p.Size));
                }
                DrawBolt(ctx);
            }
        }

        for (int i = (int)Minimum; i <= (int)Maximum; i++)
            ctx.DrawEllipse(StopBrush, null, new Point(StopX(i), ControlHeight / 2), 2, 2);

        double tx = (Value - Minimum) / Math.Max(1, Maximum - Minimum) * (w - ThumbWidth);
        var thumb = new Rect(tx, top, ThumbWidth, TrackHeight);
        if (live)
        {
            // Light that has travelled to this end of the track falls on the thumb.
            double reach = _glowCenter * _glowEnergy, k = Math.Clamp(_strikeLight, 0, 1);
            var tint = Lerp(Lavender, Strike, k);
            // A blurred box shadow follows the thumb's rounded corners, so the light is rounded too.
            double blur = 8 + 4 * _glowEnergy;
            ctx.DrawRectangle(Brushes.Transparent, null, new RoundedRect(thumb, Radius),
                new BoxShadows(new BoxShadow { Blur = blur, Spread = 0, Color = Color.FromArgb((byte)(255 * Math.Clamp(0.25 + 0.75 * reach, 0, 0.95)), tint.R, tint.G, tint.B) }));
        }
        ctx.DrawRectangle(ThumbBrush, null, new RoundedRect(thumb, Radius));
    }

    private void DrawHalo(DrawingContext ctx, double w)
    {
        double level = Math.Clamp(0.28 + 0.72 * _glowEnergy, 0, 1), k = Math.Clamp(_strikeLight, 0, 1);
        var c = Lerp(Lavender, Strike, k);
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(_glowCenter * w, TrackHeight / 2, RelativeUnit.Absolute),
            GradientOrigin = new RelativePoint(_glowCenter * w, TrackHeight / 2, RelativeUnit.Absolute),
            RadiusX = new RelativeScalar((0.30 + 0.22 * _glowEnergy) * w, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar((0.30 + 0.22 * _glowEnergy) * w, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xA0, c.R, c.G, c.B), 0),
                new GradientStop(Color.FromArgb(0x44, c.R, c.G, c.B), 0.45),
                new GradientStop(Color.FromArgb(0x00, c.R, c.G, c.B), 1),
            },
            Opacity = level,
        };
        ctx.DrawRectangle(brush, null, new Rect(0, 0, w, TrackHeight));
    }

    private void DrawBolt(DrawingContext ctx)
    {
        // Three stacked strokes per strand - a wide faint bloom, a narrow glow and a white hairline - read as a hot line giving off light.
        for (int layer = 0; layer < 3; layer++)
            for (int s = 0; s < _boltCount; s++)
            {
                var st = _strands[s];
                if (st.Count < 2) continue;
                double scale = st.Kind == 1 ? 0.6 : (s == 0 ? 1.0 : 0.75), a = Math.Clamp(st.Intensity, 0, 1);
                var (color, thick, alpha) = layer switch
                {
                    0 => (Color.FromRgb(0x6E, 0xC8, 0xFF), 5.0 * scale, a * 0.30),
                    1 => (Color.FromRgb(0x8C, 0xD7, 0xFF), 1.8 * scale, a * 0.9),
                    _ => (Color.FromRgb(0xF5, 0xFA, 0xFF), 0.8 * scale, a),
                };
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    int o = st.Start * 2;
                    g.BeginFigure(new Point(_boltXy[o], _boltXy[o + 1]), false);
                    for (int k = 1; k < st.Count; k++) { int q = (st.Start + k) * 2; g.LineTo(new Point(_boltXy[q], _boltXy[q + 1])); }
                    g.EndFigure(false);
                }
                ctx.DrawGeometry(null, new Pen(new SolidColorBrush(color, alpha), thick, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Miter), geo);
            }
    }

    private static Color Lerp(Color a, Color b, double t) =>
        Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
