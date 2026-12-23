using System.Globalization;

namespace DoomsMagic;

// A drawing described as plain shapes, so that charts and diagrams are laid out once in
// Core and then painted by WPF, written as SVG, or filled by the small painter below.

/// A fill. With End set it is a gradient from top to bottom, or corner to corner when Diagonal.
sealed record ScenePaint(string Hex, double Opacity = 1, string? End = null, double EndOpacity = 1, bool Diagonal = false);

sealed record SceneStroke(string Hex, double Width, double Opacity = 1, bool Round = false, double[]? Dash = null);

enum SceneAlign { Leading, Center, Trailing }

abstract record SceneItem(string? Id);

sealed record SceneBox(CGRect Frame, double Radius = 0, ScenePaint? Fill = null, SceneStroke? Stroke = null, string? Id = null) : SceneItem(Id);

sealed record SceneOval(CGRect Frame, ScenePaint? Fill = null, SceneStroke? Stroke = null, string? Id = null) : SceneItem(Id);

/// Part of a ring. From and To are fractions of a full turn, clockwise from twelve o'clock.
sealed record SceneArc(CGPoint Center, double Radius, double From, double To, SceneStroke Stroke, string? Id = null) : SceneItem(Id);

sealed record SceneLine(IReadOnlyList<CGPoint> Points, bool Closed = false, ScenePaint? Fill = null, SceneStroke? Stroke = null, string? Id = null) : SceneItem(Id);

/// One block of text. It starts at the top of Box, or sits in the middle when Centered.
/// Text too wide for the box shrinks down to MinimumScale before it is cut off.
sealed record SceneText(string Text, CGRect Box, double Size, int Weight = 400, string Hex = "#FFFFFF", double Opacity = 1,
    SceneAlign Align = SceneAlign.Leading, int Lines = 1, double MinimumScale = 1, bool Centered = false, string? Id = null) : SceneItem(Id);

/// A picture from a file, fitted inside Frame.
sealed record ScenePicture(string File, CGRect Frame, double Radius = 0, string? Id = null) : SceneItem(Id);

sealed record VisualScene(CGSize Size, IReadOnlyList<SceneItem> Items)
{
    static string N(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
    static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// The same drawing as an editable vector file.
    public string Svg()
    {
        var lines = new List<string>
        {
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{N(Size.Width)}\" height=\"{N(Size.Height)}\" viewBox=\"0 0 {N(Size.Width)} {N(Size.Height)}\">"
        };
        var gradients = new List<string>();
        string Fill(ScenePaint? paint)
        {
            if (paint == null) return "fill=\"none\"";
            if (paint.End == null) return $"fill=\"{paint.Hex}\"" + (paint.Opacity < 1 ? $" fill-opacity=\"{N(paint.Opacity)}\"" : "");
            string name = "paint" + (gradients.Count + 1);
            gradients.Add($"    <linearGradient id=\"{name}\" x1=\"0\" y1=\"0\" x2=\"{(paint.Diagonal ? 1 : 0)}\" y2=\"1\">" +
                $"<stop offset=\"0\" stop-color=\"{paint.Hex}\" stop-opacity=\"{N(paint.Opacity)}\"/>" +
                $"<stop offset=\"1\" stop-color=\"{paint.End}\" stop-opacity=\"{N(paint.EndOpacity)}\"/></linearGradient>");
            return $"fill=\"url(#{name})\"";
        }
        string Stroke(SceneStroke? stroke) => stroke == null ? "" :
            $" stroke=\"{stroke.Hex}\" stroke-width=\"{N(stroke.Width)}\"" + (stroke.Opacity < 1 ? $" stroke-opacity=\"{N(stroke.Opacity)}\"" : "") +
            (stroke.Round ? " stroke-linecap=\"round\" stroke-linejoin=\"round\"" : "") +
            (stroke.Dash == null ? "" : $" stroke-dasharray=\"{string.Join(" ", stroke.Dash.Select(N))}\"");
        string Name(SceneItem item) => item.Id == null ? "" : $" id=\"{Escape(item.Id)}\"";
        var body = new List<string>();
        foreach (var item in Items)
        {
            switch (item)
            {
                case SceneBox box:
                    body.Add($"  <rect{Name(item)} x=\"{N(box.Frame.MinX)}\" y=\"{N(box.Frame.MinY)}\" width=\"{N(box.Frame.Width)}\" height=\"{N(box.Frame.Height)}\"" +
                        (box.Radius > 0 ? $" rx=\"{N(box.Radius)}\"" : "") + $" {Fill(box.Fill)}{Stroke(box.Stroke)}/>");
                    break;
                case SceneOval oval:
                    body.Add($"  <ellipse{Name(item)} cx=\"{N(oval.Frame.MidX)}\" cy=\"{N(oval.Frame.MidY)}\" rx=\"{N(oval.Frame.Width / 2)}\" ry=\"{N(oval.Frame.Height / 2)}\" {Fill(oval.Fill)}{Stroke(oval.Stroke)}/>");
                    break;
                case SceneArc arc:
                    var (a, b) = (ArcPoint(arc, arc.From), ArcPoint(arc, arc.To));
                    string path = arc.To - arc.From >= 0.9999
                        ? $"M {N(arc.Center.X)} {N(arc.Center.Y - arc.Radius)} A {N(arc.Radius)} {N(arc.Radius)} 0 1 1 {N(arc.Center.X - 0.01)} {N(arc.Center.Y - arc.Radius)} Z"
                        : $"M {N(a.X)} {N(a.Y)} A {N(arc.Radius)} {N(arc.Radius)} 0 {(arc.To - arc.From > 0.5 ? 1 : 0)} 1 {N(b.X)} {N(b.Y)}";
                    body.Add($"  <path{Name(item)} d=\"{path}\" fill=\"none\"{Stroke(arc.Stroke)}/>");
                    break;
                case SceneLine line:
                    string points = string.Join(" ", line.Points.Select(p => $"{N(p.X)},{N(p.Y)}"));
                    body.Add($"  <{(line.Closed ? "polygon" : "polyline")}{Name(item)} {Fill(line.Fill)}{Stroke(line.Stroke)} points=\"{points}\"/>");
                    break;
                case SceneText text:
                    double x = text.Align switch { SceneAlign.Center => text.Box.MidX, SceneAlign.Trailing => text.Box.MaxX, _ => text.Box.MinX };
                    double y = text.Centered ? text.Box.MidY + text.Size * 0.35 : text.Box.MinY + text.Size;
                    string anchor = text.Align switch { SceneAlign.Center => "middle", SceneAlign.Trailing => "end", _ => "start" };
                    body.Add($"  <text{Name(item)} x=\"{N(x)}\" y=\"{N(y)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"{N(text.Size)}\" font-weight=\"{text.Weight}\"" +
                        $" text-anchor=\"{anchor}\" fill=\"{text.Hex}\"" + (text.Opacity < 1 ? $" fill-opacity=\"{N(text.Opacity)}\"" : "") + $">{Escape(text.Text)}</text>");
                    break;
                case ScenePicture picture:
                    body.Add($"  <image{Name(item)} x=\"{N(picture.Frame.MinX)}\" y=\"{N(picture.Frame.MinY)}\" width=\"{N(picture.Frame.Width)}\" height=\"{N(picture.Frame.Height)}\" href=\"{Escape(new Uri(picture.File).AbsoluteUri)}\"/>");
                    break;
            }
        }
        if (gradients.Count > 0)
        {
            lines.Add("  <defs>");
            lines.AddRange(gradients);
            lines.Add("  </defs>");
        }
        lines.AddRange(body);
        lines.Add("</svg>");
        return string.Join("\n", lines);
    }

    internal static CGPoint ArcPoint(SceneArc arc, double turn)
    {
        double angle = turn * 2 * Math.PI - Math.PI / 2;
        return new(arc.Center.X + arc.Radius * Math.Cos(angle), arc.Center.Y + arc.Radius * Math.Sin(angle));
    }

    /// Paints the shapes into pixels without a graphics library, so drawings can be saved and
    /// measured on any system. Text and pictures need real fonts and decoders, which the
    /// Windows renderer supplies; here they are left out.
    public (byte[] Rgba, int Width, int Height) Paint(double scale)
    {
        int width = Math.Max(1, (int)Math.Round(Size.Width * scale)), height = Math.Max(1, (int)Math.Round(Size.Height * scale));
        var pixels = new byte[width * height * 4];
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var painter = new ScenePainter(pixels, width, height, scale);
        foreach (var item in Items)
        {
            switch (item)
            {
                case SceneBox box:
                    var outline = ScenePainter.Rounded(box.Frame, box.Radius);
                    if (box.Fill != null) painter.Fill(outline, box.Fill, box.Frame);
                    if (box.Stroke != null) painter.Trace(outline, true, box.Stroke);
                    break;
                case SceneOval oval:
                    var ring = ScenePainter.Rounded(oval.Frame, Math.Min(oval.Frame.Width, oval.Frame.Height) / 2, 12);
                    if (oval.Fill != null) painter.Fill(ring, oval.Fill, oval.Frame);
                    if (oval.Stroke != null) painter.Trace(ring, true, oval.Stroke);
                    break;
                case SceneArc arc:
                    int steps = Math.Max(2, (int)Math.Ceiling((arc.To - arc.From) * 96));
                    var points = Enumerable.Range(0, steps + 1).Select(i => ArcPoint(arc, arc.From + (arc.To - arc.From) * i / steps)).ToList();
                    painter.Trace(points, false, arc.Stroke);
                    break;
                case SceneLine line:
                    if (line.Fill != null && line.Points.Count > 2) painter.Fill(line.Points, line.Fill, ScenePainter.Bounds(line.Points));
                    if (line.Stroke != null) painter.Trace(line.Points, line.Closed, line.Stroke);
                    break;
                case ScenePicture picture:
                    painter.Fill(ScenePainter.Rounded(picture.Frame, picture.Radius), new("#808080", 0.18), picture.Frame);
                    break;
            }
        }
        return (pixels, width, height);
    }
}

file sealed class ScenePainter
{
    readonly byte[] pixels;
    readonly int width, height;
    readonly double scale;
    public ScenePainter(byte[] pixels, int width, int height, double scale) =>
        (this.pixels, this.width, this.height, this.scale) = (pixels, width, height, scale);

    public static CGRect Bounds(IReadOnlyList<CGPoint> points)
    {
        double left = points.Min(p => p.X), top = points.Min(p => p.Y);
        return new(left, top, points.Max(p => p.X) - left, points.Max(p => p.Y) - top);
    }

    public static List<CGPoint> Rounded(CGRect frame, double radius, int steps = 5)
    {
        double r = Math.Max(0, Math.Min(radius, Math.Min(frame.Width, frame.Height) / 2));
        if (r == 0)
            return new() { new(frame.MinX, frame.MinY), new(frame.MaxX, frame.MinY), new(frame.MaxX, frame.MaxY), new(frame.MinX, frame.MaxY) };
        var points = new List<CGPoint>();
        var corners = new[] { (frame.MaxX - r, frame.MinY + r, -90.0), (frame.MaxX - r, frame.MaxY - r, 0.0),
            (frame.MinX + r, frame.MaxY - r, 90.0), (frame.MinX + r, frame.MinY + r, 180.0) };
        foreach (var (x, y, start) in corners)
            for (int i = 0; i <= steps; i++)
            {
                double angle = (start + 90.0 * i / steps) * Math.PI / 180;
                points.Add(new(x + r * Math.Cos(angle), y + r * Math.Sin(angle)));
            }
        return points;
    }

    /// Fills a polygon where pixel centres fall inside it, mixing by opacity.
    public void Fill(IReadOnlyList<CGPoint> outline, ScenePaint paint, CGRect frame)
    {
        if (outline.Count < 3 || !Hex.TryParse(paint.Hex, out var from)) return;
        var to = from;
        if (paint.End != null && !Hex.TryParse(paint.End, out to)) to = from;
        var edges = outline.Select(p => new CGPoint(p.X * scale, p.Y * scale)).ToArray();
        int top = Math.Max(0, (int)Math.Floor(edges.Min(p => p.Y))), bottom = Math.Min(height - 1, (int)Math.Ceiling(edges.Max(p => p.Y)));
        var crossings = new List<double>();
        for (int y = top; y <= bottom; y++)
        {
            double centre = y + 0.5;
            crossings.Clear();
            for (int i = 0; i < edges.Length; i++)
            {
                var (a, b) = (edges[i], edges[(i + 1) % edges.Length]);
                if ((a.Y <= centre) == (b.Y <= centre)) continue;
                crossings.Add(a.X + (centre - a.Y) / (b.Y - a.Y) * (b.X - a.X));
            }
            crossings.Sort();
            for (int i = 0; i + 1 < crossings.Count; i += 2)
            {
                int first = Math.Max(0, (int)Math.Ceiling(crossings[i] - 0.5)), last = Math.Min(width - 1, (int)Math.Floor(crossings[i + 1] - 0.5));
                for (int x = first; x <= last; x++)
                {
                    double t = 0;
                    if (paint.End != null)
                    {
                        double down = frame.Height > 0 ? (centre / scale - frame.MinY) / frame.Height : 0;
                        double across = frame.Width > 0 ? ((x + 0.5) / scale - frame.MinX) / frame.Width : 0;
                        t = Math.Clamp(paint.Diagonal ? (down + across) / 2 : down, 0, 1);
                    }
                    double alpha = paint.Opacity + (paint.EndOpacity - paint.Opacity) * t;
                    int at = (y * width + x) * 4;
                    pixels[at] = Mix(pixels[at], from.R + (to.R - from.R) * t, alpha);
                    pixels[at + 1] = Mix(pixels[at + 1], from.G + (to.G - from.G) * t, alpha);
                    pixels[at + 2] = Mix(pixels[at + 2], from.B + (to.B - from.B) * t, alpha);
                }
            }
        }
    }

    static byte Mix(byte under, double over, double alpha) => (byte)Math.Round(under + (over - under) * Math.Clamp(alpha, 0, 1));

    /// Draws a line as one filled strip per segment, with round joints for wide strokes.
    public void Trace(IReadOnlyList<CGPoint> points, bool closed, SceneStroke stroke)
    {
        if (points.Count < 2) return;
        var paint = new ScenePaint(stroke.Hex, stroke.Opacity);
        double half = Math.Max(stroke.Width, 1 / scale) / 2;
        int count = closed ? points.Count : points.Count - 1;
        for (int i = 0; i < count; i++)
        {
            var (a, b) = (points[i], points[(i + 1) % points.Count]);
            double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
            if (length == 0) continue;
            double nx = -dy / length * half, ny = dx / length * half;
            var strip = new CGPoint[] { new(a.X + nx, a.Y + ny), new(b.X + nx, b.Y + ny), new(b.X - nx, b.Y - ny), new(a.X - nx, a.Y - ny) };
            Fill(strip, paint, default);
        }
        if (stroke.Width < 3 || stroke.Opacity < 1 || !(closed || stroke.Round)) return;
        for (int i = 0; i < points.Count; i++)
            Fill(Rounded(new(points[i].X - half, points[i].Y - half, half * 2, half * 2), half, 3), paint, default);
    }
}
