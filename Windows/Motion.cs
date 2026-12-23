using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace DoomsMagic;

static class UI
{
    static readonly bool forced = Environment.GetCommandLineArgs().Contains("--animate");
    static bool? reduceOverride;

    /// False when Windows has animation effects turned off. The interface then shows
    /// each change at once, the way the Mac honors Reduce Motion. --animate overrides it.
    public static bool Animate => !Reduce;
    public static bool Reduce => reduceOverride ?? !(forced || SystemParameters.ClientAreaAnimation);
    /// Raised when the setting changes while Doom's Magic runs.
    public static event Action? MotionChanged;
    /// Forces reduced or full motion, or follows Windows again with null.
    public static void SetReduce(bool? reduce)
    {
        if (reduceOverride == reduce) return;
        reduceOverride = reduce;
        MotionChanged?.Invoke();
    }

    static UI()
    {
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) MotionChanged?.Invoke();
        };
    }

    public static SolidColorBrush Ink(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
    public static Border Pill(UIElement child, string color = "#EBF9FBFE", double pad = 8) =>
        new() { Child = child, Background = Ink(color), CornerRadius = new(22),
            Padding = new(pad,4,pad,4), HorizontalAlignment = HorizontalAlignment.Center,
            BorderBrush = Ink("#88FFFFFF"), BorderThickness = new(1) };
    public static StackPanel Row(params UIElement[] items)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var item in items) panel.Children.Add(item);
        return panel;
    }

    public static Button Btn(string text, Action action, string? tip = null)
    {
        var button = new Button { Content = text, ToolTip = tip, Cursor = Cursors.Hand,
            Padding = new(8,5,8,5), Margin = new(2), Background = Brushes.Transparent,
            BorderThickness = new(0), FontWeight = FontWeights.SemiBold, FontSize = 14,
            Foreground = Ink("#171A20") };
        button.Click += (_, _) => action();
        return button;
    }

    public static Button Glyph(string code, Action action, string tip)
    {
        var button = Btn(code, action, tip);
        button.FontFamily = new("Segoe MDL2 Assets");
        button.FontSize = 17;
        System.Windows.Automation.AutomationProperties.SetName(button,tip);
        ToolTipService.SetShowsToolTipOnKeyboardFocus(button,false);
        return button;
    }

    /// Legacy helper: moves a value from one number to another on a cubic that comes to rest.
    public static void Ease(Animatable obj, DependencyProperty prop, double from, double to, int ms) =>
        FrameClock.Tween(obj, prop, from, to, Animate ? ms / 1000.0 : 0, 0, Motion.CubicOut, null);

    /// Moves a value to `to` on a spring. With reduced motion it is a 0.1 second linear change.
    /// Only use it on transforms, opacity and clips, which never trigger layout.
    public static void Glide(DependencyObject obj, DependencyProperty prop, double to, Spring spring, double? from = null, Action? done = null)
    {
        if (Reduce) FrameClock.Tween(obj, prop, from, to, Motion.ReducedDuration, 0, t => t, done);
        else FrameClock.Tween(obj, prop, from, to, spring.SettlingDuration(), 0, spring.Ease, done);
    }

    /// Fades or moves a value on the ease-out curve, optionally after a delay. Reduced motion shows the end at once.
    public static void EaseOut(DependencyObject obj, DependencyProperty prop, double to, double seconds, double delay = 0, double? from = null, Action? done = null) =>
        FrameClock.Tween(obj, prop, from, to, Reduce ? 0 : seconds, Reduce ? 0 : delay, Motion.EaseOutValue, done);

    /// Stops any motion of a value and puts it at `to` now.
    public static void Settle(DependencyObject obj, DependencyProperty prop, double to) =>
        FrameClock.Tween(obj, prop, null, to, 0, 0, t => t, null);
}

/// The one clock every moving part of the interface follows. It listens to the display
/// only while something moves, and hands each listener the time the frame will be shown.
static class FrameClock
{
    sealed class Running
    {
        public required DependencyObject Target;
        public required DependencyProperty Property;
        public required Func<double, double> Curve;
        public double? From;
        public double To, Duration, Delay;
        public double? Began;
        public Action? Done;
    }

    [ThreadStatic] static List<Action<double>>? listeners;
    [ThreadStatic] static List<Running>? motions;
    [ThreadStatic] static TimeSpan shown;
    [ThreadStatic] static bool listening, moving;

    /// Calls `tick` once per displayed frame with that frame's time in seconds, until removed.
    public static void Add(Action<double> tick)
    {
        listeners ??= new();
        if (listeners.Contains(tick)) return;
        listeners.Add(tick);
        Listen();
    }

    public static void Remove(Action<double> tick)
    {
        if (listeners?.Remove(tick) == true) Listen();
    }

    /// Moves a number property along a curve. The motion is timed from the first frame that
    /// shows it, so a busy moment before that frame never swallows its start.
    public static void Tween(DependencyObject target, DependencyProperty property, double? from, double to,
        double duration, double delay, Func<double, double> curve, Action? done)
    {
        motions ??= new();
        motions.RemoveAll(m => m.Target == target && m.Property == property);
        if (from is double start) target.SetValue(property, start);
        if (duration <= 0 && delay <= 0)
        {
            target.SetValue(property, to);
            done?.Invoke();
            return;
        }
        motions.Add(new() { Target = target, Property = property, Curve = curve, From = from, To = to, Duration = Math.Max(0.001, duration), Delay = delay, Done = done });
        if (!moving)
        {
            moving = true;
            Add(Move);
        }
    }

    static void Move(double now)
    {
        var finished = new List<Running>();
        foreach (var motion in motions!.ToArray())
        {
            motion.Began ??= now;
            double elapsed = now - motion.Began.Value - motion.Delay;
            if (elapsed < 0) continue;
            motion.From ??= (double)motion.Target.GetValue(motion.Property);
            double fraction = elapsed / motion.Duration;
            motion.Target.SetValue(motion.Property, Motion.Tween(motion.From.Value, motion.To, fraction, motion.Curve));
            if (fraction >= 1) finished.Add(motion);
        }
        foreach (var motion in finished)
        {
            // A motion that was replaced while this frame ran is no longer ours to finish.
            if (motions!.Remove(motion)) motion.Done?.Invoke();
        }
        if (motions!.Count == 0)
        {
            moving = false;
            Remove(Move);
        }
    }

    static void Listen()
    {
        bool wanted = listeners is { Count: > 0 };
        if (wanted == listening) return;
        listening = wanted;
        if (wanted) CompositionTarget.Rendering += Frame;
        else CompositionTarget.Rendering -= Frame;
    }

    static void Frame(object? sender, EventArgs args)
    {
        // Rendering can be raised more than once for a frame.
        var time = ((RenderingEventArgs)args).RenderingTime;
        if (time == shown) return;
        shown = time;
        foreach (var tick in listeners!.ToArray()) tick(time.TotalSeconds);
    }
}

// The paired mark. Its two strokes are redrawn into one retained visual from the display
// clock, so a frame costs two small paths and never a layout pass or a window resize.
sealed class Mark : FrameworkElement
{
    static readonly DateTimeOffset epoch = DateTimeOffset.UnixEpoch;
    static readonly Brush shade = Frozen(new SolidColorBrush(Color.FromArgb(22,0,0,0)));
    readonly DrawingVisual strokes = new();
    readonly MarkClock clock;
    readonly bool outlined;
    double side;
    Pen? outline, shadow;
    bool ticking, focused;
    (double phase, double level, double activity, MarkState state)? drawn;

    /// The sound level from the microphone, 0 to 1. It bends the waists while listening.
    public double Level;
    /// True while this assistant has work running. Used when no state has been set.
    public bool Busy;
    /// What the mark shows. Null derives it from Busy and Level.
    public MarkState? State;
    /// The offset that makes this mark move unlike its neighbors.
    public double Phase { get; }
    public FramePacingMetrics Metrics => clock.Metrics;
    public MarkState Shown => State ?? (Busy ? MarkState.Working : Level > 0 ? MarkState.Listening : MarkState.Idle);

    public Mark(double side, bool outlined = false) : this(side, outlined, Random.Shared.NextDouble() * 2.5) { }

    public Mark(double side, bool outlined, double phase)
    {
        this.side = side;
        this.outlined = outlined;
        Phase = phase;
        clock = new(phase);
        Width = Height = side;
        AddVisualChild(strokes);
        if (outlined) ShowFocus(false);
        IsVisibleChanged += (_, _) => Follow();
        Loaded += (_, _) => { MotionChanged += Follow; Follow(); };
        Unloaded += (_, _) => { MotionChanged -= Follow; Follow(); };
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => strokes;

    /// Changes the size of the mark.
    public void Resize(double side)
    {
        this.side = side;
        Width = Height = side;
        if (outlined) ShowFocus(focused);
        else { drawn = null; Draw(); }
    }

    public void ShowFocus(bool focused)
    {
        // Trace the strokes instead of drawing a rectangular focus adorner.
        this.focused = focused;
        double width = side * MarkStroke.OutlineScale;
        outline = Frozen(new Pen(focused ? Brushes.White : Ink("#E0FFFFFF"), width * (focused ? .15 : MarkStroke.OutlineWidth)));
        shadow = Frozen(new Pen(shade, width * .16) { LineJoin = PenLineJoin.Round });
        drawn = null;
        Draw();
    }

    // Follow the display clock only while the mark is on screen and motion is allowed.
    void Follow()
    {
        bool follow = IsVisible && IsLoaded && Animate;
        if (follow != ticking)
        {
            ticking = follow;
            if (follow) FrameClock.Add(Frame);
            else FrameClock.Remove(Frame);
        }
        if (!follow) { drawn = null; Draw(); }
    }

    void Frame(double seconds)
    {
        clock.Advance(epoch + TimeSpan.FromSeconds(seconds), Shown, Level, false);
        Draw();
    }

    void Draw()
    {
        var state = Shown;
        // Without motion the mark holds its resting shape, whatever the clock last said.
        bool still = !ticking;
        double level = still ? 0 : clock.SmoothedLevel, activity = still ? state.ReduceMotionActivity : clock.SmoothedActivity;
        var pose = (still ? 0 : clock.Phase, Rounded(level), Rounded(activity), state);
        // A still mark, such as an error or reduced motion, costs nothing after its first frame.
        if (drawn == pose) return;
        drawn = pose;
        double scale = outlined ? MarkStroke.OutlineScale : 1, inset = outlined ? side * MarkStroke.OutlineInset : 0;
        using var dc = strokes.RenderOpen();
        var lines = MarkStroke.Lines(side * scale, pose.Item1, level, activity, state);
        var shape = Shape(lines, inset);
        if (shadow != null)
        {
            // A wide faint stroke stands in for a blurred shadow, which would be redrawn in software every frame.
            dc.PushTransform(new TranslateTransform(0, side * .03));
            dc.DrawGeometry(null, shadow, shape);
            dc.Pop();
        }
        // A light ground inside the hexagon and around every line, so the symbol reads on any wallpaper.
        if (outline != null)
        {
            dc.DrawGeometry(outline.Brush, null, Shape(lines[..1], inset));
            dc.DrawGeometry(null, outline, shape);
        }
        dc.DrawGeometry(null, Frozen(new Pen(Brushes.Black, side * scale * MarkStroke.LineWidth)), shape);
    }

    static Geometry Shape(CGPoint[][] lines, double inset)
    {
        var shape = new StreamGeometry();
        using (var c = shape.Open())
        {
            foreach (var line in lines)
            {
                bool closed = line[0] == line[^1];
                c.BeginFigure(At(line[0], inset), closed, closed);
                for (int i = 1; i < line.Length - (closed ? 1 : 0); i++) c.LineTo(At(line[i], inset), true, false);
            }
        }
        shape.Freeze();
        return shape;
    }

    static double Rounded(double value) => Math.Round(value, 4);
    static Point At(CGPoint p, double inset) => new(p.X + inset, p.Y + inset);
    static T Frozen<T>(T value) where T : Freezable { value.Freeze(); return value; }

    /// The mark without an outline, as a still image for a tray or menu icon.
    public static BitmapSource MenuImage(int side = 18, int scale = 3)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawGeometry(null, Frozen(new Pen(Brushes.Black, side * MarkStroke.SmallLineWidth)),
                Shape(MarkStroke.Lines(side, 0, 0, 0, MarkState.Idle, small: true), 0));
        }
        var image = new RenderTargetBitmap(side * scale, side * scale, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }
}
