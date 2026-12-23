using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace DoomsMagic;

/// Paints the drawings that Core lays out, with real text and pictures, and saves them as PNG.
static class VisualRendering
{
    [ModuleInitializer]
    internal static void Install()
    {
        ChartArtRenderer.Platform = RenderPNG;
        VisualTools.LiveCapture = () => new LiveScreenCaptureProvider();
    }

    static Color Tint(string hex, double opacity)
    {
        Hex.TryParse(hex, out var c);
        return Color.FromArgb((byte)Math.Round(255 * Math.Clamp(opacity, 0, 1)), c.R, c.G, c.B);
    }

    static Brush? Fill(ScenePaint? paint)
    {
        if (paint == null) return null;
        Brush brush = paint.End == null ? new SolidColorBrush(Tint(paint.Hex, paint.Opacity))
            : new LinearGradientBrush(Tint(paint.Hex, paint.Opacity), Tint(paint.End, paint.EndOpacity), new Point(0, 0), new Point(paint.Diagonal ? 1 : 0, 1));
        brush.Freeze();
        return brush;
    }

    static Pen? Line(SceneStroke? stroke)
    {
        if (stroke == null) return null;
        var pen = new Pen(new SolidColorBrush(Tint(stroke.Hex, stroke.Opacity)), stroke.Width);
        if (stroke.Round) pen.StartLineCap = pen.EndLineCap = PenLineCap.Round;
        if (stroke.Round) pen.LineJoin = PenLineJoin.Round;
        if (stroke.Dash != null) pen.DashStyle = new DashStyle(stroke.Dash.Select(d => d / stroke.Width), 0);
        pen.Freeze();
        return pen;
    }

    static Rect Box(CGRect r) => new(r.MinX, r.MinY, r.Width, r.Height);
    static Point Spot(CGPoint p) => new(p.X, p.Y);

    /// Draws every shape of a scene. Shapes named in `skip` are left out.
    public static void Draw(DrawingContext dc, VisualScene scene, string? skip = null)
    {
        foreach (var item in scene.Items)
        {
            if (skip != null && item.Id == skip) continue;
            switch (item)
            {
                case SceneBox box:
                    dc.DrawRoundedRectangle(Fill(box.Fill), Line(box.Stroke), Box(box.Frame), box.Radius, box.Radius);
                    break;
                case SceneOval oval:
                    dc.DrawEllipse(Fill(oval.Fill), Line(oval.Stroke), new(oval.Frame.MidX, oval.Frame.MidY), oval.Frame.Width / 2, oval.Frame.Height / 2);
                    break;
                case SceneArc arc:
                    if (arc.To - arc.From >= 0.9999) { dc.DrawEllipse(null, Line(arc.Stroke), Spot(arc.Center), arc.Radius, arc.Radius); break; }
                    var curve = new StreamGeometry();
                    using (var g = curve.Open())
                    {
                        g.BeginFigure(Spot(VisualScene.ArcPoint(arc, arc.From)), false, false);
                        g.ArcTo(Spot(VisualScene.ArcPoint(arc, arc.To)), new(arc.Radius, arc.Radius), 0, arc.To - arc.From > 0.5, SweepDirection.Clockwise, true, false);
                    }
                    curve.Freeze();
                    dc.DrawGeometry(null, Line(arc.Stroke), curve);
                    break;
                case SceneLine line when line.Points.Count >= 2:
                    var path = new StreamGeometry();
                    using (var g = path.Open())
                    {
                        g.BeginFigure(Spot(line.Points[0]), line.Fill != null, line.Closed);
                        g.PolyLineTo(line.Points.Skip(1).Select(Spot).ToList(), true, true);
                    }
                    path.Freeze();
                    dc.DrawGeometry(Fill(line.Fill), Line(line.Stroke), path);
                    break;
                case SceneText text when text.Text.Length > 0:
                    Write(dc, text);
                    break;
                case ScenePicture picture:
                    Show(dc, picture);
                    break;
            }
        }
    }

    static void Write(DrawingContext dc, SceneText item)
    {
        var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeight.FromOpenTypeWeight(item.Weight), FontStretches.Normal);
        var text = new FormattedText(item.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, item.Size,
            new SolidColorBrush(Tint(item.Hex, item.Opacity)), 1);
        double room = Math.Max(1, item.Box.Width) * item.Lines * (item.Lines > 1 ? 0.9 : 1);
        if (item.MinimumScale < 1 && text.WidthIncludingTrailingWhitespace > room)
            text.SetFontSize(item.Size * Math.Max(item.MinimumScale, room / text.WidthIncludingTrailingWhitespace));
        text.MaxTextWidth = Math.Max(1, item.Box.Width);
        text.MaxLineCount = Math.Max(1, item.Lines);
        text.Trimming = TextTrimming.CharacterEllipsis;
        text.TextAlignment = item.Align switch
        {
            SceneAlign.Center => TextAlignment.Center, SceneAlign.Trailing => TextAlignment.Right, _ => TextAlignment.Left
        };
        dc.DrawText(text, new(item.Box.MinX, item.Centered ? item.Box.MidY - text.Height / 2 : item.Box.MinY));
    }

    static void Show(DrawingContext dc, ScenePicture item)
    {
        var frame = Box(item.Frame);
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(item.File);
            image.EndInit();
            image.Freeze();
            double scale = Math.Min(frame.Width / image.PixelWidth, frame.Height / image.PixelHeight);
            double width = image.PixelWidth * scale, height = image.PixelHeight * scale;
            var fitted = new Rect(frame.X + (frame.Width - width) / 2, frame.Y + (frame.Height - height) / 2, width, height);
            dc.PushClip(new RectangleGeometry(fitted, item.Radius, item.Radius));
            dc.DrawImage(image, fitted);
            dc.Pop();
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UriFormatException or UnauthorizedAccessException or ArgumentException)
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Tint("#808080", 0.18)), null, frame, item.Radius, item.Radius);
        }
    }

    /// Bitmaps are made on the interface thread, wherever the request comes from.
    static T OnInterface<T>(Func<T> work)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return work();
        var dispatcher = Application.Current?.Dispatcher ?? throw new UserIssue("Could not render visual to PNG.");
        return dispatcher.Invoke(work);
    }

    public static BitmapSource Render(VisualScene scene, double scale) => OnInterface(() =>
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) Draw(dc, scene);
        return Bitmap(visual, scene.Size.Width, scene.Size.Height, scale);
    });

    /// A scene scaled to fit inside a canvas of another shape, on the scene's own background.
    public static BitmapSource Fitted(VisualScene scene, int width, int height) => OnInterface(() =>
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (scene.Items.FirstOrDefault(item => item.Id == "background") is SceneBox background)
                dc.DrawRectangle(Fill(background.Fill), null, new Rect(0, 0, width, height));
            double scale = Math.Min(width / scene.Size.Width, height / scene.Size.Height);
            dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, (width - scene.Size.Width * scale) / 2, (height - scene.Size.Height * scale) / 2));
            Draw(dc, scene, "background");
            dc.Pop();
        }
        return Bitmap(visual, width, height, 1);
    });

    static BitmapSource Bitmap(DrawingVisual visual, double width, double height, double scale)
    {
        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] Png(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    public static (byte[] Data, CGSize Size) RenderPNG(VisualScene scene, double scale)
    {
        try
        {
            var bitmap = Render(scene, scale);
            return (Png(bitmap), new(bitmap.PixelWidth, bitmap.PixelHeight));
        }
        catch (Exception e) when (e is not UserIssue and not OperationCanceledException)
        {
            throw new UserIssue("Could not render visual to PNG.", e);
        }
    }
}
