using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Controls.Templates;
using Avalonia.Media.Transformation;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Xoeris.Shared;

/// <summary>
/// The Xoeris blur style: menus, popups, tooltips and dialogs show the window behind them, blurred, under a tint of their own
/// colour. Avalonia has no backdrop filter, so this is a picture of the window taken when the popup opens.
/// It comes in two materials, <see cref="Style"/>, the same as the Voltrix compositor's: Crystal (the default: clear and
/// vivid, with a bevelled edge that bends the backdrop and a bright rim) and Glass (flat, frosted and darker).
/// Adding this file to a project is enough for menus, popups, tooltips and dialog windows. A dialog drawn inside a window
/// gets <c>Classes="glass-layer"</c> on the layer that dims the window: the card in it becomes glass each time it shows.
/// </summary>
internal static class GlassBlur
{
    public const string Crystal = "crystal", Glass = "glass";

    private const double Spill = 64; // keeps the blurred picture's soft edges outside the glass, and feeds the bevel
    private const double CrystalCorner = 16; // the bevel needs a round corner to follow, as on Voltrix's panels

    private const string Layer = "glass-layer";

    /// <summary>What a surface looked like before it became glass, so it can be frosted again.</summary>
    private sealed record Plain(Color Colour, CornerRadius Corner, IBrush? Edge);

    private static readonly ConditionalWeakTable<Control, Plain> Plains = new();

    /// <summary>The app's own choice, or else the Voltrix panel material, or else Crystal.</summary>
    public static string Style
    {
        get => Read(OwnFile) ?? Read(Path.Combine(Config, "voltrix", "blur-style.json")) ?? Crystal;
        set
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(OwnFile)!);
                File.WriteAllText(OwnFile, value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[glass] {e.Message}");
            }
        }
    }

    private static string Config => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);

    // A Hub and its editor are one app, so they share the choice.
    private static string OwnFile => Path.Combine(Config, "xoeris", "blur-style",
        (Assembly.GetEntryAssembly()?.GetName().Name ?? "app").Replace("Hub", ""));

    private static string? Read(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var text = File.ReadAllText(file);
            return text.Contains(Glass) ? Glass : text.Contains(Crystal) ? Crystal : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The Crystal / Glass choice, for an app's settings page.</summary>
    public static ComboBox Picker()
    {
        var box = new ComboBox { ItemsSource = new[] { "Crystal", "Glass" }, SelectedIndex = Style == Glass ? 1 : 0, MinWidth = 140 };
        box.SelectionChanged += (_, _) => Style = box.SelectedIndex == 1 ? Glass : Crystal;
        return box;
    }

    /// <summary>The same choice as a submenu, for an app without a settings page.</summary>
    public static MenuItem Menu()
    {
        var crystal = new MenuItem { Header = "Crystal", ToggleType = MenuItemToggleType.Radio };
        var glass = new MenuItem { Header = "Glass", ToggleType = MenuItemToggleType.Radio };
        var menu = new MenuItem { Header = "Blur Style", ItemsSource = new[] { crystal, glass } };
        crystal.Click += (_, _) => Style = Crystal;
        glass.Click += (_, _) => Style = Glass;
        menu.SubmenuOpened += (_, _) => (Style == Glass ? glass : crystal).IsChecked = true;
        return menu;
    }

    [ModuleInitializer]
    internal static void Install()
    {
        Control.LoadedEvent.AddClassHandler<Control>((control, _) => Opened(control), handledEventsToo: true);
        Visual.IsVisibleProperty.Changed.AddClassHandler<Control>((control, e) => { if (e.NewValue is true) Opened(control); else if (e.NewValue is false) Left(control); });
        // The popup is gone the moment it closes, so what it looked like is left behind to fade out; see Ghost.
        Popup.IsOpenProperty.Changed.AddClassHandler<Popup>((popup, e) => { if (e.NewValue is false) Left(popup); });
        // A popup stays invisible until it is glass, and then pops in; see Pop.
        Control.LoadedEvent.AddClassHandler<PopupRoot>((popup, _) => { popup.Opacity = 0; Later(() =>
        {
            if (popup.ParentTopLevel is not { } owner) { popup.Opacity = 1; return; }
            // A submenu hangs off another popup, but what shows through it is the window under them all.
            var window = owner;
            while (window is PopupRoot { ParentTopLevel: { } above }) window = above;
            Frost(popup, window, () =>
            {
                var at = Offset(popup, owner);
                for (var parent = owner; parent is PopupRoot { ParentTopLevel: { } next } inner; parent = next) at += Offset(inner, next);
                return at;
            });
        }); });
        Control.LoadedEvent.AddClassHandler<OverlayPopupHost>((host, _) => { host.Opacity = 0; Later(() => Apply(host)); });
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Later(() =>
        {
            if (window.Owner is not Window owner) return;
            // Wayland does not say where a window is, so a dialog is taken to be centred on its owner.
            Frost(window, owner, () => new Point((owner.Bounds.Width - window.Bounds.Width) / 2, (owner.Bounds.Height - window.Bounds.Height) / 2));
        }));
    }

    private static void Opened(Control layer)
    {
        if (!layer.Classes.Contains(Layer)) return;
        Later(() =>
        {
            if (!layer.IsEffectivelyVisible || layer.Bounds.Width < 1) return;
            var card = Breadth(layer).OfType<Border>().FirstOrDefault(b => b.Bounds.Width > 0 && b.Bounds.Width < layer.Bounds.Width
                && (Plains.TryGetValue(b, out _) || b.Background is ISolidColorBrush { Color.A: >= 0x80 }));
            if (card is null) return;
            Apply(card);
            // Once it has popped in, keep a picture of the layer for its exit.
            DispatcherTimer.RunOnce(() => Remember(layer), TimeSpan.FromMilliseconds(500));
        });
    }

    /// <summary>
    /// What a hovered menu item or list entry looks like on glass: the soft, rounded, neutral lift the Voltrix shell panels
    /// use, in place of each app's own flat highlight.
    /// </summary>
    private static void Hover(Control popup)
    {
        var lift = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        var radius = new CornerRadius(8);
        void Add(Func<Selector?, Selector> pick)
        {
            popup.Styles.Add(new Style(pick) { Setters = { new Setter(Border.BackgroundProperty, lift), new Setter(Border.CornerRadiusProperty, radius) } });
        }
        foreach (var state in new[] { ":selected", ":pointerover", ":pressed" })
        {
            Add(x => x.OfType<MenuItem>().Class(state).Template().OfType<Border>().Name("PART_LayoutRoot"));
            Add(x => x.OfType<ComboBoxItem>().Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"));
        }
        popup.Styles.Add(new Style(x => x.OfType<MenuItem>()) { Setters = { new Setter(Control.MarginProperty, new Thickness(4, 1)) } });
    }

    private sealed record Placement(TopLevel Owner, Point Origin);
    private static readonly ConditionalWeakTable<Control, Placement> Placed = new();
    private static readonly ConditionalWeakTable<Control, Control> Hosts = new(); // what a popup shows -> the window it is shown in
    private static readonly ConditionalWeakTable<Control, RenderTargetBitmap> Shots = new();
    private static readonly ConditionalWeakTable<Control, Placement> Gone = new(); // popups that have closed

    /// <summary>A closed popup cannot be drawn any more, so an open one is photographed now and then to have it ready.</summary>
    private static void Watch(Control host)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (Gone.TryGetValue(host, out _)) { timer.Stop(); return; }
            Remember(host);
        };
        DispatcherTimer.RunOnce(() => { if (!Gone.TryGetValue(host, out _)) { Remember(host); timer.Start(); } }, TimeSpan.FromMilliseconds(450));
    }

    private static RenderTargetBitmap? Shoot(Control control)
    {
        var scale = TopLevel.GetTopLevel(control)?.RenderScaling ?? 1;
        var w = (int)Math.Ceiling(control.Bounds.Width * scale);
        var h = (int)Math.Ceiling(control.Bounds.Height * scale);
        if (w < 1 || h < 1) return null;
        var shot = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96 * scale, 96 * scale));
        shot.Render(control);
        return shot;
    }

    private static void Remember(Control layer)
    {
        try
        {
            if (!layer.IsEffectivelyVisible) return;
            if (Shoot(layer) is { } shot) { Shots.Remove(layer); Shots.Add(layer, shot); }
        }
        catch (Exception e) { Console.Error.WriteLine($"[glass] {e.Message}"); }
    }

    /// <summary>A popup or an in-window dialog has just closed: let a picture of it fade away where it was.</summary>
    private static void Left(Control closed)
    {
        try
        {
            if (closed is Popup popup)
            {
                if (popup.Child is null || !Hosts.TryGetValue(popup.Child, out var host) || !Placed.TryGetValue(host, out var at) || host.Opacity < 1) return;
                Gone.Remove(host); Gone.Add(host, at);
                if (Shots.TryGetValue(host, out var shot)) { Shots.Remove(host); Ghost(shot, at.Origin, host.Bounds.Size, at.Owner, true); }
            }
            else if (closed.Classes.Contains(Layer) && Shots.TryGetValue(closed, out var shot) && TopLevel.GetTopLevel(closed) is { } top)
            {
                Shots.Remove(closed);
                Ghost(shot, closed.TranslatePoint(default, top) ?? default, closed.Bounds.Size, top, false);
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"[glass] {e.Message}"); }
    }

    /// <summary>Shows a picture over the window and fades it out (a popup also shrinks back the way it grew).</summary>
    private static void Ghost(RenderTargetBitmap shot, Point at, Size size, TopLevel owner, bool shrink)
    {
        if (OverlayLayer.GetOverlayLayer(owner) is not { } layer) { shot.Dispose(); return; }
        var image = new Image
        {
            Source = shot, Width = size.Width, Height = size.Height, Stretch = Stretch.Fill, IsHitTestVisible = false,
            RenderTransformOrigin = shrink ? new RelativePoint(0, 0, RelativeUnit.Relative) : RelativePoint.Center,
            RenderTransform = TransformOperations.Parse("scale(1)"),
            Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(130), Easing = new CubicEaseOut() },
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = new CubicEaseOut() },
            },
        };
        Canvas.SetLeft(image, at.X);
        Canvas.SetTop(image, at.Y);
        layer.Children.Add(image);
        DispatcherTimer.RunOnce(() =>
        {
            image.Opacity = 0;
            image.RenderTransform = TransformOperations.Parse(shrink ? "scale(0.94)" : "scale(0.98)");
            DispatcherTimer.RunOnce(() => { layer.Children.Remove(image); shot.Dispose(); }, TimeSpan.FromMilliseconds(260));
        }, TimeSpan.FromMilliseconds(16));
    }

    /// <summary>Turns a panel that floats inside a window into glass.</summary>
    public static void Apply(Control panel)
    {
        if (TopLevel.GetTopLevel(panel) is not { } top) return;
        Frost(panel, top, () => panel.TranslatePoint(default, top) ?? default);
    }

    private static void Later(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Loaded);

    /// <summary>Where a popup sits in the picture of the window it belongs to.</summary>
    private static Point Offset(PopupRoot popup, TopLevel owner)
    {
        if (Wayland(popup) is { } asked)
        {
            var at = asked - owner.Bounds.Position; // a window's own frame is part of its surface but not of its picture
            // The compositor does not say if it moved the popup. A window filling the screen shows when it had to.
            if (owner is Window { WindowState: WindowState.Maximized or WindowState.FullScreen })
                at = new Point(Math.Clamp(at.X, 0, Math.Max(0, owner.Bounds.Width - popup.Bounds.Width)),
                    Math.Clamp(at.Y, 0, Math.Max(0, owner.Bounds.Height - popup.Bounds.Height)));
            return at;
        }
        var a = popup.PointToScreen(default);
        var b = owner.PointToScreen(default);
        return new Point((a.X - b.X) / owner.RenderScaling, (a.Y - b.Y) / owner.RenderScaling);
    }

    /// <summary>
    /// Wayland never tells an app where its popups are (PointToScreen says 0,0), so this works the place out from what the
    /// popup asked the compositor for. Avalonia keeps that request private; null on other platforms.
    /// </summary>
    private static Point? Wayland(PopupRoot popup)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        object? platform = null;
        for (var type = popup.GetType(); type is not null && platform is null; type = type.BaseType)
            platform = type.GetProperty("PlatformImpl", any)?.GetValue(popup);
        var request = platform?.GetType().GetField("_lastPositioner", any)?.GetValue(platform);
        if (request is null) return null;
        object? Get(string name) => request.GetType().GetProperty(name)?.GetValue(request);
        if (Get("AnchorRect") is not Rect anchor || Get("Size") is not Size size || Get("Offset") is not Point offset) return null;
        var from = Get("Anchor")?.ToString() ?? "";
        var towards = Get("Gravity")?.ToString() ?? "";
        var x = from.Contains("Left") ? anchor.Left : from.Contains("Right") ? anchor.Right : anchor.Center.X;
        var y = from.Contains("Top") ? anchor.Top : from.Contains("Bottom") ? anchor.Bottom : anchor.Center.Y;
        x -= towards.Contains("Left") ? size.Width : towards.Contains("Right") ? 0 : size.Width / 2;
        y -= towards.Contains("Top") ? size.Height : towards.Contains("Bottom") ? 0 : size.Height / 2;
        return new Point(x, y) + offset;
    }

    private static void Frost(Control floating, TopLevel owner, Func<Point> position)
    {
        var hidden = floating is PopupRoot or OverlayPopupHost;
        var popped = false;
        try
        {
            var surface = Surface(floating);
            if (surface is null) return;
            var (control, colour, set) = surface.Value;
            var size = control.Bounds.Size;
            var origin = position();
            var at = origin + (control.TranslatePoint(default, floating) ?? default);
            if (hidden)
            {
                Placed.Remove(floating); Placed.Add(floating, new Placement(owner, origin));
                if ((floating as ContentControl)?.Content is Control shown) { Hosts.Remove(shown); Hosts.Add(shown, floating); }
            }

            var width = (int)Math.Ceiling(owner.Bounds.Width);
            var height = (int)Math.Ceiling(owner.Bounds.Height);
            if (width < 1 || height < 1) return;
            using var window = new RenderTargetBitmap(new PixelSize(width, height));
            var opacity = floating.Opacity;
            var inside = floating.GetVisualAncestors().Contains(owner);
            if (inside) floating.Opacity = 0; // or the panel would be in its own picture
            window.Render(owner);
            if (inside) floating.Opacity = opacity;

            var back = (owner as TemplatedControl)?.Background as ISolidColorBrush;
            var under = back is { Color.A: 255 } ? back.Color : Color.FromRgb(colour.R, colour.G, colour.B);
            var crystal = Style == Crystal;
            var corner = Shape(control, floating is Window, crystal);
            set(new ImageBrush(Compose(window, new Rect(at, size), under, colour, crystal, corner)) { Stretch = Stretch.Fill });
            popped = true;
            if (hidden) Hover(floating);
            Pop(control, floating, hidden);
            if (hidden) Watch(floating);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[glass] {e.Message}"); // the popup keeps its plain colour
        }
        finally
        {
            if (hidden && !popped) floating.Opacity = 1;
        }
    }

    /// <summary>
    /// Menus, popups and cards pop in: they grow from a little smaller with no overshoot (a popup cannot draw past its own edge) while fading in, as the
    /// popups of the Voltrix shell do. A dialog window only fades, because a window cannot be scaled.
    /// </summary>
    private static void Pop(Control surface, Control floating, bool hidden)
    {
        var final = surface.Opacity;
        if (surface is Window || surface.Transitions is { Count: > 0 })
        {
            if (hidden) floating.Opacity = 1;
            return;
        }
        var popup = floating is PopupRoot or OverlayPopupHost;
        surface.RenderTransformOrigin = popup ? new RelativePoint(0, 0, RelativeUnit.Relative) : RelativePoint.Center;
        surface.Opacity = 0;
        if (hidden) floating.Opacity = 1;
        surface.RenderTransform = TransformOperations.Parse("scale(0.94)");
        surface.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(150), Easing = new CubicEaseOut() },
            new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new CubicEaseOut() },
        };
        DispatcherTimer.RunOnce(() =>
        {
            surface.Opacity = final;
            surface.RenderTransform = TransformOperations.Parse("scale(1)");
            DispatcherTimer.RunOnce(() => { surface.Transitions = null; surface.RenderTransform = null; }, TimeSpan.FromMilliseconds(400));
        }, TimeSpan.FromMilliseconds(30));
    }

    /// <summary>Rounds the surface for Crystal and drops its flat outline, which would hide the rim; puts them back for Glass.</summary>
    private static double Shape(Control control, bool window, bool crystal)
    {
        if (control is not Border border || !Plains.TryGetValue(control, out var plain)) return 0;
        var round = crystal && !window;
        border.CornerRadius = round ? new CornerRadius(Math.Max(plain.Corner.TopLeft, CrystalCorner)) : plain.Corner;
        border.BorderBrush = crystal ? Brushes.Transparent : plain.Edge;
        return border.CornerRadius.TopLeft;
    }

    /// <summary>The part of the window under <paramref name="area"/>, blurred, in the chosen material.</summary>
    private static Bitmap Compose(Bitmap window, Rect area, Color under, Color colour, bool crystal, double corner)
    {
        var wide = new Size(area.Width + Spill * 2, area.Height + Spill * 2);
        var behind = new Canvas { Width = wide.Width, Height = wide.Height, Background = new SolidColorBrush(under) };
        var picture = new Image { Source = window, Width = window.Size.Width, Height = window.Size.Height, Stretch = Stretch.Fill };
        Canvas.SetLeft(picture, Spill - area.X);
        Canvas.SetTop(picture, Spill - area.Y);
        behind.Children.Add(picture);
        behind.Effect = new BlurEffect { Radius = crystal ? 22 : 36 };
        behind.Measure(wide);
        behind.Arrange(new Rect(wide));
        using var blurred = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(wide.Width), (int)Math.Ceiling(wide.Height)));
        blurred.Render(behind);

        var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(area.Width)), Math.Max(1, (int)Math.Ceiling(area.Height)));
        if (crystal) return Bevel(blurred, size, corner, colour);
        var result = new RenderTargetBitmap(size);
        using var draw = result.CreateDrawingContext();
        var whole = new Rect(result.Size);
        draw.DrawImage(blurred, new Rect(Spill, Spill, area.Width, area.Height), whole);
        draw.FillRectangle(new SolidColorBrush(Color.FromArgb(Math.Min(colour.A, (byte)0xB8), colour.R, colour.G, colour.B)), whole);
        return result;
    }

    /// <summary>
    /// The Crystal material, a port of the shader in the Voltrix compositor (Compositor/src/gpu_blur.rs): a convex bevel
    /// that bends the blurred backdrop, splitting its colours a little, with boosted saturation, a sheen from the top and a
    /// thin rim lit from the top left and the bottom right.
    /// </summary>
    private static Bitmap Bevel(Bitmap backdrop, PixelSize size, double corner, Color colour)
    {
        var wide = backdrop.PixelSize;
        var source = new byte[wide.Width * 4 * wide.Height];
        var read = Marshal.AllocHGlobal(source.Length);
        try
        {
            backdrop.CopyPixels(new PixelRect(wide), read, source.Length, wide.Width * 4);
            Marshal.Copy(read, source, 0, source.Length);
        }
        finally
        {
            Marshal.FreeHGlobal(read);
        }
        var red = backdrop.Format == PixelFormat.Rgba8888 ? 0 : 2;
        var blue = 2 - red;

        double Sample(double x, double y, int channel) =>
            source[(Math.Clamp((int)(y + Spill), 0, wide.Height - 1) * wide.Width + Math.Clamp((int)(x + Spill), 0, wide.Width - 1)) * 4 + channel] / 255.0;

        double width = size.Width, height = size.Height, halfW = width / 2, halfH = height / 2;
        var radius = Math.Min(corner, Math.Min(halfW, halfH));
        var bezel = Math.Clamp(Math.Min(width, height) * 0.20, 14, 26);
        var tint = Math.Min(colour.A, (byte)0x4C) / 255.0; // just enough of the panel's own colour to read text on it
        var pixels = new byte[size.Width * 4 * size.Height];
        for (var y = 0; y < size.Height; y++)
        for (var x = 0; x < size.Width; x++)
        {
            double px = x + 0.5, py = y + 0.5, dx = px - halfW, dy = py - halfH;
            double qx = Math.Abs(dx) - (halfW - radius), qy = Math.Abs(dy) - (halfH - radius);
            double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0), outside = Math.Sqrt(ox * ox + oy * oy);
            var distance = outside + Math.Min(Math.Max(qx, qy), 0) - radius;
            double nx, ny;
            if (outside > 0) (nx, ny) = (ox * Math.Sign(dx) / outside, oy * Math.Sign(dy) / outside);
            else (nx, ny) = qx > qy ? ((double)Math.Sign(dx), 0.0) : (0.0, (double)Math.Sign(dy));
            var d = Math.Max(-distance, 0);
            var u = 1 - Math.Clamp(d / bezel, 0, 1);
            var u2 = u * u;
            var bend = u2 / (1 - 0.62 * u2) * 0.62 * bezel * 1.85;

            var r = Sample(px + nx * bend * 0.84, py + ny * bend * 0.84, red);
            var g = Sample(px + nx * bend, py + ny * bend, 1);
            var b = Sample(px + nx * bend * 1.18, py + ny * bend * 1.18, blue);
            var luma = 0.299 * r + 0.587 * g + 0.114 * b;
            var sheen = 0.032 + (0.006 - 0.032) * Math.Clamp(py / height, 0, 1);
            var bright = Math.Clamp((luma - 0.55) / 0.40, 0, 1);
            var dim = 1 - 0.62 * bright * bright * (3 - 2 * bright);
            var dip = 1 - 0.030 * Math.Exp(-Math.Pow(d - bezel * 0.52, 2) / (bezel * bezel * 0.09));

            var key = Math.Max(-0.58 * nx - 0.81 * ny, 0);
            var rim = Math.Max(0.58 * nx + 0.81 * ny, 0);
            var lip = Math.Exp(-Math.Pow(d - 1, 2) / 0.85);
            var caustic = Math.Exp(-Math.Pow(d - 3.2, 2) / 3.5);
            var curve = u2 * Math.Sqrt(u);
            var light = (lip * (0.18 + 0.68 * key * key + 0.44 * rim * rim)
                         + caustic * (0.06 + 0.14 * key + 0.08 * rim)
                         + curve * (0.08 + 0.14 * key + 0.09 * rim)) * 0.55;

            byte Tone(double c, double sky, byte own)
            {
                c = luma + (c - luma) * 1.32;
                c = (c + (sky - c) * 0.045 + sheen) * dim * (1 - tint) + own / 255.0 * tint;
                return (byte)Math.Round(Math.Clamp(c * dip + light * sky, 0, 1) * 255);
            }
            var i = (y * size.Width + x) * 4;
            pixels[i + red] = Tone(r, 0.94, colour.R);
            pixels[i + 1] = Tone(g, 0.97, colour.G);
            pixels[i + blue] = Tone(b, 1.0, colour.B);
            pixels[i + 3] = 255;
        }
        var write = Marshal.AllocHGlobal(pixels.Length);
        try
        {
            Marshal.Copy(pixels, 0, write, pixels.Length);
            return new Bitmap(backdrop.Format ?? PixelFormat.Bgra8888, AlphaFormat.Premul, write, size, new Vector(96, 96), size.Width * 4);
        }
        finally
        {
            Marshal.FreeHGlobal(write);
        }
    }

    /// <summary>The outermost control that paints the floating panel's background.</summary>
    private static (Control, Color, Action<IBrush>)? Surface(Control floating)
    {
        // A window that paints itself does it through its own Background; a see-through one has a card inside.
        if (floating is Window { Background: ISolidColorBrush own } window && own.Color.A >= 0x80)
            return (window, own.Color, brush => window.Background = brush);
        var whole = floating.Bounds.Width * floating.Bounds.Height;
        foreach (var visual in new[] { (Visual)floating }.Concat(Breadth(floating)))
        {
            if (visual is not Control { Name: not "PART_TransparencyFallback" } control || control.Bounds.Width * control.Bounds.Height < whole * 0.6) continue;
            Action<IBrush>? set = control switch
            {
                Border border => brush => border.Background = brush,
                Panel panel => brush => panel.Background = brush,
                ContentPresenter presenter => brush => presenter.Background = brush,
                _ => null,
            };
            if (set is null) continue;
            if (Plains.TryGetValue(control, out var kept)) return (control, kept.Colour, set);
            var current = control switch { Border x => x.Background, Panel x => x.Background, ContentPresenter x => x.Background, _ => null };
            if (current is not ISolidColorBrush { Color.A: >= 0x80 } solid) continue;
            Plains.AddOrUpdate(control, new Plain(solid.Color, (control as Border)?.CornerRadius ?? default, (control as Border)?.BorderBrush));
            return (control, solid.Color, set);
        }
        return null;
    }

    private static System.Collections.Generic.IEnumerable<Visual> Breadth(Visual root)
    {
        var queue = new System.Collections.Generic.Queue<Visual>(root.GetVisualChildren());
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            yield return next;
            foreach (var child in next.GetVisualChildren()) queue.Enqueue(child);
        }
    }
}
