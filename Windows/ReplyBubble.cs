using System.Windows.Automation;
using System.Windows.Input;
using Curve = System.Windows.Shapes.Path;
using Ellipse = System.Windows.Shapes.Ellipse;
using Drawing = System.Drawing;

namespace DoomsMagic;

/// The reply bubble. It writes itself on from the left behind a moving dot, keeps its
/// text through every restyle and scales as one surface so letters never clip mid-zoom.
sealed partial class Bubble : Grid
{
    readonly Border body = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new("Segoe UI") };
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    readonly Grid dot = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false, Opacity = 0 };
    readonly Ellipse dotFill = new(), dotInk = new() { Margin = new(3) };
    // A long reply scrolls under the wheel. A slim bar in the reply's own ink shows where it is.
    readonly Border thumb = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    readonly TranslateTransform thumbSlide = new();
    readonly Grid page = new();
    readonly Button close;
    readonly ScaleTransform zoom = new(1, 1);
    DateTimeOffset settled = DateTimeOffset.MinValue;
    int revealRun;

    public Reply? Reply { get; private set; }
    public string Words => Reply?.Text ?? "";
    public ReplyStyle StyleInfo => Reply?.Style ?? new();
    /// The laid out size of the pill, before any zoom in flight.
    public CGSize Surface { get; private set; }
    /// The scale the latest size change started from, relative to where it settles.
    public double ZoomFrom { get; private set; } = 1;
    /// Raised when the person dismisses the reply from the bubble itself.
    public event Action? Dismissed;

    public Bubble()
    {
        Margin = new(13, 9, 13, 6);
        HorizontalAlignment = HorizontalAlignment.Center;
        RenderTransformOrigin = new(.5, 0);
        RenderTransform = zoom;
        scroll.Content = label;
        scroll.ScrollChanged += (_, _) => PlaceThumb();
        thumb.RenderTransform = thumbSlide;
        page.Children.Add(scroll);
        page.Children.Add(thumb);
        body.Child = page;
        dot.Children.Add(dotFill);
        dot.Children.Add(dotInk);
        close = CloseButton("Dismiss reply", () => Dismiss());
        Children.Add(body);
        Children.Add(dot);
        Children.Add(close);
        MouseEnter += (_, _) => Hover(true);
        MouseLeave += (_, _) => Hover(false);
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Copy reply", () => { try { Clipboard.SetText(Words); } catch (Exception) { } }));
        menu.Items.Add(MenuEntry("Dismiss", () => Dismiss()));
        ContextMenu = menu;
        Visibility = Visibility.Collapsed;
    }

    static MenuItem MenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// The small dark circle with a white cross that appears while the pointer is over a reply or a note.
    internal static Button CloseButton(string name, Action action)
    {
        var cross = new Curve { Data = Geometry.Parse("M5,5 L11,11 M11,5 L5,11"), Stroke = Brushes.White,
            StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        var face = new Grid { Width = 16, Height = 16 };
        face.Children.Add(new Ellipse { Fill = new SolidColorBrush(Color.FromArgb(217, 0, 0, 0)) });
        face.Children.Add(cross);
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var plate = new FrameworkElementFactory(typeof(Border));
        plate.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        plate.AppendChild(presenter);
        template.VisualTree = plate;
        var button = new Button { Content = face, Template = template, Width = 24, Height = 24, Margin = new(-8, -8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.Hand, Focusable = false, Opacity = 0, IsHitTestVisible = false };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    internal static Color Tint(uint rgb, double opacity = 1) =>
        Color.FromArgb((byte)Math.Round(255 * opacity), (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    void Hover(bool over)
    {
        close.IsHitTestVisible = over;
        if (Animate) close.BeginAnimation(OpacityProperty, new DoubleAnimation(over ? 1 : 0, TimeSpan.FromMilliseconds(140))
            { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        else close.Opacity = over ? 1 : 0;
    }

    /// Removes the reply and tells whoever owns it.
    public void Dismiss()
    {
        Clear();
        Dismissed?.Invoke();
    }

    public void Clear()
    {
        revealRun++;
        Reply = null;
        settled = DateTimeOffset.MinValue;
        body.Clip = null;
        dot.BeginAnimation(OpacityProperty, null);
        dot.Opacity = 0;
        label.Text = "";
        Surface = CGSize.Zero;
        Visibility = Visibility.Collapsed;
    }

    /// Shows words in a style. The same words with another style restyle the reply that is
    /// already there, so its text and earlier edits stay. Empty words remove it.
    public void Write(string words, ReplyStyle? style = null)
    {
        if (words.Length == 0) { Clear(); return; }
        var wanted = style ?? new();
        if (Reply is Reply current && current.Text == words)
        {
            // Nothing new keeps the reveal and zoom already on screen, as on the Mac.
            if (current.Style != wanted) Show(current.Styled(wanted));
            return;
        }
        Show(new Reply(words).Styled(wanted));
    }

    /// Shows a reply as laid out for a display of this size, in device-independent units.
    public void Show(Reply reply, CGSize? screen = null)
    {
        var previous = Reply;
        Reply = reply;
        var display = screen ?? new CGSize(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
        var style = reply.Style;
        double size = style.Size;
        var limit = ReplyBubble.TextLimit(reply, display);
        double width = limit.Width;
        if (!double.IsInfinity(MaxWidth)) width = Math.Max(40, Math.Min(width, MaxWidth - 30 * size));
        var fill = Tint(style.Fill);
        var ink = Tint(style.Ink);

        label.Text = reply.Text;
        label.FontSize = 19 * size;
        label.FontWeight = WindowsText.Weight(ReplyBubble.Weight(style));
        label.FontStyle = style.Italic == true ? FontStyles.Italic : FontStyles.Normal;
        label.TextDecorations = style.Underline == true ? TextDecorations.Underline : null;
        label.Foreground = new SolidColorBrush(ink);
        scroll.Width = width;
        scroll.MaxHeight = limit.Height;
        scroll.ScrollToTop();
        thumb.Width = Math.Max(3, 3 * size);
        thumb.CornerRadius = new(thumb.Width / 2);
        thumb.Margin = new(0, 0, -9 * size, 0);
        thumb.Background = new SolidColorBrush(Tint(style.Ink, 0.5));
        body.Background = new SolidColorBrush(fill);
        body.Effect ??= CoachingShadow.Make(0.14, 12, 3);
        body.CornerRadius = new(21 * size);
        body.Padding = new(15 * size, 9 * size, 15 * size, 9 * size);
        double diameter = 16 * Math.Min(1.6, size);
        dot.Width = dot.Height = diameter;
        dotFill.Fill = body.Background;
        dotInk.Fill = label.Foreground;
        Visibility = Visibility.Visible;

        // The page keeps its last size until a layout pass, so measure it afresh with the new text.
        page.InvalidateMeasure();
        body.InvalidateMeasure();
        body.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Surface = new CGSize(body.DesiredSize.Width, body.DesiredSize.Height);
        dot.Margin = new(0, Math.Max(0, (Surface.Height - diameter) / 2), 0, 0);

        if (previous == null || previous.Reveal != reply.Reveal) WriteOn(diameter);
        else if (body.Clip != null) FinishWriteOn();
        if (settled != reply.ZoomStart)
        {
            settled = reply.ZoomStart;
            // A reply that shrinks starts no larger than the display can hold.
            double from = reply.ZoomFrom / size;
            double room = Math.Min((display.Width - 64) / Math.Max(1, Surface.Width), (display.Height - 40) / Math.Max(1, Surface.Height));
            ZoomFrom = from > 1 ? Math.Max(1, Math.Min(from, room)) : from;
            Zoom(ZoomFrom);
        }
    }

    void PlaceThumb()
    {
        bool needed = scroll.ScrollableHeight > 0.5 && scroll.ExtentHeight > 0;
        thumb.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        if (!needed) return;
        thumb.Height = Math.Max(12, scroll.ViewportHeight * scroll.ViewportHeight / scroll.ExtentHeight);
        thumbSlide.Y = (scroll.ViewportHeight - thumb.Height) * scroll.VerticalOffset / scroll.ScrollableHeight;
    }

    // The fill wipes in from the left while a dot leads the edge, then the dot shrinks away.
    void WriteOn(double diameter)
    {
        int run = ++revealRun;
        dot.BeginAnimation(OpacityProperty, null);
        dotInk.BeginAnimation(OpacityProperty, null);
        if (!Animate)
        {
            body.Clip = null;
            dot.Opacity = 0;
            return;
        }
        double width = Surface.Width, height = Surface.Height, radius = body.CornerRadius.TopLeft;
        var easeInOut = new KeySpline(.42, 0, .58, 1);
        var duration = TimeSpan.FromMilliseconds(420);
        var clip = new RectangleGeometry(new Rect(0, 0, 16, height), radius, radius);
        body.Clip = clip;
        var wipe = new RectAnimationUsingKeyFrames { Duration = duration };
        wipe.KeyFrames.Add(new DiscreteRectKeyFrame(new Rect(0, 0, 16, height), KeyTime.FromTimeSpan(TimeSpan.Zero)));
        wipe.KeyFrames.Add(new SplineRectKeyFrame(new Rect(0, 0, width, height), KeyTime.FromTimeSpan(duration), easeInOut));
        wipe.Completed += (_, _) => { if (body.Clip == clip) body.Clip = null; };
        clip.BeginAnimation(RectangleGeometry.RectProperty, wipe);

        var travel = new TranslateTransform();
        var shrink = new ScaleTransform(1, 1);
        var moves = new TransformGroup();
        moves.Children.Add(shrink);
        moves.Children.Add(travel);
        dot.RenderTransformOrigin = new(.5, .5);
        dot.RenderTransform = moves;
        dot.Opacity = 1;
        var slide = new DoubleAnimationUsingKeyFrames { Duration = duration };
        slide.KeyFrames.Add(new SplineDoubleKeyFrame(width + 4, KeyTime.FromTimeSpan(duration), easeInOut));
        travel.BeginAnimation(TranslateTransform.XProperty, slide);
        var fade = new DoubleAnimationUsingKeyFrames { Duration = duration };
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new SplineDoubleKeyFrame(0, KeyTime.FromTimeSpan(duration), easeInOut));
        dotInk.BeginAnimation(OpacityProperty, fade);
        var leave = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
            { BeginTime = TimeSpan.FromMilliseconds(1650), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        leave.Completed += (_, _) => { if (run == revealRun) { dot.BeginAnimation(OpacityProperty, null); dot.Opacity = 0; } };
        shrink.BeginAnimation(ScaleTransform.ScaleXProperty, leave);
        shrink.BeginAnimation(ScaleTransform.ScaleYProperty, leave);
    }

    // A restyle that changes the layout while the fill is still wiping in shows the whole reply at once.
    void FinishWriteOn()
    {
        body.Clip = null;
        dotInk.BeginAnimation(OpacityProperty, null);
        dotInk.Opacity = 0;
        if (dot.RenderTransform is TransformGroup { Children: [_, TranslateTransform travel] })
        {
            travel.BeginAnimation(TranslateTransform.XProperty, null);
            travel.X = Surface.Width + 4;
        }
    }

    // Lay out the destination once, then scale the whole surface around its top center.
    // Interpolating the font and clip separately can clip letters during a large jump.
    void Zoom(double from)
    {
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        zoom.ScaleX = zoom.ScaleY = 1;
        if (!Animate || Math.Abs(from - 1) < 0.001) return;
        var grow = new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(360)) { EasingFunction = new Smoothstep() };
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    /// How long a size change takes to settle, with a little room for the last frame.
    public static readonly TimeSpan ZoomTime = TimeSpan.FromMilliseconds(390);

    public static CGSize EstimatedSize(Reply reply, CGSize screen) => ReplyBubble.EstimatedSize(reply, screen);

    sealed class Smoothstep : EasingFunctionBase
    {
        public Smoothstep() { EasingMode = EasingMode.EaseIn; }
        protected override double EaseInCore(double t) => t * t * (3 - 2 * t);
        protected override Freezable CreateInstanceCore() => new Smoothstep();
    }
}

/// A reply on its own small window, for replies that are asked to sit somewhere on the
/// display: "put it on the bottom", "top left". The window hugs the bubble, never takes
/// focus and stays out of captures.
sealed class ReplyOverlay
{
    const double padX = 32, padTop = 22, padBottom = 14;
    readonly Canvas canvas = new();
    OverlayWindow? window;
    int run;

    public Bubble Bubble { get; } = new() { Margin = new(0), HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top };
    public Reply? Reply => Bubble.Reply;
    public bool IsOpen => window != null;
    /// When set before the first reply, clicks fall through to whatever is underneath.
    public bool ClickThrough { get; init; }
    /// Where the bubble rests on the display, in device-independent units from the display's corner.
    public CGRect Frame { get; private set; }
    public nint Handle => window?.Handle ?? 0;
    public event Action? Dismissed;

    public ReplyOverlay()
    {
        canvas.Children.Add(Bubble);
        Bubble.Dismissed += () => { Close(); Dismissed?.Invoke(); };
    }

    /// Shows or restyles the reply on a display given in screen pixels.
    public void Show(Reply reply, Drawing.Rectangle display)
    {
        double scale = OverlayWindow.Scale;
        var screen = new CGSize(display.Width / scale, display.Height / scale);
        var origin = new CGPoint(display.Left / scale, display.Top / scale);
        Bubble.Show(reply, screen);
        var size = Bubble.Surface;
        var placement = reply.Style.Placement ?? ReplyPlacement.Top;
        Frame = AnnotationLayout.Clamped(AnnotationLayout.Origin(placement, size, screen), size, screen);

        // While a zoom is in flight the surface may be larger than where it settles.
        double from = Animate ? Math.Max(1, Bubble.ZoomFrom) : 1;
        bool zooming = from > 1.001 && (DateTimeOffset.Now - reply.ZoomStart) < Bubble.ZoomTime;
        var reach = zooming
            ? new CGRect(Frame.MidX - Frame.Width * from / 2, Frame.Y, Frame.Width * from, Frame.Height * from).Union(Frame)
            : Frame;
        Place(reach, origin);
        if (window == null)
        {
            window = new OverlayWindow(canvas, ClickThrough);
            Place(reach, origin);
            window.Show();
        }
        int current = ++run;
        if (zooming) _ = Settle(current, origin);
    }

    async Task Settle(int current, CGPoint origin)
    {
        await Task.Delay(Bubble.ZoomTime);
        if (current == run && window != null) Place(Frame, origin);
    }

    void Place(CGRect reach, CGPoint origin)
    {
        var outer = new CGRect(origin.X + reach.X - padX, origin.Y + reach.Y - padTop,
            reach.Width + 2 * padX, reach.Height + padTop + padBottom);
        Canvas.SetLeft(Bubble, Frame.X - reach.X + padX);
        Canvas.SetTop(Bubble, Frame.Y - reach.Y + padTop);
        window?.Place(outer);
    }

    public void Close()
    {
        run++;
        var closing = window;
        window = null;
        if (closing == null) return;
        closing.Content = null;
        closing.Close();
        Bubble.Clear();
    }
}

#if DEBUG
partial class Bubble
{
    const string sample = "Yes, I can hear you. The quarterly numbers are ready whenever you want to go through them together.";

    // Where the pill is drawn right now inside its window, zoom included.
    Rect Drawn(Window window) => body.TransformToAncestor(window).TransformBounds(new Rect(body.RenderSize));

    static bool Within(Rect inner, Window window) =>
        inner.Left >= -0.5 && inner.Top >= -0.5 && inner.Right <= window.ActualWidth + 0.5 && inner.Bottom <= window.ActualHeight + 0.5;

    // Every line is either in view or can be scrolled to, and no line is wider than the pill.
    bool Legible => label.ActualWidth <= scroll.ViewportWidth + 1 &&
        (label.ActualHeight <= scroll.ViewportHeight + 1 || scroll.ScrollableHeight > 0);

    static bool OnDisplay(ReplyOverlay overlay, Drawing.Rectangle display)
    {
        double scale = OverlayWindow.Scale;
        var frame = overlay.Frame;
        return frame.MinX >= 0 && frame.MinY >= 0 && frame.MaxX <= display.Width / scale + 0.5 && frame.MaxY <= display.Height / scale + 0.5;
    }

    [Check]
    static async Task EnlargeWithoutClipping()
    {
        var display = Forms.Screen.PrimaryScreen!.Bounds;
        var overlay = new ReplyOverlay();
        try
        {
            var reply = new Reply(sample);
            overlay.Show(reply, display);
            await Task.Delay(120);
            var window = Window.GetWindow(overlay.Bubble)!;
            var cut = new List<string>();
            foreach (string request in new[] { "Can you make it way bigger?", "make it bigger", "make it smaller" })
            {
                reply = reply.Styled(reply.Edit(request)!.Style!);
                overlay.Show(reply, display);
                await Task.Delay(150);
                window.UpdateLayout();
                if (!Within(overlay.Bubble.Drawn(window), window))
                    cut.Add($"{request} {overlay.Bubble.Drawn(window)} in {window.ActualWidth}x{window.ActualHeight}");
                // The zoom settles over 360 ms; a busy runner may take longer, so wait for it rather than a fixed time.
                bool settled = await Checks.Until(() => Math.Abs(overlay.Bubble.zoom.ScaleX - 1) < 0.0001 &&
                    Math.Abs(window.Width - (overlay.Frame.Width + 64)) < 0.5, 3000);
                if (request == "make it bigger")
                {
                    Checks.Check(settled && reply.Style.Size == 4 && overlay.Bubble.Words == sample && Math.Abs(overlay.Bubble.zoom.ScaleX - 1) < 0.0001,
                        "Two enlargements reach the largest size and keep the words");
                    var b = overlay.Bubble;
                    bool reachable = OnDisplay(overlay, display) && Within(b.Drawn(window), window) && b.Legible;
                    Checks.Check(reachable, "The largest reply stays on the test display with every line in reach" + (reachable ? "" :
                        $": on display {OnDisplay(overlay, display)}, drawn {b.Drawn(window)} in {window.ActualWidth}x{window.ActualHeight}, " +
                        $"label {b.label.ActualWidth:F0}x{b.label.ActualHeight:F0}, viewport {b.scroll.ViewportWidth:F0}x{b.scroll.ViewportHeight:F0}, " +
                        $"scrollable {b.scroll.ScrollableHeight:F0}, surface {b.Surface.Width:F0}x{b.Surface.Height:F0}"));
                    Checks.Check(overlay.Bubble.thumb.IsVisible && overlay.Bubble.scroll.ComputedVerticalScrollBarVisibility != Visibility.Visible &&
                        ((SolidColorBrush)overlay.Bubble.thumb.Background).Color == Tint(reply.Style.Ink, 0.5),
                        "A reply too tall for its pill shows a slim bar in its own ink instead of a system scrollbar");
                    await OverlayWindow.Picture("reply-largest", OverlayWindow.Pixels(window));
                    OverlayWindow.Note($"reply-largest: pill {overlay.Bubble.Surface.Width:F0}x{overlay.Bubble.Surface.Height:F0} on {display.Width}x{display.Height}, scale {OverlayWindow.Scale}");
                }
            }
            Checks.Check(cut.Count == 0, "A reply is never cut by its window while it grows or shrinks" +
                (cut.Count == 0 ? "" : ": " + string.Join("; ", cut)));
            var compact = new Drawing.Rectangle(display.Left, display.Top, Math.Min(640, display.Width), Math.Min(400, display.Height));
            reply = reply.Styled(new ReplyStyle(scale: 4));
            overlay.Show(reply, compact);
            await Task.Delay(520);
            window.UpdateLayout();
            Checks.Check(OnDisplay(overlay, compact) && Within(overlay.Bubble.Drawn(window), window) && overlay.Bubble.Legible,
                "The largest reply also fits a 640 by 400 display");
            double area = window.ActualWidth * window.ActualHeight, whole = display.Width * display.Height / Math.Pow(OverlayWindow.Scale, 2);
            Checks.Check(area < whole && (overlay.Bubble.Surface.Width + 64 >= window.ActualWidth - 1),
                "The reply window hugs the bubble instead of covering the display");
        }
        finally { overlay.Close(); }
    }

    [Check]
    static void ARepeatedWriteKeepsTheReplyOnScreen()
    {
        var bubble = new Bubble();
        var bold = new ReplyStyle(bold: true, scale: 2);
        bubble.Write("Ready", bold);
        var first = bubble.Reply;
        bubble.Write("Ready", bold);
        Checks.Check(first != null && ReferenceEquals(first, bubble.Reply),
            "Writing the same words in the same style again keeps the reply, its reveal and its zoom");
        bubble.Write("Ready", new ReplyStyle(bold: true, scale: 3));
        Checks.Check(bubble.Reply is { Text: "Ready" } restyled && !ReferenceEquals(first, restyled) && restyled.Style.Scale == 3,
            "The same words in a new style restyle the reply that is there");
    }

    [Check]
    static async Task RestyleKeepsText()
    {
        var display = Forms.Screen.PrimaryScreen!.Bounds;
        var overlay = new ReplyOverlay();
        try
        {
            var reply = new Reply("Yes, I can hear you");
            overlay.Show(reply, display);
            var shown = Stopwatch.StartNew();
            var bubble0 = overlay.Bubble;
            var lead = bubble0.dot;
            // After the 0.42 s reveal the dot rests beside the pill, as on the Mac, until it shrinks away at 1.65 s.
            bool written = await Checks.Until(() => bubble0.body.Clip == null && bubble0.dotInk.Opacity < 0.01, 1500);
            bool resting = !Animate || (written && lead.Opacity == 1 && shown.ElapsedMilliseconds < 1650);
            var top = overlay.Frame;
            await OverlayWindow.Picture("reply-plain", OverlayWindow.Pixels(Window.GetWindow(overlay.Bubble)!));
            await Checks.Until(() => lead.Opacity == 0 || shown.ElapsedMilliseconds > 2200, 4000);
            Checks.Check(resting && lead.Opacity == 0,
                "The reveal dot rests beside a written reply, then is gone two seconds after the reply appeared");
            OverlayWindow.Note($"reply-plain: pill {overlay.Bubble.Surface.Width:F0}x{overlay.Bubble.Surface.Height:F0}");
            var red = reply.Styled(reply.Edit("Write that in red")!.Style!);
            overlay.Show(red, display);
            await Checks.Until(() => overlay.Bubble.body.Clip == null, 3000);
            var bubble = overlay.Bubble;
            Checks.Check(bubble.Words == reply.Text && bubble.label.Text == reply.Text && red.Reveal != reply.Reveal &&
                ((SolidColorBrush)bubble.label.Foreground).Color == Tint(0xFF334F) && bubble.body.Clip == null,
                "Writing a reply in red keeps its words and writes them on again");
            await OverlayWindow.Picture("reply-red", OverlayWindow.Pixels(Window.GetWindow(bubble)!));
            var green = red.Styled(red.Edit("change the background to green")!.Style!);
            overlay.Show(green, display);
            await Task.Delay(80);
            double contrast = Math.Abs(ReplyStyle.Brightness(green.Style.Ink) - ReplyStyle.Brightness(green.Style.Fill));
            Checks.Check(bubble.label.Text == reply.Text && ((SolidColorBrush)bubble.body.Background).Color == Tint(0x38DB79) &&
                ((SolidColorBrush)bubble.label.Foreground).Color == Tint(green.Style.Ink) && contrast >= 55,
                "A new background keeps the words and readable contrast");
            var low = green.Styled(green.Edit("Put the text on the bottom")!.Style!);
            overlay.Show(low, display);
            await Task.Delay(80);
            Checks.Check(bubble.label.Text == reply.Text && low.Reveal == green.Reveal &&
                overlay.Frame.MinY > top.MaxY && OnDisplay(overlay, display),
                "Moving a reply to the bottom keeps its words and style");
            await OverlayWindow.Picture("reply-green-bottom", OverlayWindow.Pixels(Window.GetWindow(bubble)!));
            int style = Window.GetWindow(bubble) is OverlayWindow host ? host.ExtendedStyle : 0;
            Checks.Check((style & 0x08000000) != 0 && (style & 0x80) != 0 && OverlayWindow.GetForegroundWindow() != overlay.Handle,
                "The reply window never takes focus");
        }
        finally { overlay.Close(); }
    }

    [Check]
    static async Task DismissRemovesOnlyTheReply()
    {
        var display = Forms.Screen.PrimaryScreen!.Bounds;
        const string document = "Controlled scratch document content";
        var page = new TextBox { Text = document, AcceptsReturn = true };
        var fixture = new Window { Content = page, Width = 360, Height = 180, Left = 80, Top = 300, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Title = "Scratch document" };
        var store = new AnnotationStore();
        var overlay = new ReplyOverlay();
        using var coaching = new CoachingOverlayView(store, () => display);
        fixture.Show();
        try
        {
            var note = store.ShowCoaching(text: "Worker note", title: "Scratch document");
            var reply = new Reply("Yes, I can hear you");
            int dismissed = 0;
            overlay.Dismissed += () => dismissed++;
            overlay.Show(reply, display);
            await Task.Delay(150);
            Checks.Check(reply.Edit("Okay, nice. Um, get rid of that.")?.Dismiss == true && overlay.IsOpen && coaching.WindowCount == 1,
                "A whole dismissal follow-up is recognized while the reply and a note are on screen");
            overlay.Bubble.Dismiss();
            await Task.Delay(120);
            Checks.Check(!overlay.IsOpen && dismissed == 1 && overlay.Reply == null &&
                store.Annotations.Count == 1 && coaching.CardWindow(note.Id) is { IsVisible: true } &&
                page.Text == document && fixture.IsVisible,
                "Dismissing removes only the reply: the note, the document and its window stay");
        }
        finally
        {
            overlay.Close();
            fixture.Close();
        }
    }
}
#endif
