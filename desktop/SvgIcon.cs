using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using TextElement = Avalonia.Controls.Documents.TextElement;

namespace HIDE
{
    public enum SvgStretchMode
    {
        UniformVisualBounds,
        RawViewBox
    }

    public class SvgIcon : Viewbox
    {
        public static readonly StyledProperty<string?> SourceProperty =
            AvaloniaProperty.Register<SvgIcon, string?>(nameof(Source));

        public static readonly StyledProperty<double?> StrokeThicknessOverrideProperty =
            AvaloniaProperty.Register<SvgIcon, double?>(nameof(StrokeThicknessOverride));

        public static readonly StyledProperty<SvgStretchMode> StretchModeProperty =
            AvaloniaProperty.Register<SvgIcon, SvgStretchMode>(
                nameof(StretchMode), SvgStretchMode.UniformVisualBounds);

        // Inherits from the templated parent (button/menu item) so icons follow hover/active colors.
        public static readonly StyledProperty<IBrush?> ForegroundProperty =
            TextElement.ForegroundProperty.AddOwner<SvgIcon>();

        public IBrush? Foreground
        {
            get => GetValue(ForegroundProperty);
            set => SetValue(ForegroundProperty, value);
        }

        public string? Source
        {
            get => GetValue(SourceProperty);
            set => SetValue(SourceProperty, value);
        }

        public double? StrokeThicknessOverride
        {
            get => GetValue(StrokeThicknessOverrideProperty);
            set => SetValue(StrokeThicknessOverrideProperty, value);
        }

        public SvgStretchMode StretchMode
        {
            get => GetValue(StretchModeProperty);
            set => SetValue(StretchModeProperty, value);
        }

        public SvgIcon()
        {
            Focusable = false;
            IsHitTestVisible = false;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == SourceProperty ||
                change.Property == StrokeThicknessOverrideProperty ||
                change.Property == StretchModeProperty)
            {
                ReloadSvg();
            }
        }

        public void ReloadSvg()
        {
            Child = null;
            if (string.IsNullOrWhiteSpace(Source))
            {
                return;
            }

            try
            {
                string? xmlContent = LoadSvgXmlContent(Source);
                if (string.IsNullOrEmpty(xmlContent))
                {
                    return;
                }

                var canvas = BuildAvaloniaElementFromSvg(xmlContent);
                if (canvas != null)
                {
                    Child = canvas;
                }
            }
            catch
            {
            }
        }

        private string? LoadSvgXmlContent(string sourcePath)
        {
            string localPath = System.IO.Path.IsPathRooted(sourcePath)
                ? sourcePath
                : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, sourcePath);

            if (File.Exists(localPath)) return File.ReadAllText(localPath);
            if (File.Exists(sourcePath)) return File.ReadAllText(sourcePath);

            try
            {
                var uri = sourcePath.StartsWith("avares://", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(sourcePath)
                    : new Uri($"avares://HIDE/{sourcePath.TrimStart('/')}");

                using var stream = AssetLoader.Open(uri);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch
            {
            }

            return null;
        }

        private Canvas? BuildAvaloniaElementFromSvg(string xmlContent)
        {
            try
            {
                var doc = XDocument.Parse(xmlContent);
                var svgRoot = doc.Root;
                if (svgRoot == null || svgRoot.Name.LocalName != "svg") return null;

                var cssStyles = ParseCssStyles(xmlContent);
                var shapes = new List<Avalonia.Controls.Shapes.Path>();

                // Illustrator commonly wraps real artwork in <defs><clipPath>/<symbol> and
                // sets fill/transform on ancestor <g> elements. Walk from the root with
                // identity transform/style so those are inherited down to leaf shapes.
                foreach (var node in svgRoot.Elements())
                {
                    if (node.Name.LocalName.Equals("defs", StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // defs are definitions only, never rendered directly
                    }

                    CollectSvgShapes(node, shapes, cssStyles, Matrix.Identity, new SvgStyle());
                }

                double canvasWidth = 256;
                double canvasHeight = 256;

                var viewBoxAttr = svgRoot.Attribute("viewBox")?.Value;
                if (!string.IsNullOrWhiteSpace(viewBoxAttr))
                {
                    var parts = viewBoxAttr.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 4)
                    {
                        double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out canvasWidth);
                        double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out canvasHeight);
                    }
                }
                else
                {
                    var wAttr = svgRoot.Attribute("width")?.Value?.Replace("px", "").Trim();
                    var hAttr = svgRoot.Attribute("height")?.Value?.Replace("px", "").Trim();
                    if (double.TryParse(wAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double w)) canvasWidth = w;
                    if (double.TryParse(hAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double h)) canvasHeight = h;
                }

                if (canvasWidth <= 0) canvasWidth = 256;
                if (canvasHeight <= 0) canvasHeight = 256;

                var canvas = new Canvas
                {
                    Width = canvasWidth,
                    Height = canvasHeight,
                    Background = Brushes.Transparent
                };

                if (StretchMode == SvgStretchMode.UniformVisualBounds && shapes.Count > 0)
                {
                    Rect combinedBounds = default;
                    bool hasBounds = false;
                    foreach (var shape in shapes)
                    {
                        if (shape.Data == null) continue;

                        Rect geomBounds = shape.Data.Bounds.Inflate(shape.StrokeThickness / 2.0);
                        if (shape.RenderTransform != null)
                        {
                            geomBounds = TransformRect(shape.RenderTransform.Value, geomBounds);
                        }

                        combinedBounds = hasBounds ? combinedBounds.Union(geomBounds) : geomBounds;
                        hasBounds = true;
                    }

                    if (hasBounds && (combinedBounds.Width > 0 || combinedBounds.Height > 0))
                    {
                        double tightW = Math.Max(1.0, combinedBounds.Width);
                        double tightH = Math.Max(1.0, combinedBounds.Height);

                        double targetPadding = Math.Min(canvasWidth, canvasHeight) * (16.0 / 256.0);
                        double targetBoxW = canvasWidth - (targetPadding * 2.0);
                        double targetBoxH = canvasHeight - (targetPadding * 2.0);

                        double scale = Math.Min(targetBoxW / tightW, targetBoxH / tightH);
                        double scaledW = tightW * scale;
                        double scaledH = tightH * scale;

                        double offsetX = targetPadding + ((targetBoxW - scaledW) / 2.0) - (combinedBounds.X * scale);
                        double offsetY = targetPadding + ((targetBoxH - scaledH) / 2.0) - (combinedBounds.Y * scale);

                        var normalize = Matrix.CreateScale(scale, scale) *
                                        Matrix.CreateTranslation(offsetX, offsetY);

                        foreach (var shape in shapes)
                        {
                            Matrix existing = shape.RenderTransform?.Value ?? Matrix.Identity;
                            shape.RenderTransform = new MatrixTransform(existing * normalize);
                            shape.StrokeThickness = shape.StrokeThickness * scale;

                            canvas.Children.Add(shape);
                        }
                    }
                    else
                    {
                        foreach (var shape in shapes) canvas.Children.Add(shape);
                    }
                }
                else
                {
                    foreach (var shape in shapes) canvas.Children.Add(shape);
                }

                return canvas;
            }
            catch
            {
                return null;
            }
        }

        private void CollectSvgShapes(
            XElement node,
            List<Avalonia.Controls.Shapes.Path> shapes,
            Dictionary<string, SvgStyle> cssStyles,
            Matrix parentTransform,
            SvgStyle parentStyle)
        {
            string tagName = node.Name.LocalName.ToLowerInvariant();

            // Resolve this element's own transform and combine with the inherited one —
            // Illustrator nests transforms across many <g> levels, so this must accumulate.
            Matrix localTransform = ParseTransform(node.Attribute("transform")?.Value) ?? Matrix.Identity;
            Matrix combinedTransform = localTransform * parentTransform;

            // Resolve style with inheritance: class CSS -> inherited from parent <g> ->
            // presentation attributes -> inline style="" (highest priority, matches SVG cascade).
            var style = ResolveElementStyle(node, cssStyles, parentStyle);

            Avalonia.Controls.Shapes.Path? shape = null;

            switch (tagName)
            {
                case "path":
                    string? d = node.Attribute("d")?.Value;
                    if (!string.IsNullOrEmpty(d) && IsValidDrawingPath(d))
                    {
                        try
                        {
                            shape = new Avalonia.Controls.Shapes.Path
                            {
                                Data = Geometry.Parse(d)
                            };
                        }
                        catch
                        {
                        }
                    }
                    break;

                case "rect":
                    double x = GetDoubleAttr(node, "x");
                    double y = GetDoubleAttr(node, "y");
                    double w = GetDoubleAttr(node, "width");
                    double h = GetDoubleAttr(node, "height");
                    double rx = GetDoubleAttr(node, "rx");
                    double ry = GetDoubleAttr(node, "ry");

                    if (w > 0 && h > 0)
                    {
                        shape = new Avalonia.Controls.Shapes.Path
                        {
                            Data = new RectangleGeometry
                            {
                                Rect = new Rect(x, y, w, h),
                                RadiusX = rx,
                                RadiusY = ry
                            }
                        };
                    }
                    break;

                case "circle":
                    double cx = GetDoubleAttr(node, "cx");
                    double cy = GetDoubleAttr(node, "cy");
                    double r = GetDoubleAttr(node, "r");
                    if (r > 0)
                    {
                        shape = new Avalonia.Controls.Shapes.Path
                        {
                            Data = new EllipseGeometry
                            {
                                Center = new Point(cx, cy),
                                RadiusX = r,
                                RadiusY = r
                            }
                        };
                    }
                    break;

                case "ellipse":
                    double ecx = GetDoubleAttr(node, "cx");
                    double ecy = GetDoubleAttr(node, "cy");
                    double erx = GetDoubleAttr(node, "rx");
                    double ery = GetDoubleAttr(node, "ry");
                    if (erx > 0 && ery > 0)
                    {
                        shape = new Avalonia.Controls.Shapes.Path
                        {
                            Data = new EllipseGeometry
                            {
                                Center = new Point(ecx, ecy),
                                RadiusX = erx,
                                RadiusY = ery
                            }
                        };
                    }
                    break;

                case "line":
                    double x1 = GetDoubleAttr(node, "x1");
                    double y1 = GetDoubleAttr(node, "y1");
                    double x2 = GetDoubleAttr(node, "x2");
                    double y2 = GetDoubleAttr(node, "y2");
                    shape = new Avalonia.Controls.Shapes.Path
                    {
                        Data = new LineGeometry
                        {
                            StartPoint = new Point(x1, y1),
                            EndPoint = new Point(x2, y2)
                        }
                    };
                    break;

                case "polygon":
                case "polyline":
                    string? points = node.Attribute("points")?.Value;
                    if (!string.IsNullOrEmpty(points))
                    {
                        bool isPolygon = tagName == "polygon";
                        var coords = points.Split(new[] { ' ', ',', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (coords.Length >= 2)
                        {
                            var sb = new System.Text.StringBuilder();
                            sb.Append("M ");
                            sb.Append(coords[0]);
                            sb.Append(",");
                            sb.Append(coords[1]);
                            if (coords.Length > 2)
                            {
                                sb.Append(" L");
                                for (int i = 2; i < coords.Length - 1; i += 2)
                                {
                                    sb.Append(" ");
                                    sb.Append(coords[i]);
                                    sb.Append(",");
                                    sb.Append(coords[i + 1]);
                                }
                            }
                            if (isPolygon) sb.Append(" Z");
                            try
                            {
                                shape = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(sb.ToString()) };
                            }
                            catch
                            {
                            }
                        }
                    }
                    break;

                case "g":
                case "svg":
                case "symbol":
                    foreach (var child in node.Elements())
                    {
                        if (child.Name.LocalName.Equals("defs", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        CollectSvgShapes(child, shapes, cssStyles, combinedTransform, style);
                    }
                    return;

                default:
                    // Unknown/unsupported element (e.g. <use>, <clipPath>, <mask>, <text>) —
                    // skip it rather than throwing, so one bad node doesn't drop the whole icon.
                    return;
            }

            // Illustrator leaves empty "M x,y" placeholder paths (often far off-canvas). They draw
            // nothing but would still stretch the visual bounds and shrink/shift the whole icon.
            if (shape?.Data != null && shape.Data.Bounds.Width <= 0 && shape.Data.Bounds.Height <= 0)
            {
                shape = null;
            }

            if (shape != null)
            {
                // SVG/WPF transforms are relative to the origin; Avalonia defaults to the shape's
                // centre, which drifts every icon by an amount depending on its own size.
                shape.RenderTransformOrigin = RelativePoint.TopLeft;

                if (!combinedTransform.Equals(Matrix.Identity))
                {
                    shape.RenderTransform = new MatrixTransform(combinedTransform);
                }

                bool declaresFill = style.Fill != null;
                bool declaresStroke = style.Stroke != null;

                bool isStroked = declaresStroke && style.Stroke != "none";
                bool isFilled = declaresFill && style.Fill != "none";

                if (!declaresFill && !declaresStroke)
                {
                    isFilled = true;
                }

                if (isStroked)
                {
                    // Match WPF: strokes always take the icon Foreground so hover/active tinting works.
                    shape.Bind(Shape.StrokeProperty, new Binding("Foreground") { Source = this });

                    double strokeThickness = StrokeThicknessOverride ?? style.StrokeWidth ?? 1.0;
                    shape.StrokeThickness = strokeThickness;
                    shape.StrokeJoin = PenLineJoin.Miter;
                }

                if (isFilled)
                {
                    if (style.Fill != null && style.Fill != "none" && style.Fill != "currentColor" &&
                        style.Fill != "#fff" && style.Fill != "#ffffff" && style.Fill != "white")
                    {
                        try
                        {
                            shape.Fill = new SolidColorBrush(ParseSvgColor(style.Fill));
                        }
                        catch
                        {
                            shape.Bind(Shape.FillProperty, new Binding("Foreground") { Source = this });
                        }
                    }
                    else
                    {
                        shape.Bind(Shape.FillProperty, new Binding("Foreground") { Source = this });
                    }
                }
                else
                {
                    shape.Fill = Brushes.Transparent;
                }

                if (!isFilled && !isStroked) return;

                shapes.Add(shape);
            }
        }

        /// <summary>
        /// Parses a subset of CSS color syntax that Illustrator commonly emits, including
        /// bare hex without '#' in some exports and rgb()/rgba() functional notation, which
        /// Avalonia's Color.Parse does not accept directly.
        /// </summary>
        private static Color ParseSvgColor(string value)
        {
            value = value.Trim();

            var rgbMatch = Regex.Match(value, @"^rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)\s*(?:,\s*([\d.]+)\s*)?\)$", RegexOptions.IgnoreCase);
            if (rgbMatch.Success)
            {
                byte rr = (byte)Math.Clamp(double.Parse(rgbMatch.Groups[1].Value, CultureInfo.InvariantCulture), 0, 255);
                byte gg = (byte)Math.Clamp(double.Parse(rgbMatch.Groups[2].Value, CultureInfo.InvariantCulture), 0, 255);
                byte bb = (byte)Math.Clamp(double.Parse(rgbMatch.Groups[3].Value, CultureInfo.InvariantCulture), 0, 255);
                byte aa = 255;
                if (rgbMatch.Groups[4].Success)
                {
                    aa = (byte)Math.Clamp(double.Parse(rgbMatch.Groups[4].Value, CultureInfo.InvariantCulture) * 255.0, 0, 255);
                }
                return Color.FromArgb(aa, rr, gg, bb);
            }

            if (!value.StartsWith("#") && Regex.IsMatch(value, "^[0-9a-fA-F]{6}$|^[0-9a-fA-F]{3}$"))
            {
                value = "#" + value;
            }

            return Color.Parse(value);
        }

        private static Rect TransformRect(Matrix matrix, Rect rect)
        {
            var p1 = new Point(rect.X, rect.Y) * matrix;
            var p2 = new Point(rect.Right, rect.Y) * matrix;
            var p3 = new Point(rect.Right, rect.Bottom) * matrix;
            var p4 = new Point(rect.X, rect.Bottom) * matrix;

            double minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
            double minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
            double maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
            double maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));

            return new Rect(minX, minY, maxX - minX, maxY - minY);
        }

        private static double GetDoubleAttr(XElement el, string attrName)
        {
            var attr = el.Attribute(attrName)?.Value;
            if (!string.IsNullOrEmpty(attr) &&
                double.TryParse(attr.Replace("px", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            {
                return val;
            }
            return 0.0;
        }

        private class SvgStyle
        {
            public string? Fill { get; set; }
            public string? Stroke { get; set; }
            public double? StrokeWidth { get; set; }

            public SvgStyle Clone() => new SvgStyle { Fill = Fill, Stroke = Stroke, StrokeWidth = StrokeWidth };
        }

        private static Dictionary<string, SvgStyle> ParseCssStyles(string xmlContent)
        {
            var styles = new Dictionary<string, SvgStyle>(StringComparer.OrdinalIgnoreCase);
            var styleBlocks = Regex.Matches(xmlContent, @"<style[^>]*>(.*?)</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            foreach (Match blockMatch in styleBlocks)
            {
                var styleContent = blockMatch.Groups[1].Value;
                var styleMatches = Regex.Matches(styleContent, @"([^{}\s]+(?:\s*,\s*[^{}\s]+)*)\s*\{([^}]+)\}");
                foreach (Match m in styleMatches)
                {
                    var selectors = m.Groups[1].Value.Split(',');
                    ApplyStyleBody(m.Groups[2].Value, out var fill, out var stroke, out var strokeWidth);

                    foreach (var sel in selectors)
                    {
                        // Illustrator emits class selectors (".cls-1") and sometimes bare
                        // element selectors — strip leading '.' so lookups by class="cls-1" work.
                        var cleanSel = sel.Trim().TrimStart('.');
                        if (!styles.TryGetValue(cleanSel, out var existing))
                        {
                            existing = new SvgStyle();
                            styles[cleanSel] = existing;
                        }
                        if (fill != null) existing.Fill = fill;
                        if (stroke != null) existing.Stroke = stroke;
                        if (strokeWidth != null) existing.StrokeWidth = strokeWidth;
                    }
                }
            }
            return styles;
        }

        /// <summary>
        /// Parses "fill:#000;stroke:none;stroke-width:2" style rule bodies. Shared by both
        /// the &lt;style&gt; block parser and inline style="" attribute parsing below.
        /// </summary>
        private static void ApplyStyleBody(string body, out string? fill, out string? stroke, out double? strokeWidth)
        {
            fill = null;
            stroke = null;
            strokeWidth = null;

            foreach (var rule in body.Split(';'))
            {
                var parts = rule.Split(':', 2);
                if (parts.Length == 2)
                {
                    var key = parts[0].Trim().ToLowerInvariant();
                    var val = parts[1].Trim();
                    if (key == "fill") fill = val;
                    else if (key == "stroke") stroke = val;
                    else if (key == "stroke-width")
                    {
                        var numStr = val.Replace("px", "").Trim();
                        if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double w))
                            strokeWidth = w;
                    }
                }
            }
        }

        private static SvgStyle ResolveElementStyle(XElement el, Dictionary<string, SvgStyle> cssStyles, SvgStyle parentStyle)
        {
            // Start from what this element inherits from its ancestors (Illustrator very
            // commonly sets fill/stroke once on a <g> and leaves child <path> elements bare).
            var merged = parentStyle.Clone();

            var classAttr = el.Attribute("class")?.Value;
            if (!string.IsNullOrEmpty(classAttr))
            {
                foreach (var cls in classAttr.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (cssStyles.TryGetValue(cls, out var cssStyle))
                    {
                        if (cssStyle.Fill != null) merged.Fill = cssStyle.Fill;
                        if (cssStyle.Stroke != null) merged.Stroke = cssStyle.Stroke;
                        if (cssStyle.StrokeWidth != null) merged.StrokeWidth = cssStyle.StrokeWidth;
                    }
                }
            }

            var fillAttr = el.Attribute("fill")?.Value;
            if (fillAttr != null) merged.Fill = fillAttr;

            var strokeAttr = el.Attribute("stroke")?.Value;
            if (strokeAttr != null) merged.Stroke = strokeAttr;

            var swAttr = el.Attribute("stroke-width")?.Value;
            if (swAttr != null)
            {
                var numStr = swAttr.Replace("px", "").Trim();
                if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double w))
                    merged.StrokeWidth = w;
            }

            // Inline style="" attribute wins over everything above — this is the case Adobe
            // Illustrator uses by default ("Presentation Attributes" vs "Inline Style" export
            // option; "Inline Style" is the common default) and was previously not read at all,
            // which is why AI-exported icons rendered blank or in the wrong color.
            var styleAttr = el.Attribute("style")?.Value;
            if (!string.IsNullOrEmpty(styleAttr))
            {
                ApplyStyleBody(styleAttr, out var fill, out var stroke, out var strokeWidth);
                if (fill != null) merged.Fill = fill;
                if (stroke != null) merged.Stroke = stroke;
                if (strokeWidth != null) merged.StrokeWidth = strokeWidth;
            }

            return merged;
        }

        private static Matrix? ParseTransform(string? transformStr)
        {
            if (string.IsNullOrWhiteSpace(transformStr)) return null;

            Matrix combined = Matrix.Identity;
            bool any = false;

            // Adobe Illustrator's SVG export overwhelmingly writes transforms as
            // transform="matrix(a,b,c,d,e,f)" rather than translate/rotate/scale — the
            // previous regex never matched "matrix", so every Illustrator-authored group
            // or path silently kept its raw, untransformed coordinates. That is the primary
            // reason these icons failed to render (or rendered with wrong position/scale).
            var matches = Regex.Matches(transformStr, @"(matrix|translate|rotate|scale|skewX|skewY)\(([^)]+)\)");
            foreach (Match m in matches)
            {
                var type = m.Groups[1].Value;
                var args = m.Groups[2].Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                                           .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0)
                                           .ToArray();

                if (type == "matrix" && args.Length >= 6)
                {
                    // SVG matrix(a,b,c,d,e,f) maps to the 2D affine matrix:
                    // [ a  b  0 ]
                    // [ c  d  0 ]
                    // [ e  f  1 ]
                    combined *= new Matrix(args[0], args[1], args[2], args[3], args[4], args[5]);
                    any = true;
                }
                else if (type == "translate" && args.Length >= 1)
                {
                    double tx = args[0];
                    double ty = args.Length >= 2 ? args[1] : 0;
                    combined *= Matrix.CreateTranslation(tx, ty);
                    any = true;
                }
                else if (type == "rotate" && args.Length >= 1)
                {
                    double radians = args[0] * Math.PI / 180.0;
                    double cx = args.Length >= 2 ? args[1] : 0;
                    double cy = args.Length >= 3 ? args[2] : 0;
                    combined *= Matrix.CreateTranslation(-cx, -cy)
                                * Matrix.CreateRotation(radians)
                                * Matrix.CreateTranslation(cx, cy);
                    any = true;
                }
                else if (type == "scale" && args.Length >= 1)
                {
                    double sx = args[0];
                    double sy = args.Length >= 2 ? args[1] : sx;
                    combined *= Matrix.CreateScale(sx, sy);
                    any = true;
                }
                else if (type == "skewX" && args.Length >= 1)
                {
                    double angle = args[0] * Math.PI / 180.0;
                    combined *= new Matrix(1, 0, Math.Tan(angle), 1, 0, 0);
                    any = true;
                }
                else if (type == "skewY" && args.Length >= 1)
                {
                    double angle = args[0] * Math.PI / 180.0;
                    combined *= new Matrix(1, Math.Tan(angle), 0, 1, 0, 0);
                    any = true;
                }
            }

            return any ? combined : (Matrix?)null;
        }

        private static bool IsValidDrawingPath(string d)
        {
            if (string.IsNullOrWhiteSpace(d)) return false;
            var lower = d.ToLowerInvariant();
            return lower.Contains('v') || lower.Contains('h') || lower.Contains('l') ||
                   lower.Contains('c') || lower.Contains('s') || lower.Contains('q') ||
                   lower.Contains('t') || lower.Contains('a') || lower.Contains('z') ||
                   lower.Contains('m');
        }
    }
}