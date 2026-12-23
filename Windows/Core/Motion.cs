using System.Globalization;

namespace DoomsMagic;

/// Every duration, curve and scale the interface moves with, in seconds.
static class Motion
{
    /// Panel layout changes: fold, unfold, status, rules and worker count.
    public static readonly Spring Panel = new(0.30, 0.06);
    /// The command field and a changed caption.
    public static readonly Spring Smooth = new(0.19, 0);
    /// What replaces every spring when motion is reduced.
    public const double ReducedDuration = 0.1;
    public const double HoverDuration = 0.14;
    public const double HoverScale = 1.04;
    /// The mark while the command field is open, scaled from its top edge.
    public const double ExpandedMarkScale = 0.76;
    public const double AppearScale = 0.35;
    public const double FieldScale = 0.35;
    public const double BadgeScale = 0.65;
    public const double CloseScale = 0.7;
    public const double RuleScale = 0.88;
    public const double ReplyRemovalScale = 0.92;
    public const double CaptionFadeDuration = 0.08;
    public const double CaptionFadeDelay = 0.11;
    public const double CursorRemovalDuration = 0.12;
    /// A resting pointer circles at this speed and radius while its worker runs.
    public const double RestingCursorSpeed = 3.2;
    public const double RestingCursorRadius = 4;
    /// A panel grows at once and waits this long before it shrinks around its content.
    public const double SettleDelay = 0.4;
    /// The cubic curve behind an ease-out: control points (0, 0) and (0.58, 1).
    public static readonly (double X1, double Y1, double X2, double Y2) EaseOut = (0, 0, 0.58, 1);

    /// Progress along the ease-out curve for a fraction of its duration.
    public static double EaseOutValue(double fraction) => Bezier(fraction, EaseOut.X1, EaseOut.Y1, EaseOut.X2, EaseOut.Y2);

    /// Progress along a cubic that starts fast and comes to rest.
    public static double CubicOut(double fraction)
    {
        double t = Math.Min(1, Math.Max(0, fraction));
        return 1 - (1 - t) * (1 - t) * (1 - t);
    }

    /// The value of a progress curve at `fraction`, starting at `from` and resting exactly on `to`.
    public static double Tween(double from, double to, double fraction, Func<double, double> curve) =>
        fraction >= 1 ? to : fraction <= 0 ? from : from + (to - from) * curve(fraction);

    // A cubic curve through (0, 0) and (1, 1): find the parameter for x, then read y.
    static double Bezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        static double At(double t, double a, double b) => 3 * (1 - t) * (1 - t) * t * a + 3 * (1 - t) * t * t * b + t * t * t;
        double low = 0, high = 1;
        for (int i = 0; i < 40; i++)
        {
            double mid = (low + high) / 2;
            if (At(mid, x1, x2) < x) low = mid; else high = mid;
        }
        return At((low + high) / 2, y1, y2);
    }

    public static CGPoint RestingCursorOffset(double seconds, double phase, bool running, bool reduceMotion)
    {
        double radius = running && !reduceMotion ? RestingCursorRadius : 0;
        double t = seconds * RestingCursorSpeed + phase;
        return new(radius * Math.Cos(t), radius * Math.Sin(t));
    }
}

/// A spring described by how long it feels and how much it overshoots.
sealed record Spring(double Duration, double Bounce)
{
    double Omega => 2 * Math.PI / Math.Max(0.001, Duration);
    double Ratio => Math.Min(1, Math.Max(0.05, 1 - Bounce));

    /// Progress from 0 toward 1 after `seconds`.
    public double Value(double seconds)
    {
        if (seconds <= 0) return 0;
        double w = Omega, z = Ratio;
        if (z >= 1) return 1 - Math.Exp(-w * seconds) * (1 + w * seconds);
        double damped = w * Math.Sqrt(1 - z * z);
        return 1 - Math.Exp(-z * w * seconds) * (Math.Cos(damped * seconds) + z * w / damped * Math.Sin(damped * seconds));
    }

    /// When the spring stays within `epsilon` of rest.
    public double SettlingDuration(double epsilon = 0.005)
    {
        double step = Duration / 60, limit = Duration * 6, settled = step;
        for (double t = step; t <= limit; t += step)
            if (Math.Abs(1 - Value(t)) > epsilon) settled = t + step;
        return Math.Min(limit, settled);
    }

    /// Progress for a fraction of the settling time, ending exactly at rest.
    public double Ease(double fraction)
    {
        if (fraction <= 0) return 0;
        if (fraction >= 1) return 1;
        double settle = SettlingDuration();
        return Value(fraction * settle) / Value(settle);
    }
}

// Rounded arrow with a short tail, in a unit square with the tip at the top left.
static class Pointer
{
    public const string Data =
        "M0.05,0.21 Q0,0 0.22,0.05 L0.9,0.32 C1.04,0.39 1,0.54 0.86,0.6 L0.68,0.65 Q0.62,0.67 0.6,0.86 C0.54,1 0.39,1.04 0.32,0.9 Z";

    /// The same outline scaled into a rectangle, as path markup.
    public static string Path(CGRect rect) => Regex.Replace(Data, @"(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)", match =>
    {
        double x = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        double y = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"{rect.MinX + x * rect.Width:0.###},{rect.MinY + y * rect.Height:0.###}");
    });
}

static class MarkStroke
{
    /// The lines of the symbol, the hexagon first: a spine, two crossed arms, and an arrow or a hook at every corner. The
    /// corners move with the time and the sound level, and the arms open. Small pictures leave out what is inside the
    /// hexagon. A line that ends where it starts is closed.
    public static CGPoint[][] Lines(double side, double time, double level, double activity, MarkState state, bool small = false)
    {
        double rawWave = Math.Sin(time);
        double wave;
        // Review breathes calmly, a retry hesitates, an error holds still.
        if (state == MarkState.Review) wave = rawWave * 0.45;
        else if (state == MarkState.Retrying) wave = rawWave * (0.65 + 0.35 * Math.Sin(time * 0.5));
        else if (state == MarkState.Error) wave = 0;
        else wave = rawWave;
        double push = wave * (0.014 + 0.012 * activity) + level * 0.03;
        // The hooks follow the arrows a little later.
        double lag = (state == MarkState.Error ? 0 : Math.Sin(time + 0.9) * Math.Abs(wave)) * (0.012 + 0.012 * activity) + level * 0.03;
        double open = 0.13 + wave * (0.018 + 0.03 * activity) + level * 0.07;
        CGPoint P(double x, double y) => new((0.5 + x) * side, (0.5 + y) * side);
        const double w = 0.2425, h = 0.14;
        var all = new List<CGPoint[]> { new[] { P(0, -0.28), P(w, -h), P(w, h), P(0, 0.28), P(-w, h), P(-w, -h), P(0, -0.28) } };
        var sides = new[] { 1.0, -1.0 };
        if (!small)
        {
            all.Add(new[] { P(0, -0.42 - push), P(0, 0.42 + push) });
            foreach (double s in sides)
            {
                all.Add(new[] { P(0, -open), P(s * w, h) });
                all.Add(new[] { P(0, open), P(s * w, -h) });
            }
        }
        foreach (double v in sides)
        {
            if (small) all.Add(new[] { P(0, v * 0.28), P(0, v * 0.42) });
            all.Add(new[] { P(-0.15, v * (0.335 + push)), P(0, v * (0.44 + push)), P(0.15, v * (0.335 + push)) });
            foreach (double s in sides)
                all.Add(new[] { P(s * w, v * h), P(s * (0.37 + lag), v * (0.214 + lag / 2)), P(s * (0.455 + lag), v * 0.075) });
        }
        return all.ToArray();
    }

    /// With an outline the lines are inset so the outline stays inside the square. Widths are parts of the side.
    public const double OutlineInset = 0.09, OutlineScale = 0.82, OutlineWidth = 0.125, OutlineOpacity = 0.88;
    public const double LineWidth = 0.052, SmallLineWidth = 0.078;
}

/// One move of a drawn pointer, in the coordinates of its display: x right, y down.
sealed record Flight(CGPoint Origin, CGPoint Target)
{
    public DateTimeOffset Start { get; init; } = DateTimeOffset.UtcNow;
    public double Duration { get; init; } = 0.23;
    public CGRect? Highlight { get; init; }
    public bool Click { get; init; }
    public string? Callout { get; init; }
    public string? WorkerLabel { get; init; }
    public bool Halo { get; init; } = true;

    public double SafeDuration => Math.Max(0.001, Duration);
    public double SettledElapsed => SafeDuration + 0.70;

    public CGPoint Point(double t)
    {
        double clamped = Math.Min(1, Math.Max(0, t));
        double progress = clamped * clamped * (3 - 2 * clamped);
        double arc = Math.Min(46, Math.Abs(Target.X - Origin.X) * 0.12);
        return new(Origin.X + (Target.X - Origin.X) * progress,
            Origin.Y + (Target.Y - Origin.Y) * progress - arc * 4 * progress * (1 - progress));
    }

    public double Progress(double elapsed, bool reduceMotion) =>
        reduceMotion ? 1 : Math.Min(1, Math.Max(0, elapsed / SafeDuration));

    public double Pulse(double elapsed, bool reduceMotion) =>
        reduceMotion ? 1 : Math.Min(1, Math.Max(0, (elapsed - SafeDuration) / 0.45));

    public double Reveal(double elapsed, bool reduceMotion) =>
        reduceMotion ? 1 : Math.Min(1, Math.Max(0, (elapsed - SafeDuration - 0.08) / 0.25));

    public double Fade(double elapsed, bool reduceMotion) =>
        reduceMotion ? 1 : Math.Min(1, Math.Max(0, (elapsed - SafeDuration - 0.54) / 0.14));
}

/// Everything one frame of a flight draws, worked out from the elapsed time.
readonly record struct FlightPose(
    double T, double Pulse, CGPoint Point, double Stretch, double Angle,
    double ScaleX, double ScaleY, double Rotation,
    double HaloScale, double HaloOpacity,
    bool ShowClick, double ClickScale, double ClickOpacity,
    bool ShowCallout, double Reveal, double NoteProgress, double Fade,
    double HighlightOpacity)
{
    public const double PointerSide = 21, PointerOffset = 9, PointerOutline = 1.8;
    public const double HaloSide = 44, ClickSide = 55, ReducedClickSide = 34;
    public const double LabelOffsetX = 34, LabelOffsetY = 28;
    public const double HighlightRadius = 10, HighlightStroke = 3, HighlightFill = 0.12;

    public static FlightPose At(Flight flight, double elapsed, bool reduce)
    {
        double t = flight.Progress(elapsed, reduce);
        double pulse = flight.Pulse(elapsed, reduce);
        var point = flight.Point(t);
        double stretch = reduce ? 0 : Math.Sin(t * Math.PI);
        double dx = flight.Target.X - flight.Origin.X, dy = flight.Target.Y - flight.Origin.Y;
        bool hasDelta = Math.Sqrt(dx * dx + dy * dy) > 0.5;
        double angle = hasDelta ? Math.Atan2(dy, dx) - Math.PI / 4 : 0;
        double reveal = flight.Reveal(elapsed, reduce);
        return new(
            t, pulse, point, stretch, angle,
            1 - 0.15 * stretch, 1 + 0.48 * stretch, stretch * angle,
            reduce ? 1.0 : 0.92 + 0.16 * stretch + 0.08 * (1 - pulse),
            reduce ? 0.24 : 0.18 + 0.20 * stretch + 0.12 * (1 - pulse),
            flight.Click && t == 1, reduce ? 1 : 0.1 + pulse, reduce ? 1 : 1 - pulse,
            flight.Callout != null && t == 1, reveal, reveal * reveal * (3 - 2 * reveal), flight.Fade(elapsed, reduce),
            t);
    }
}

/// The small windows a flight is drawn in. Each one hugs what it shows, so moving the
/// pointer never redraws a whole display. Rectangles are in display coordinates.
static class FlightWindows
{
    /// Room around the pointer tip for the stretched arrow, its halo, the click ring and shadows.
    public const double PointerReach = 44;
    public const double MaxLabelWidth = 220;

    /// The window that carries the pointer. The tip always sits `PointerReach` from its top left.
    public static CGRect PointerFrame(CGPoint point, double labelWidth = 0)
    {
        double right = PointerReach;
        if (labelWidth > 0) right = Math.Max(right, FlightPose.LabelOffsetX + Math.Min(MaxLabelWidth, labelWidth) / 2 + 8);
        return new(point.X - PointerReach, point.Y - PointerReach, PointerReach + right, PointerReach * 2);
    }

    public static CGRect HighlightFrame(CGRect box) => box.Standardized.InsetBy(-4, -4);

    /// The window that carries the note and the arrow that leads to it.
    public static CGRect CalloutFrame(CalloutLayout layout, CGPoint point, CGSize bounds, CGSize noteSize)
    {
        double dx = point.X < Math.Max(1, bounds.Width) / 2 ? 1 : -1;
        double dy = point.Y < Math.Max(1, bounds.Height) / 2 ? 1 : -1;
        var note = new CGRect(layout.NoteCenter.X - noteSize.Width / 2, layout.NoteCenter.Y - noteSize.Height / 2,
            noteSize.Width, noteSize.Height).InsetBy(-14, -14);
        var frame = note;
        foreach (var p in new[] { layout.ArrowStart, layout.ArrowTip, layout.ArrowControl,
            new CGPoint(layout.ArrowTip.X + dx * 14, layout.ArrowTip.Y), new CGPoint(layout.ArrowTip.X, layout.ArrowTip.Y + dy * 14) })
            frame = frame.Union(new CGRect(p.X - 8, p.Y - 8, 16, 16));
        return frame;
    }

    /// Display coordinates to whole screen pixels. `display` is the monitor in pixels, which
    /// may start at a negative origin, and `scale` is pixels per unit.
    public static CGRect ToPixels(CGRect local, CGRect display, double scale)
    {
        double left = Math.Round(display.X + local.MinX * scale), top = Math.Round(display.Y + local.MinY * scale);
        return new(left, top, Math.Max(1, Math.Ceiling(local.Width * scale)), Math.Max(1, Math.Ceiling(local.Height * scale)));
    }

    /// The length of the callout arrow's main stroke: the curve, then the first arm.
    public static double ArrowLength(CalloutLayout layout, int segments = 24)
    {
        double length = 0;
        var previous = layout.ArrowStart;
        for (int i = 1; i <= segments; i++)
        {
            double t = i / (double)segments, u = 1 - t;
            var next = new CGPoint(
                u * u * layout.ArrowStart.X + 2 * u * t * layout.ArrowControl.X + t * t * layout.ArrowTip.X,
                u * u * layout.ArrowStart.Y + 2 * u * t * layout.ArrowControl.Y + t * t * layout.ArrowTip.Y);
            length += Math.Sqrt(Math.Pow(next.X - previous.X, 2) + Math.Pow(next.Y - previous.Y, 2));
            previous = next;
        }
        return length + ArrowArm;
    }

    public const double ArrowArm = 14;

    /// How much of the main stroke and of the second arm is drawn at `pulse`.
    public static (double Main, double Arm) ArrowTrim(double mainLength, double pulse)
    {
        if (pulse >= 1) return (1, 1);
        double total = mainLength + ArrowArm, drawn = Math.Max(0, pulse) * total;
        return (mainLength <= 0 ? 1 : Math.Min(1, drawn / mainLength), Math.Min(1, Math.Max(0, (drawn - mainLength) / ArrowArm)));
    }
}

/// The drawn pointer of one worker. Each worker keeps its own, so pointers never share a target.
sealed class WorkerPointer
{
    readonly Func<double, CancellationToken, Task> sleep;
    CancellationTokenSource? expiry;

    /// A stable offset that makes this worker's mark and pointer move unlike its neighbors'.
    public double Phase { get; }
    public CGPoint CursorHome = new(0, 74);
    public CGSize AvailableSize = new(1200, 800);
    public Flight? Flight { get; private set; }
    public event Action? Changed;

    public WorkerPointer(double? phase = null, Func<double, CancellationToken, Task>? sleep = null)
    {
        Phase = phase ?? Random.Shared.NextDouble() * 2.5;
        this.sleep = sleep ?? ((seconds, token) => Task.Delay(TimeSpan.FromSeconds(seconds), token));
    }

    public static CGPoint Position(Step step, CGSize size) =>
        new(Math.Min(size.Width - 1, (step.X ?? 0) * size.Width), Math.Min(size.Height - 1, (step.Y ?? 0) * size.Height));

    public void Fly(Step step, CGSize size, double? duration = null)
    {
        CancelExpiry();
        var target = Position(step, size);
        var move = new Flight(Flight?.Target ?? CursorHome, target) { Click = step.Action == "click" };
        if (step.Action == "point") move = move with { Callout = step.Message.Length > 0 ? step.Message : null };
        if (step.Action == "highlight" && step.Width is double width && step.Height is double height)
            move = move with { Highlight = new CGRect(target, new CGSize(width * size.Width, height * size.Height)) };
        Flight = move;
        Changed?.Invoke();
        if (duration is double seconds) ExpireCursor(seconds);
    }

    public void ExpireCursor(double duration)
    {
        CancelExpiry();
        var source = expiry = new CancellationTokenSource();
        _ = Expire(duration, source);
    }

    async Task Expire(double duration, CancellationTokenSource source)
    {
        try { await sleep(duration, source.Token); }
        catch (OperationCanceledException) { return; }
        if (expiry != source) return;
        expiry = null;
        Flight = null;
        Changed?.Invoke();
    }

    public void ClearCursor()
    {
        CancelExpiry();
        if (Flight == null) return;
        Flight = null;
        Changed?.Invoke();
    }

    void CancelExpiry()
    {
        expiry?.Cancel();
        expiry = null;
    }
}

/// Frame intervals and interface stalls measured during one transition.
sealed class FrameProbe
{
    readonly List<double> intervals = new();
    double? last;

    public string Name { get; }
    public double LongestStall { get; private set; }
    public FrameProbe(string name) => Name = name;

    /// Records the time a frame was shown, in seconds. A repeated time is the same frame.
    public void Frame(double seconds)
    {
        if (last is double previous && seconds > previous) intervals.Add(seconds - previous);
        if (last == null || seconds > last) last = seconds;
    }

    /// Starts a new run of frames, so the pause between two repetitions is not counted as an interval.
    public void Gap() => last = null;

    /// Records how long the interface thread took to answer.
    public void Stall(double seconds) => LongestStall = Math.Max(LongestStall, seconds);

    public FrameSummary Summary
    {
        get
        {
            var sorted = intervals.OrderBy(v => v).ToArray();
            if (sorted.Length == 0) return new(Name, 0, 0, 0, 0, LongestStall, 0);
            double At(double fraction) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(fraction * sorted.Length) - 1)];
            double median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
            return new(Name, sorted.Length, median, At(0.95), sorted[^1], LongestStall,
                sorted.Count(v => v > FramePacingMetrics.DropThreshold));
        }
    }
}

readonly record struct FrameSummary(string Name, int Frames, double Median, double P95, double Worst, double LongestStall, int Dropped)
{
    public string Line => string.Create(CultureInfo.InvariantCulture,
        $"{Name}: {Frames} frames, median {Median * 1000:F1} ms, p95 {P95 * 1000:F1} ms, worst {Worst * 1000:F1} ms, longest stall {LongestStall * 1000:F1} ms, over 22 ms {Dropped}");
}
