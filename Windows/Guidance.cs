using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Shape = System.Windows.Shapes;

namespace DoomsMagic;

// The drawn pointer, highlights and notes that guide the eye. They never send input.
// Each one lives in a small click-through window that hugs it. The pointer window moves
// across the display, so a flight never redraws more than the pointer itself.
sealed partial class Desktop
{
    /// The pointer of this assistant. Every assistant has its own.
    public readonly WorkerPointer Cursor = new();
    /// Names this assistant beside its pointer when several work at once.
    public string? WorkerLabel { get; set; }
    public Action? FlightChanged;
    /// Where the pointer rests, in interface units on the whole desktop.
    public Func<Point>? Origin;
    public bool Guiding => Cursor.Flight != null;
    FlightStage? stage;
    bool watching;

    public void Clear() => Cursor.ClearCursor();

    public static Shape.Path Arrow(double side = 19, double outline = 1.6) => new()
    {
        Data = PointerShape(side), Fill = Brushes.Black, Stroke = Brushes.White, StrokeThickness = outline,
        StrokeLineJoin = PenLineJoin.Round, Width = side, Height = side, IsHitTestVisible = false
    };

    static Geometry PointerShape(double side)
    {
        var shape = Geometry.Parse(Pointer.Path(new CGRect(0, 0, side, side)));
        shape.Freeze();
        return shape;
    }

    /// Pixels per interface unit.
    double Scale() => OverlayWindow.Scale;
    CGRect DisplayPixels => new(Screen.Left, Screen.Top, Screen.Width, Screen.Height);

    /// Flies this assistant's pointer to a step and clears it after `duration` seconds.
    public void Show(Step step, double? duration = 6.5)
    {
        if (!watching)
        {
            watching = true;
            Cursor.Changed += Sync;
        }
        double scale = Scale();
        var size = new CGSize(Screen.Width / scale, Screen.Height / scale);
        Cursor.AvailableSize = size;
        Cursor.CursorHome = Origin?.Invoke() is Point origin
            ? new(origin.X - Screen.Left / scale, origin.Y - Screen.Top / scale)
            : new(size.Width / 2, 70);
        Cursor.Fly(step, size, duration);
    }

    // Draws whatever the pointer state now says: a new flight, a changed target or nothing.
    void Sync()
    {
        stage?.Dismiss();
        stage = null;
        if (Cursor.Flight is { } flight)
        {
            double scale = Scale();
            stage = new FlightStage(flight with { WorkerLabel = WorkerLabel }, DisplayPixels, scale,
                new CGSize(Screen.Width / scale, Screen.Height / scale));
        }
        FlightChanged?.Invoke();
    }

    public void MarkWindow(nint hwnd)
    {
        if (!GetWindowRect(hwnd,out var rect)) return;
        var clip = Drawing.Rectangle.Intersect(Screen,Drawing.Rectangle.FromLTRB(rect.L,rect.T,rect.R,rect.B));
        if (clip.Width < 60 || clip.Height < 60) return;
        Show(new("highlight","",(clip.X-Screen.X+4.0)/Screen.Width,(clip.Y-Screen.Y+4.0)/Screen.Height,
            (clip.Width-8.0)/Screen.Width,(clip.Height-8.0)/Screen.Height));
    }

    /// Creates the overlay windows ahead of the first flight, while the interface is idle.
    public static void WarmGuidance() => Overlay.Warm();

#if DEBUG
    /// The windows of the current flight in screen pixels: pointer, highlight, callout.
    internal (nint Handle, CGRect Pixels)[] GuideWindows => stage?.Windows ?? Array.Empty<(nint, CGRect)>();
#endif

    // One flight on screen. It follows the display clock until the flight settles, then rests.
    sealed class FlightStage
    {
        static readonly Brush cyan = Ink("#32ADE6"), cyanFill = Ink("#1F32ADE6");
        static readonly Brush halo = Halo();
        static readonly Geometry arrow = PointerShape(FlightPose.PointerSide);
        const double Reach = FlightWindows.PointerReach;

        readonly Flight flight;
        readonly CGRect display;
        readonly double scale;
        readonly CGSize bounds;
        readonly bool reduce = Reduce;
        readonly Overlay pointer;
        readonly Overlay? highlight, callout;
        readonly ScaleTransform stretch = new(), haloScale = new(), ringScale = new();
        readonly RotateTransform turn = new();
        readonly TranslateTransform dotMove = new();
        readonly RectangleGeometry noteClip = new();
        Shape.Ellipse? glow;
        FrameworkElement? ring, calloutRoot, highlightRoot, dot;
        Shape.Shape? border;
        Shape.Shape[] arrowMain = Array.Empty<Shape.Shape>(), arrowArm = Array.Empty<Shape.Shape>();
        double labelWidth, borderLength, arrowLength, noteWidth, noteHeight;
        // The flight is timed from its first drawn frame, so building it never eats the start of the motion.
        double? began;
        bool ticking;

        public FlightStage(Flight flight, CGRect display, double scale, CGSize bounds)
        {
            this.flight = flight;
            this.display = display;
            this.scale = scale;
            this.bounds = bounds;
            var first = FlightPose.At(flight, 0, reduce);
            var content = PointerContent();
            if (flight.Highlight is CGRect box)
                highlight = Overlay.Rent(HighlightContent(box), Pixels(FlightWindows.HighlightFrame(box)));
            if (flight.Callout is { Length: > 0 } note) callout = CalloutOverlay(note);
            pointer = Overlay.Rent(content, Pixels(FlightWindows.PointerFrame(first.Point, labelWidth)));
            Apply(first);
            if (!reduce)
            {
                ticking = true;
                FrameClock.Add(Frame);
            }
        }

        CGRect Pixels(CGRect local) => FlightWindows.ToPixels(local, display, scale);

        public (nint, CGRect)[] Windows => new[] { pointer, highlight, callout }.Where(o => o != null)
            .Select(o => (o!.Handle, o.Placed)).ToArray();

        void Frame(double now)
        {
            began ??= now;
            double elapsed = now - began.Value;
            Apply(FlightPose.At(flight, Math.Min(elapsed, flight.SettledElapsed), false));
            if (elapsed >= flight.SettledElapsed) Rest();
        }

        void Rest()
        {
            if (!ticking) return;
            ticking = false;
            FrameClock.Remove(Frame);
        }

        /// Fades everything out the way a pointer leaves on the Mac, then returns the windows.
        public void Dismiss()
        {
            Rest();
            foreach (var overlay in new[] { pointer, highlight, callout }) overlay?.Release(!reduce);
        }

        // Only transforms, opacity, a clip and dash offsets change per frame. Nothing here causes layout.
        void Apply(FlightPose pose)
        {
            pointer.Place(Pixels(FlightWindows.PointerFrame(pose.Point, labelWidth)));
            stretch.ScaleX = pose.ScaleX;
            stretch.ScaleY = pose.ScaleY;
            turn.Angle = pose.Rotation * 180 / Math.PI;
            if (glow != null)
            {
                haloScale.ScaleX = haloScale.ScaleY = pose.HaloScale;
                glow.Opacity = pose.HaloOpacity;
            }
            if (ring != null)
            {
                ring.Opacity = pose.ShowClick ? pose.ClickOpacity : 0;
                ringScale.ScaleX = ringScale.ScaleY = pose.ClickScale;
            }
            if (highlightRoot != null && border != null)
            {
                highlightRoot.Opacity = pose.HighlightOpacity;
                Trim(border, borderLength, pose.Pulse);
            }
            if (calloutRoot != null && dot != null)
            {
                calloutRoot.Opacity = pose.ShowCallout ? 1 : 0;
                var (main, arm) = FlightWindows.ArrowTrim(arrowLength, pose.ShowCallout ? pose.Pulse : 0);
                foreach (var line in arrowMain) Trim(line, arrowLength, main);
                foreach (var line in arrowArm) Trim(line, FlightWindows.ArrowArm, arm);
                double shown = pose.NoteProgress * noteWidth;
                noteClip.Rect = pose.NoteProgress <= 0 ? Rect.Empty
                    : new Rect(-14, -14, shown + (pose.NoteProgress >= 1 ? 28 : 14), noteHeight + 28);
                dotMove.X = shown - 5.5;
                dot.Opacity = 1 - pose.Fade;
            }
        }

        // Draws the first `fraction` of a stroke by sliding one long dash along it.
        static void Trim(Shape.Shape line, double length, double fraction)
        {
            double unit = Math.Max(0.1, line.StrokeThickness), dash = length / unit + 2;
            if (line.StrokeDashArray == null || line.StrokeDashArray.Count == 0) line.StrokeDashArray = new DoubleCollection { dash, dash };
            line.StrokeDashOffset = fraction >= 1 ? 0 : dash - length / unit * Math.Max(0, fraction);
            line.Visibility = fraction <= 0 ? Visibility.Hidden : Visibility.Visible;
        }

        static Brush Halo()
        {
            var brush = new RadialGradientBrush { RadiusX = .5, RadiusY = .5 };
            brush.GradientStops.Add(new(Color.FromArgb(217, 255, 255, 255), 2.0 / 22));
            brush.GradientStops.Add(new(Color.FromArgb(46, 0, 0, 0), 12.0 / 22));
            brush.GradientStops.Add(new(Color.FromArgb(0, 0, 0, 0), 1));
            brush.Freeze();
            return brush;
        }

        static void Put(Canvas canvas, FrameworkElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            canvas.Children.Add(element);
        }

        Canvas PointerContent()
        {
            var canvas = new Canvas { IsHitTestVisible = false };
            double center = Reach + FlightPose.PointerOffset;
            if (flight.Halo)
            {
                glow = new Shape.Ellipse { Width = FlightPose.HaloSide, Height = FlightPose.HaloSide, Fill = halo,
                    RenderTransformOrigin = new(.5, .5), RenderTransform = haloScale };
                Put(canvas, glow, center - FlightPose.HaloSide / 2, center - FlightPose.HaloSide / 2);
            }
            if (flight.Click)
            {
                if (reduce)
                {
                    // A still ring instead of an expanding one.
                    var still = new Grid { Width = FlightPose.ReducedClickSide, Height = FlightPose.ReducedClickSide };
                    still.Children.Add(new Shape.Ellipse { Stroke = Ink("#8C000000"), StrokeThickness = 2 });
                    still.Children.Add(new Shape.Ellipse { Stroke = Ink("#CCFFFFFF"), StrokeThickness = 1 });
                    ring = still;
                }
                else
                {
                    ring = new Shape.Ellipse { Width = FlightPose.ClickSide, Height = FlightPose.ClickSide, Stroke = cyan,
                        StrokeThickness = 3, RenderTransformOrigin = new(.5, .5), RenderTransform = ringScale };
                }
                Put(canvas, ring, Reach - ring.Width / 2, Reach - ring.Height / 2);
            }
            // The arrow stretches along its path and turns into it, both from its tip.
            var body = new Canvas { RenderTransform = new TransformGroup { Children = { stretch, turn } } };
            body.Children.Add(new Shape.Path { Data = arrow, Stroke = Ink("#30000000"), StrokeThickness = 4,
                StrokeLineJoin = PenLineJoin.Round, RenderTransform = new TranslateTransform(0, 2) });
            body.Children.Add(new Shape.Path { Data = arrow, Fill = Brushes.Black, Stroke = Brushes.White,
                StrokeThickness = FlightPose.PointerOutline, StrokeLineJoin = PenLineJoin.Round });
            double corner = center - FlightPose.PointerSide / 2;
            Put(canvas, body, corner, corner);
            if (flight.WorkerLabel is { Length: > 0 } name)
            {
                var label = new Border
                {
                    Background = Ink("#C7000000"), BorderBrush = Ink("#8CFFFFFF"), BorderThickness = new(1),
                    CornerRadius = new(11), Padding = new(7, 3, 7, 3), MaxWidth = FlightWindows.MaxLabelWidth,
                    Child = new TextBlock { Text = name, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                        FontFamily = new("Segoe UI"), TextTrimming = TextTrimming.CharacterEllipsis }
                };
                label.Measure(new Size(FlightWindows.MaxLabelWidth, 60));
                labelWidth = label.DesiredSize.Width;
                Put(canvas, label, Reach + FlightPose.LabelOffsetX - labelWidth / 2, Reach + FlightPose.LabelOffsetY - label.DesiredSize.Height / 2);
            }
            return canvas;
        }

        Grid HighlightContent(CGRect box)
        {
            double radius = FlightPose.HighlightRadius, stroke = FlightPose.HighlightStroke;
            double width = Math.Abs(box.Width), height = Math.Abs(box.Height);
            // The stroke is centered on the edge of the box, the way the Mac draws it.
            border = new Shape.Rectangle { Margin = new(4 - stroke / 2), RadiusX = radius + stroke / 2, RadiusY = radius + stroke / 2,
                Stroke = cyan, StrokeThickness = stroke };
            double r = Math.Min(radius, Math.Min(width, height) / 2);
            borderLength = 2 * (width + height) - 8 * r + 2 * Math.PI * r;
            var root = new Grid { IsHitTestVisible = false, Opacity = 0 };
            root.Children.Add(new Shape.Rectangle { Margin = new(4), RadiusX = radius, RadiusY = radius, Fill = cyanFill });
            root.Children.Add(border);
            highlightRoot = root;
            return root;
        }

        Overlay CalloutOverlay(string text)
        {
            var body = new Border
            {
                Background = Ink("#F2FFFFFF"), CornerRadius = new(10), Padding = new(12),
                Child = new TextBlock { Text = text, FontSize = 16, FontFamily = new("Segoe UI"), Foreground = Brushes.Black,
                    TextWrapping = TextWrapping.Wrap, MaxWidth = 244, LineHeight = 21, MaxHeight = 105,
                    TextTrimming = TextTrimming.CharacterEllipsis }
            };
            body.Measure(new Size(268, 400));
            noteWidth = body.DesiredSize.Width;
            noteHeight = body.DesiredSize.Height;
            var point = flight.Target;
            var layout = FlightGeometry.CalloutLayout(point, bounds);
            var frame = FlightWindows.CalloutFrame(layout, point, bounds, new CGSize(noteWidth, noteHeight));
            Point Local(CGPoint p) => new(p.X - frame.X, p.Y - frame.Y);
            double dx = point.X < Math.Max(1, bounds.Width) / 2 ? 1 : -1, dy = point.Y < Math.Max(1, bounds.Height) / 2 ? 1 : -1;

            var canvas = new Canvas { IsHitTestVisible = false, Opacity = 0 };
            var curve = new PathGeometry { Figures = { new PathFigure(Local(layout.ArrowStart), new PathSegment[]
            {
                new QuadraticBezierSegment(Local(layout.ArrowControl), Local(layout.ArrowTip), true),
                new LineSegment(Local(new(layout.ArrowTip.X + dx * FlightWindows.ArrowArm, layout.ArrowTip.Y)), true)
            }, false) } };
            var arm = new LineGeometry(Local(layout.ArrowTip), Local(new(layout.ArrowTip.X, layout.ArrowTip.Y + dy * FlightWindows.ArrowArm)));
            curve.Freeze();
            arm.Freeze();
            arrowLength = FlightWindows.ArrowLength(layout);
            Shape.Shape Line(Geometry data, Brush brush, double thickness) => new Shape.Path
            {
                Data = data, Stroke = brush, StrokeThickness = thickness, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Visibility = Visibility.Hidden
            };
            // A wide faint stroke under the white one stands in for a blurred shadow.
            arrowMain = new[] { Line(curve, Ink("#40000000"), 8), Line(curve, Brushes.White, 4) };
            arrowArm = new[] { Line(arm, Ink("#40000000"), 8), Line(arm, Brushes.White, 4) };
            foreach (var line in new[] { arrowMain[0], arrowArm[0], arrowMain[1], arrowArm[1] }) canvas.Children.Add(line);

            var revealed = new Grid { Clip = noteClip };
            revealed.Children.Add(new Border { Margin = new(-5, -2, -5, -8), CornerRadius = new(15), Background = Ink("#0A000000") });
            revealed.Children.Add(new Border { Margin = new(-2, 1, -2, -5), CornerRadius = new(12), Background = Ink("#12000000") });
            revealed.Children.Add(body);
            var writer = new Shape.Ellipse { Width = 11, Height = 11, Fill = Brushes.Black, RenderTransform = dotMove,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            dot = writer;
            var host = new Grid { Width = noteWidth, Height = noteHeight };
            host.Children.Add(revealed);
            host.Children.Add(writer);
            Put(canvas, host, layout.NoteCenter.X - noteWidth / 2 - frame.X, layout.NoteCenter.Y - noteHeight / 2 - frame.Y);
            calloutRoot = canvas;
            return Overlay.Rent(canvas, Pixels(frame));
        }
    }

    // A small transparent window that never takes clicks, focus or a place in the taskbar.
    // Windows are reused, because creating one stalls the interface for tens of milliseconds.
    // It is a layered window on purpose: Windows refuses to make a window drawn by WPF
    // click-through in any other way, and at this size a layered window costs next to nothing.
    sealed class Overlay
    {
        const int Keep = 6;
        static readonly List<Overlay> pool = new();
        static bool rehearsed;
        readonly Window window;
        bool released;
        public nint Handle { get; }
        public CGRect Placed { get; private set; }

        Overlay()
        {
            window = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
                Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
                Focusable = false, IsHitTestVisible = false, Left = Away.X, Top = Away.Y, Width = 8, Height = 8,
                WindowStartupLocation = WindowStartupLocation.Manual, Title = "Doom's Magic guidance"
            };
            Handle = new WindowInteropHelper(window).EnsureHandle();
            SetWindowLong(Handle, -20, GetWindowLong(Handle, -20) | 0x20 | 0x08000000 | 0x80);
            Exclude(Handle);
            // Stay shown, empty and off every display. Showing a window is what stalls, moving one is free.
            Place(Away, false);
            window.Show();
        }

        static readonly CGRect Away = new(-32000, -32000, 8, 8);

        public static Overlay Rent(UIElement content, CGRect pixels)
        {
            Overlay? overlay = null;
            // Prefer a window that already has the right size: moving one is free, resizing one redraws it.
            int match = pool.FindLastIndex(o => o.Placed.Size == pixels.Size);
            if (match < 0) match = pool.Count - 1;
            if (match >= 0)
            {
                overlay = pool[match];
                pool.RemoveAt(match);
            }
            overlay ??= new Overlay();
            overlay.released = false;
            overlay.window.Content = content;
            overlay.Place(pixels, true);
            return overlay;
        }

        public static void Warm()
        {
            if (pool.Count >= 3) return;
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (pool.Count >= 3) { Rehearse(); return; }
                pool.Add(new Overlay());
                Warm();
            });
        }

        // Plays one complete flight off every display, so the first real one starts
        // with its code compiled, its text measured and its brushes made.
        static void Rehearse()
        {
            if (rehearsed) return;
            rehearsed = true;
            var flight = new Flight(new(100, 100), new(400, 300))
            {
                Duration = 0.05, Click = true, Callout = "Doom's Magic", WorkerLabel = "Doom's Magic",
                Highlight = new CGRect(400, 300, 200, 100)
            };
            var stage = new FlightStage(flight, new(Away.X, Away.Y, 2000, 1500), 1, new(2000, 1500));
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            timer.Tick += (_, _) => { timer.Stop(); stage.Dismiss(); };
            timer.Start();
        }

        /// Moves the window in whole screen pixels. A move never redraws its content.
        /// `raise` also lifts it above every other topmost window.
        public void Place(CGRect pixels, bool raise = false)
        {
            if (pixels == Placed && !raise) return;
            bool sized = pixels.Size != Placed.Size;
            Placed = pixels;
            GuideNative.SetWindowPos(Handle, raise ? -1 : 0, (int)pixels.X, (int)pixels.Y, (int)pixels.Width, (int)pixels.Height,
                0x0010u | (raise ? 0u : 0x0004u) | (sized ? 0u : 0x0001u));
        }

        public void Release(bool fade)
        {
            if (released) return;
            released = true;
            if (fade && window.Content is UIElement content)
                EaseOut(content, UIElement.OpacityProperty, 0, Motion.CursorRemovalDuration, done: Empty);
            else Empty();
        }

        // Show one empty frame before leaving, so a reused window never flashes what it held last.
        void Empty()
        {
            window.Content = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!released) return;
                // Park it at its current size, ready for the next pointer, highlight or note of that size.
                Place(new CGRect(Away.X, Away.Y, Placed.Width, Placed.Height));
                if (pool.Count < Keep) pool.Add(this);
                else window.Close();
            };
            timer.Start();
        }
    }
}

file static class GuideNative
{
    [DllImport("user32")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
