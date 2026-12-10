using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HIDE
{
    /// <summary>
    /// WPF draws a (0,0)->(1,1) gradient in unit space and then stretches it, so on a non-square
    /// box the colour bands are skewed (t = x/2W + y/2H). Avalonia measures the gradient in real
    /// space, which looks different. This reproduces the WPF geometry for the PanelGradientBrush.
    /// </summary>
    public static class PanelGradient
    {
        public static readonly AttachedProperty<bool> EnabledProperty =
            AvaloniaProperty.RegisterAttached<Border, bool>("Enabled", typeof(PanelGradient));

        public static bool GetEnabled(Border b) => b.GetValue(EnabledProperty);
        public static void SetEnabled(Border b, bool v) => b.SetValue(EnabledProperty, v);

        static PanelGradient()
        {
            EnabledProperty.Changed.AddClassHandler<Border>((b, e) =>
            {
                if (e.NewValue is true)
                {
                    b.SizeChanged += (_, _) => Apply(b);
                    // a theme switch rebuilds the gradient with the other variant's colours
                    void Retheme() { b.BorderBrush = null; Apply(b); }
                    b.AttachedToVisualTree += (_, _) => HIDE.Services.Theme.Changed += Retheme;
                    b.DetachedFromVisualTree += (_, _) => HIDE.Services.Theme.Changed -= Retheme;
                    Apply(b);
                }
            });
        }

        private static void Apply(Border b)
        {
            double w = b.Bounds.Width, h = b.Bounds.Height;
            if (w <= 0 || h <= 0) return;

            double a = 1.0 / (2 * w), c = 1.0 / (2 * h);
            double n = a * a + c * c;
            var end = new Point(a / n, c / n);

            // A resize (or a column animation) calls this every frame: reuse the brush and only move its end point.
            if (b.BorderBrush is LinearGradientBrush existing && existing.GradientStops.Count == 5)
            {
                if (existing.EndPoint.Point != end) existing.EndPoint = new RelativePoint(end, RelativeUnit.Absolute);
                return;
            }

            b.BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
                EndPoint = new RelativePoint(end, RelativeUnit.Absolute),
                GradientStops =
                {
                    new GradientStop(HIDE.Services.Theme.Resolve(Color.Parse("#FFC94A")), 0.0),
                    new GradientStop(HIDE.Services.Theme.Resolve(Color.Parse("#FFB020")), 0.08),
                    new GradientStop(HIDE.Services.Theme.Resolve(Color.Parse("#3A3A4A")), 0.45),
                    new GradientStop(HIDE.Services.Theme.Resolve(Color.Parse("#1E1E2A")), 0.8),
                    new GradientStop(HIDE.Services.Theme.Resolve(Color.Parse("#1E1E2A")), 1.0),
                }
            };
        }
    }
}
