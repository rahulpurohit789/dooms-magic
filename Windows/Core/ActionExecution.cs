using System.Globalization;

namespace DoomsMagic;

// Desktop input and what is observed after it. Instants are monotonic time as a TimeSpan,
// so a test can drive every clock by hand.

/// A mouse button. Named apart from the interface toolkit's own MouseButton.
enum PointerButton { Left, Right, Center }

/// Ctrl stands where the Mac uses Command, Alt where it uses Option and Win where it uses Control.
[Flags]
enum KeyModifiers : byte
{
    None = 0,
    Ctrl = 1 << 0,
    Shift = 1 << 1,
    Alt = 1 << 2,
    Win = 1 << 3
}

/// Key names and their Windows virtual-key codes.
static class DesktopKeyCode
{
    static readonly Dictionary<string, ushort> table = Build();

    static Dictionary<string, ushort> Build()
    {
        var keys = new Dictionary<string, ushort>
        {
            ["return"] = 0x0D, ["enter"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20,
            // As on the Mac, delete erases before the caret; forward delete is its own name.
            ["delete"] = 0x08, ["backspace"] = 0x08, ["forwarddelete"] = 0x2E,
            ["escape"] = 0x1B, ["esc"] = 0x1B,
            ["left"] = 0x25, ["right"] = 0x27, ["down"] = 0x28, ["up"] = 0x26,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["equal"] = 0xBB, ["minus"] = 0xBD, ["rightbracket"] = 0xDD, ["leftbracket"] = 0xDB,
            ["quote"] = 0xDE, ["semicolon"] = 0xBA, ["backslash"] = 0xDC, ["comma"] = 0xBC,
            ["slash"] = 0xBF, ["period"] = 0xBE, ["grave"] = 0xC0
        };
        for (int i = 1; i <= 12; i++) keys["f" + i] = (ushort)(0x70 + i - 1);
        for (char c = 'a'; c <= 'z'; c++) keys[c.ToString()] = (ushort)(0x41 + c - 'a');
        for (char c = '0'; c <= '9'; c++) keys[c.ToString()] = c;
        return keys;
    }

    public static ushort? Code(string name) =>
        table.TryGetValue(name.Trim().ToLowerInvariant(), out ushort code) ? code : null;
}

/// One input for the desktop. Points are fractions of the display from its top left.
abstract record DesktopInput
{
    DesktopInput() { }

    public sealed record Move(CGPoint To, int Steps = 1) : DesktopInput;
    public sealed record Click(CGPoint At, PointerButton Button = PointerButton.Left, int Clicks = 1,
        KeyModifiers Modifiers = KeyModifiers.None) : DesktopInput;
    public sealed record Scroll(CGPoint At, int DeltaY, int DeltaX = 0, int Steps = 1) : DesktopInput;
    public sealed record Key(string Name, KeyModifiers Modifiers = KeyModifiers.None, int RepeatCount = 1) : DesktopInput;
    public sealed record KeyHold(string Name, KeyModifiers Modifiers, TimeSpan Duration) : DesktopInput
    {
        public KeyHold(string name, TimeSpan duration) : this(name, KeyModifiers.None, duration) { }
    }
    public sealed record Type(string Text) : DesktopInput;

    public sealed record Drag : DesktopInput
    {
        public IReadOnlyList<CGPoint> Path { get; }
        public PointerButton Button { get; }
        public TimeSpan StepInterval { get; }

        public Drag(IEnumerable<CGPoint> path, PointerButton button = PointerButton.Left, TimeSpan? stepInterval = null)
        {
            Path = path.ToArray();
            Button = button;
            StepInterval = stepInterval ?? TimeSpan.FromMilliseconds(8);
        }

        public bool Equals(Drag? other) => other is not null && Button == other.Button &&
            StepInterval == other.StepInterval && Path.SequenceEqual(other.Path);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Button);
            hash.Add(StepInterval);
            foreach (var point in Path) hash.Add(point);
            return hash.ToHashCode();
        }
    }

    /// The input a model action asks for.
    public static DesktopInput FromAction(Step step)
    {
        var valid = step.Validated();
        if (valid.Control != null) throw new UserIssue("Choose a control from the current window.");
        var malformed = new UserIssue("Invalid action from model. Try again.");
        switch (valid.Action)
        {
            case "click":
                if (valid.X is not double clickX || valid.Y is not double clickY) throw malformed;
                return new Click(new(clickX, clickY));
            case "scroll":
                if (valid.X is not double scrollX || valid.Y is not double scrollY || valid.Pixels is not int pixels)
                    throw malformed;
                return new Scroll(new(scrollX, scrollY), pixels);
            case "key":
                return new Key(valid.Text ?? throw malformed);
            case "type":
                return new Type(valid.Text ?? throw malformed);
            case "point":
                if (valid.X is not double x || valid.Y is not double y) throw malformed;
                return new Move(new(x, y));
            default:
                throw new UserIssue($"Action {valid.Action} does not perform desktop input.");
        }
    }

    public bool IsConsequential => this is not Move;

    /// True for input that puts the pointer somewhere: while it runs, the pointer moving away means the person took over.
    public bool UsesPointer => this is Move or Click or Scroll or Drag;

    public CGPoint? FocusPoint => this switch
    {
        Move move => move.To,
        Click click => click.At,
        Scroll scroll => scroll.At,
        Drag drag => drag.Path.Count > 0 ? drag.Path[^1] : null,
        _ => null
    };

    public DesktopInput Validated()
    {
        static bool ValidPoint(CGPoint p) =>
            double.IsFinite(p.X) && double.IsFinite(p.Y) && p.X is >= 0 and <= 1 && p.Y is >= 0 and <= 1;
        bool valid = this switch
        {
            Move move => ValidPoint(move.To) && move.Steps is >= 1 and <= 64,
            Click click => ValidPoint(click.At) && click.Clicks is >= 1 and <= 3,
            Scroll scroll => ValidPoint(scroll.At) && scroll.Steps is >= 1 and <= 32 &&
                scroll.DeltaY is >= -2400 and <= 2400 && scroll.DeltaX is >= -2400 and <= 2400 &&
                (scroll.DeltaY != 0 || scroll.DeltaX != 0),
            Drag drag => drag.Path.Count is >= 2 and <= 64 && drag.Path.All(ValidPoint) &&
                drag.StepInterval >= TimeSpan.Zero && drag.StepInterval <= TimeSpan.FromMilliseconds(250),
            Key key => key.Name != null && DesktopKeyCode.Code(key.Name) != null && key.RepeatCount is >= 1 and <= 20,
            KeyHold hold => hold.Name != null && DesktopKeyCode.Code(hold.Name) != null &&
                hold.Duration >= TimeSpan.FromMilliseconds(10) && hold.Duration <= TimeSpan.FromSeconds(2),
            Type type => type.Text is { Length: > 0 and <= 240 } && !Step.HasControlCharacters(type.Text),
            _ => false
        };
        if (!valid) throw new UserIssue("Invalid desktop input. Check coordinates and parameters.");
        return this;
    }
}

readonly record struct PixelDiff(int TotalPixels, int ChangedPixels, double Ratio,
    int? RegionChangedPixels, int? RegionTotalPixels, double? RegionRatio)
{
    public static readonly PixelDiff Empty = new(0, 0, 0, null, null, null);

    public static PixelDiff Compute(byte[] before, byte[] after, int width = 128, int height = 80,
        int threshold = 12, CGRect? region = null)
    {
        if (before.Length == 0 || before.Length != after.Length) return Empty;
        int changed = 0;
        for (int index = 0; index < before.Length; index++)
            if (Math.Abs(before[index] - after[index]) > threshold) changed++;
        double ratio = (double)changed / before.Length;

        int? regionChanged = null, regionTotal = null;
        double? regionRatio = null;
        if (region is CGRect area && width > 0 && height > 0 && before.Length == width * height)
        {
            int x0 = Math.Max(0, Math.Min(width - 1, (int)Math.Floor(area.MinX * width)));
            int y0 = Math.Max(0, Math.Min(height - 1, (int)Math.Floor(area.MinY * height)));
            int x1 = Math.Max(x0 + 1, Math.Min(width, (int)Math.Ceiling(area.MaxX * width)));
            int y1 = Math.Max(y0 + 1, Math.Min(height, (int)Math.Ceiling(area.MaxY * height)));
            int inside = 0, total = 0;
            for (int y = y0; y < y1; y++)
            {
                int row = y * width;
                for (int x = x0; x < x1; x++)
                {
                    total++;
                    if (Math.Abs(before[row + x] - after[row + x]) > threshold) inside++;
                }
            }
            if (total > 0)
            {
                regionChanged = inside;
                regionTotal = total;
                regionRatio = (double)inside / total;
            }
        }
        return new(before.Length, changed, ratio, regionChanged, regionTotal, regionRatio);
    }
}

enum ObservationOutcome { Changed, WindowClosed, FrontAppChanged, Stalled, HumanTakeover }

/// How long and how closely to watch the display after an input. A window is named by its handle.
sealed record ObservationPolicy(TimeSpan Timeout, TimeSpan PollInterval, int PixelThreshold, double MinChangedFraction,
    CGRect? FocusRegion, double MinRegionChangedFraction, bool ExpectWindowDisappearance, nint? TargetWindowID)
{
    public static readonly ObservationPolicy Default = new(TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(40),
        12, 0.005, null, 0.02, false, null);

    public static readonly ObservationPolicy Fast = new(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(25),
        12, 0.004, null, 0.02, false, null);

    public static ObservationPolicy WindowClose(nint? windowID = null, TimeSpan? timeout = null, TimeSpan? pollInterval = null) =>
        new(timeout ?? TimeSpan.FromSeconds(2), pollInterval ?? TimeSpan.FromMilliseconds(40), 12, 0.005, null, 0.02, true, windowID);

    public ObservationPolicy Focused(CGPoint? around, double radius = 0.08)
    {
        if (FocusRegion != null || around is not CGPoint point) return this;
        double minX = Math.Max(0, point.X - radius), minY = Math.Max(0, point.Y - radius);
        double maxX = Math.Min(1, point.X + radius), maxY = Math.Min(1, point.Y + radius);
        return this with { FocusRegion = new CGRect(minX, minY, Math.Max(0.01, maxX - minX), Math.Max(0.01, maxY - minY)) };
    }
}

sealed record DesktopObservation(ObservationOutcome Outcome, bool Changed, PixelDiff PixelDiff, int FrontPID,
    bool TargetWindowPresent, TimeSpan Elapsed, int Samples, byte[] Pixels, byte[]? Jpeg, HumanTakeoverEvent? Takeover)
{
    public bool Equals(DesktopObservation? other) => other is not null && Outcome == other.Outcome &&
        Changed == other.Changed && PixelDiff == other.PixelDiff && FrontPID == other.FrontPID &&
        TargetWindowPresent == other.TargetWindowPresent && Elapsed == other.Elapsed && Samples == other.Samples &&
        Pixels.AsSpan().SequenceEqual(other.Pixels) && Takeover == other.Takeover &&
        (Jpeg == null ? other.Jpeg == null : other.Jpeg != null && Jpeg.AsSpan().SequenceEqual(other.Jpeg));

    public override int GetHashCode() => HashCode.Combine(Outcome, Changed, PixelDiff, FrontPID, Elapsed, Samples, Pixels.Length);
}

sealed record ActionLatencySnapshot(TimeSpan? RequestToFirstFeedback, TimeSpan? RequestToFirstVerifiedAction,
    TimeSpan? RequestToCompletion, TimeSpan? FirstFeedbackToFirstVerifiedAction, int DispatchedActionCount,
    int VerifiedActionCount, TimeSpan? AverageVerifiedActionLatency)
{
    public string Summary
    {
        get
        {
            static string Ms(TimeSpan? duration) => duration is TimeSpan value
                ? value.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms" : "n/a";
            return $"feedback={Ms(RequestToFirstFeedback)}, first_verified={Ms(RequestToFirstVerifiedAction)}, " +
                $"total={Ms(RequestToCompletion)}, verified={VerifiedActionCount}/{DispatchedActionCount}";
        }
    }
}

/// Measures a request from its start to first feedback, first verified action and completion.
sealed class ActionLatencyTracker
{
    readonly Func<TimeSpan> now;
    public TimeSpan RequestStart { get; }
    public TimeSpan? FirstFeedbackAt { get; private set; }
    public TimeSpan? FirstVerifiedActionAt { get; private set; }
    public TimeSpan? CompletedAt { get; private set; }
    public int DispatchedActionCount { get; private set; }
    public int VerifiedActionCount { get; private set; }
    TimeSpan? activeActionStart;
    readonly List<TimeSpan> verifiedLatencies = new();

    public ActionLatencyTracker(TimeSpan? requestStart = null, Func<TimeSpan>? now = null)
    {
        this.now = now ?? Monotonic.Now;
        RequestStart = requestStart ?? this.now();
    }

    public void MarkFirstFeedback(TimeSpan? at = null) => FirstFeedbackAt ??= at ?? now();

    public void MarkActionDispatched(TimeSpan? at = null)
    {
        DispatchedActionCount++;
        activeActionStart = at ?? now();
    }

    public void MarkVerifiedAction(TimeSpan? at = null)
    {
        var time = at ?? now();
        VerifiedActionCount++;
        FirstVerifiedActionAt ??= time;
        if (activeActionStart is TimeSpan start)
        {
            verifiedLatencies.Add(time - start);
            activeActionStart = null;
        }
    }

    public void MarkCompleted(TimeSpan? at = null) => CompletedAt = at ?? now();

    public ActionLatencySnapshot Snapshot()
    {
        TimeSpan? average = verifiedLatencies.Count == 0 ? null
            : TimeSpan.FromTicks((long)verifiedLatencies.Average(latency => latency.Ticks));
        return new(FirstFeedbackAt - RequestStart, FirstVerifiedActionAt - RequestStart, CompletedAt - RequestStart,
            FirstVerifiedActionAt - FirstFeedbackAt, DispatchedActionCount, VerifiedActionCount, average);
    }
}

sealed record TargetLaneMetrics
{
    public string Name { get; }
    public int Hits { get; }
    public TimeSpan Elapsed { get; }
    public double? AverageLatencyMs { get; }
    public double HitsPerMinute { get; }
    public TimeSpan MaxStallDuration { get; }

    public TargetLaneMetrics(string name, int hits, TimeSpan elapsed, IReadOnlyCollection<double>? hitLatenciesMs = null,
        TimeSpan? maxStallDuration = null)
    {
        Name = name;
        Hits = hits;
        Elapsed = elapsed;
        double seconds = Math.Max(0.0001, elapsed.TotalSeconds);
        HitsPerMinute = hits / (seconds / 60.0);
        if (hitLatenciesMs is { Count: > 0 }) AverageLatencyMs = hitLatenciesMs.Sum() / hitLatenciesMs.Count;
        else if (hits > 0) AverageLatencyMs = seconds * 1000.0 / hits;
        MaxStallDuration = maxStallDuration ?? TimeSpan.Zero;
    }

    public string CardSummary
    {
        get
        {
            string average = AverageLatencyMs is double ms ? ms.ToString("F0", CultureInfo.InvariantCulture) + " ms avg" : "n/a";
            return $"{Name}: {Hits} hits ({HitsPerMinute.ToString("F1", CultureInfo.InvariantCulture)}/min, {average})";
        }
    }
}

/// Gives a repeated action its stopping condition: stop when the display or the distance stops changing.
sealed class StallDetector
{
    public int MaxConsecutiveStalls { get; }
    public int ConsecutiveStalls { get; private set; }
    public double? LastDistanceToGoal { get; private set; }

    public StallDetector(int maxConsecutiveStalls = 2) => MaxConsecutiveStalls = Math.Max(1, maxConsecutiveStalls);

    public bool IsStalled => ConsecutiveStalls >= MaxConsecutiveStalls;

    public bool Record(DesktopObservation observation)
    {
        if (observation.Changed || observation.Outcome == ObservationOutcome.WindowClosed) ConsecutiveStalls = 0;
        else ConsecutiveStalls++;
        return IsStalled;
    }

    public bool RecordProgress(CGPoint current, CGPoint destination, double minImprovement = 1.0)
    {
        double distance = Math.Sqrt(Math.Pow(destination.X - current.X, 2) + Math.Pow(destination.Y - current.Y, 2));
        if (LastDistanceToGoal is double previous && previous - distance < minImprovement) ConsecutiveStalls++;
        else ConsecutiveStalls = 0;
        LastDistanceToGoal = distance;
        return IsStalled;
    }

    public void Reset()
    {
        ConsecutiveStalls = 0;
        LastDistanceToGoal = null;
    }
}

sealed record ExecutionRetryPolicy(int MaxAttempts, bool AllowRetryForConsequential, TimeSpan RetryDelay)
{
    public static readonly ExecutionRetryPolicy None = new(1, false, TimeSpan.Zero);

    public static ExecutionRetryPolicy Safe(int maxAttempts = 2, TimeSpan? retryDelay = null) =>
        new(Math.Max(1, maxAttempts), false, retryDelay ?? TimeSpan.FromMilliseconds(50));
}

sealed record ActionExecutionResult(DesktopInput Input, DesktopObservation Observation, ActionLatencySnapshot? Metrics, int Attempts);

/// The system calls behind desktop input and observation. Points are in display pixels of the whole desktop.
interface DesktopDriver
{
    bool IsAccessibilityTrusted();
    bool IsScreenCaptureAuthorized();
    CGRect DisplayBounds(uint id);
    int? FrontmostPID();
    CGPoint? CurrentPointerLocation();
    bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds);
    void VerifyHit(CGPoint point, int pid);
    Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token);
    void PostMouseMove(CGPoint point);
    void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers);
    void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers);
    void PostMouseDrag(CGPoint point, PointerButton button);
    void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers);
    void PostScroll(CGPoint point, int deltaY, int deltaX);
    void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units);
    void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units);
    bool InsertAXText(string text, int pid);
}

file static class Monotonic
{
    public static TimeSpan Now() => Stopwatch.GetElapsedTime(0);
}
