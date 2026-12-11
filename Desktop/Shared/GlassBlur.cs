using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Xoeris.Shared;

/// <summary>
/// The Xoeris blur style: menus, popups, tooltips and dialogs show the window behind them, blurred, under a tint of their own
/// colour. Avalonia has no backdrop filter, so this is a picture of the window taken when the popup opens.
/// It comes in two materials, <see cref="Style"/>: Crystal (the default: clear and vivid) and Glass (frosted and darker).
/// Adding this file to a project is enough for menus, popups, tooltips and dialog windows. A dialog drawn inside a window
/// gets <c>Classes="glass-layer"</c> on the layer that dims the window: the card in it becomes glass each time it shows.
/// </summary>
internal static class GlassBlur
{
    public const string Crystal = "crystal", Glass = "glass";

    private const double Spill = 48; // keeps the blurred picture's soft edges outside the glass

    private const string Layer = "glass-layer";

    /// <summary>The plain colour a surface had before it became glass, so it can be frosted again.</summary>
    private static readonly ConditionalWeakTable<Control, object> Colours = new();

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
        Visual.IsVisibleProperty.Changed.AddClassHandler<Control>((control, e) => { if (e.NewValue is true) Opened(control); });
        Control.LoadedEvent.AddClassHandler<PopupRoot>((popup, _) => Later(() =>
        {
            if (popup.ParentTopLevel is { } owner) Frost(popup, owner, () => Offset(popup, owner));
        }));
        Control.LoadedEvent.AddClassHandler<OverlayPopupHost>((host, _) => Later(() => Apply(host)));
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
                && (Colours.TryGetValue(b, out _) || b.Background is ISolidColorBrush { Color.A: >= 0x80 }));
            if (card is not null) Apply(card);
        });
    }

    /// <summary>Turns a panel that floats inside a window into glass.</summary>
    public static void Apply(Control panel)
    {
        if (TopLevel.GetTopLevel(panel) is not { } top) return;
        Frost(panel, top, () => panel.TranslatePoint(default, top) ?? default);
    }

    private static void Later(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Loaded);

    private static Point Offset(TopLevel popup, TopLevel owner)
    {
        var a = popup.PointToScreen(default);
        var b = owner.PointToScreen(default);
        return new Point((a.X - b.X) / owner.RenderScaling, (a.Y - b.Y) / owner.RenderScaling);
    }

    private static void Frost(Control floating, TopLevel owner, Func<Point> position)
    {
        try
        {
            var surface = Surface(floating);
            if (surface is null) return;
            var (control, colour, set) = surface.Value;
            var size = control.Bounds.Size;
            var at = position() + (control.TranslatePoint(default, floating) ?? default);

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
            set(new ImageBrush(Compose(window, new Rect(at, size), under, colour)) { Stretch = Stretch.Fill });
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[glass] {e.Message}"); // the popup keeps its plain colour
        }
    }

    /// <summary>The part of the window under <paramref name="area"/>, blurred, with the tint on top.</summary>
    private static Bitmap Compose(Bitmap window, Rect area, Color under, Color colour)
    {
        var wide = new Size(area.Width + Spill * 2, area.Height + Spill * 2);
        var behind = new Canvas { Width = wide.Width, Height = wide.Height, Background = new SolidColorBrush(under) };
        var picture = new Image { Source = window, Width = window.Size.Width, Height = window.Size.Height, Stretch = Stretch.Fill };
        Canvas.SetLeft(picture, Spill - area.X);
        Canvas.SetTop(picture, Spill - area.Y);
        behind.Children.Add(picture);
        var crystal = Style == Crystal;
        behind.Effect = new BlurEffect { Radius = crystal ? 22 : 36 };
        behind.Measure(wide);
        behind.Arrange(new Rect(wide));
        using var blurred = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(wide.Width), (int)Math.Ceiling(wide.Height)));
        blurred.Render(behind);

        using var vivid = crystal ? Crystallize(blurred) : null;
        var result = new RenderTargetBitmap(new PixelSize(Math.Max(1, (int)Math.Ceiling(area.Width)), Math.Max(1, (int)Math.Ceiling(area.Height))));
        using var draw = result.CreateDrawingContext();
        var whole = new Rect(result.Size);
        draw.DrawImage((Bitmap?)vivid ?? blurred, new Rect(Spill, Spill, area.Width, area.Height), whole);
        // Glass lays most of the panel's colour over the picture; Crystal only enough to read the text on it.
        draw.FillRectangle(new SolidColorBrush(Color.FromArgb(Math.Min(colour.A, crystal ? (byte)0x80 : (byte)0xB8), colour.R, colour.G, colour.B)), whole);
        if (crystal)
            draw.FillRectangle(new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromArgb(0x16, 0xF0, 0xF7, 0xFF), 0), new GradientStop(Color.FromArgb(0x03, 0xF0, 0xF7, 0xFF), 1) },
            }, whole);
        return result;
    }

    /// <summary>The Crystal material of the Voltrix compositor: colours boosted by 1.32 and near-white areas darkened.</summary>
    private static Bitmap Crystallize(Bitmap source)
    {
        var size = source.PixelSize;
        var stride = size.Width * 4;
        var pixels = new byte[stride * size.Height];
        var buffer = Marshal.AllocHGlobal(pixels.Length);
        try
        {
            source.CopyPixels(new PixelRect(size), buffer, pixels.Length, stride);
            Marshal.Copy(buffer, pixels, 0, pixels.Length);
            var red = source.Format == PixelFormat.Rgba8888 ? 0 : 2;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                double r = pixels[i + red], g = pixels[i + 1], b = pixels[i + 2 - red];
                var luma = 0.299 * r + 0.587 * g + 0.114 * b;
                var t = Math.Clamp((luma / 255 - 0.55) / 0.40, 0, 1);
                var dim = 1 - 0.62 * t * t * (3 - 2 * t);
                byte Tone(double c) => (byte)Math.Clamp((luma + (c - luma) * 1.32) * dim, 0, 255);
                pixels[i + red] = Tone(r);
                pixels[i + 1] = Tone(g);
                pixels[i + 2 - red] = Tone(b);
            }
            Marshal.Copy(pixels, 0, buffer, pixels.Length);
            return new Bitmap(source.Format ?? PixelFormat.Bgra8888, AlphaFormat.Premul, buffer, size, source.Dpi, stride);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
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
            if (Colours.TryGetValue(control, out var kept)) return (control, (Color)kept, set);
            var current = control switch { Border x => x.Background, Panel x => x.Background, ContentPresenter x => x.Background, _ => null };
            if (current is not ISolidColorBrush { Color.A: >= 0x80 } solid) continue;
            Colours.AddOrUpdate(control, solid.Color);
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
