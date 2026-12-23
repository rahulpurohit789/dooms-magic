namespace DoomsMagic;

/// What the paired mark is showing. Each state has its own tempo and energy.
sealed class MarkState
{
    public static readonly MarkState Idle = new("idle", 1.85, 0.0, 0.0);
    public static readonly MarkState Listening = new("listening", 2.40, 0.22, 0.18);
    public static readonly MarkState Working = new("working", 5.20, 1.0, 0.65);
    public static readonly MarkState Review = new("review", 1.15, 0.42, 0.35);
    public static readonly MarkState Retrying = new("retrying", 3.35, 0.68, 0.65);
    public static readonly MarkState Speaking = new("speaking", 2.85, 0.35, 0.18);
    public static readonly MarkState Error = new("error", 0.0, 0.0, 0.0);
    public static readonly IReadOnlyList<MarkState> All = new[] { Idle, Listening, Working, Review, Retrying, Speaking, Error };

    public string Name { get; }
    public double AngularVelocity { get; }
    public double TargetActivity { get; }
    public double ReduceMotionActivity { get; }

    MarkState(string name, double angularVelocity, double targetActivity, double reduceMotionActivity)
    {
        Name = name;
        AngularVelocity = angularVelocity;
        TargetActivity = targetActivity;
        ReduceMotionActivity = reduceMotionActivity;
    }

    public override string ToString() => Name;
}

sealed class FramePacingMetrics
{
    public int Frames { get; private set; }
    public int DroppedFrames { get; private set; }
    public double MaxDelta { get; private set; }
    public double TotalDelta { get; private set; }

    // Threshold slightly above 45 fps (22.2 ms) to detect perceptible stalls.
    public const double DropThreshold = 1.0 / 45.0;

    public double AverageDelta => Frames > 0 ? TotalDelta / Frames : 0;

    public void Record(double delta)
    {
        if (!(delta > 0)) return;
        Frames += 1;
        TotalDelta += delta;
        if (delta > MaxDelta) MaxDelta = delta;
        if (delta > DropThreshold) DroppedFrames += 1;
    }
}

/// Advances the mark from display timestamps, so a stalled frame never makes it jump.
sealed class MarkClock
{
    public const double MaxStep = 0.05;

    public double Phase { get; private set; }
    public double SmoothedLevel { get; private set; }
    public double SmoothedActivity { get; private set; }
    public DateTimeOffset? LastTimestamp { get; private set; }
    public FramePacingMetrics Metrics { get; } = new();

    public MarkClock(double initialPhase = 0) => Phase = initialPhase;

    public void Advance(DateTimeOffset date, MarkState state, double rawLevel, bool reduceMotion)
    {
        double clampedLevel = Math.Min(1, Math.Max(0, rawLevel));
        if (reduceMotion)
        {
            LastTimestamp = date;
            SmoothedLevel = 0;
            SmoothedActivity = state.ReduceMotionActivity;
            return;
        }
        if (LastTimestamp is not { } previous)
        {
            LastTimestamp = date;
            SmoothedLevel = clampedLevel;
            SmoothedActivity = state.TargetActivity;
            return;
        }
        double rawDelta = Math.Max(0, (date - previous).TotalSeconds);
        LastTimestamp = date;
        if (!(rawDelta > 0)) return;

        Metrics.Record(rawDelta);
        double dt = Math.Min(rawDelta, MaxStep);
        Phase += dt * state.AngularVelocity;

        double levelAlpha = 1 - Math.Exp(-dt / 0.08);
        double activityAlpha = 1 - Math.Exp(-dt / 0.18);
        SmoothedLevel += (clampedLevel - SmoothedLevel) * levelAlpha;
        SmoothedActivity += (state.TargetActivity - SmoothedActivity) * activityAlpha;
    }
}

sealed record StatusPresentation(
    MarkState State,
    string Caption,
    bool ShowBadge,
    bool ShowStop,
    bool ShowDismiss,
    bool ShowReview,
    string? ReviewHeading,
    string? ReviewTarget)
{
    public static StatusPresentation Resolve(
        string workerTitle,
        string workerProgress,
        bool workerRunning,
        string? workerError,
        string sessionStatus,
        bool selected,
        bool team,
        bool folded,
        Step? pending,
        bool listening,
        bool speaking,
        bool synthesizing,
        bool previewing,
        bool workerCancelled = false)
    {
        bool busy = workerRunning || (selected && (previewing || synthesizing));
        bool active = busy || (selected && (listening || speaking));
        string trimmedStatus = sessionStatus.Trim();
        string trimmedProgress = workerProgress.Trim();
        string trimmedTitle = workerTitle.Trim();

        if (pending != null)
        {
            string label = Label(pending);
            string heading = pending.Action == "click" && pending.Message.Length > 0 ? pending.Message : label;
            string? target = pending.X is double x && pending.Y is double y
                ? $"Target {(int)(x * 100)}% across · {(int)(y * 100)}% down"
                : null;
            return new(MarkState.Review, heading, true, true, false, true, heading, target);
        }

        if (!string.IsNullOrEmpty(workerError))
            return new(MarkState.Error, workerError, true, false, true, false, null, null);

        string? taskCaption = FormatTaskCaption(trimmedProgress, trimmedTitle);
        bool showCancellation = workerCancelled && !active && trimmedProgress.Length > 0;

        string caption;
        MarkState state;
        if (selected && trimmedStatus.Length > 0)
        {
            caption = trimmedStatus;
            state = InferState(trimmedStatus, busy, listening, speaking);
        }
        else if (workerRunning)
        {
            caption = taskCaption ?? "Working";
            state = MarkState.Working;
        }
        else if (showCancellation)
        {
            caption = taskCaption ?? trimmedProgress;
            state = MarkState.Idle;
        }
        else if (selected && speaking)
        {
            caption = "Speaking";
            state = MarkState.Speaking;
        }
        else if (selected && synthesizing)
        {
            caption = "Working";
            state = MarkState.Working;
        }
        else if (busy)
        {
            caption = taskCaption ?? "Working";
            state = MarkState.Working;
        }
        else if (selected && listening)
        {
            caption = "Listening";
            state = MarkState.Listening;
        }
        else
        {
            caption = "Listening";
            state = MarkState.Idle;
        }

        bool hasTaskProgress = workerRunning && taskCaption != null;
        bool showBadge = (selected && trimmedStatus.Length > 0)
            || showCancellation
            || (folded && active)
            || (!folded && hasTaskProgress);
        bool showStop = active && (folded || workerRunning);
        bool showDismiss = !active && showBadge;

        return new(state, caption, showBadge, showStop, showDismiss, false, null, null);
    }

    public static string? FormatTaskCaption(string progress, string title)
    {
        if (progress.Length == 0 && title.Length == 0) return null;
        if (title.Length == 0) return progress;
        if (progress.Length == 0) return title;
        return string.Equals(progress, title, StringComparison.OrdinalIgnoreCase) ? title : $"{progress} · {title}";
    }

    static MarkState InferState(string status, bool busy, bool listening, bool speaking)
    {
        string lower = status.ToLowerInvariant();
        if (lower.Contains("reconnect") || lower.Contains("slow connection") || lower.Contains("retry"))
            return MarkState.Retrying;
        if (busy) return MarkState.Working;
        if (speaking) return MarkState.Speaking;
        if (listening) return MarkState.Listening;
        return MarkState.Idle;
    }

    // The short description of a step that is waiting for review.
    static string Label(Step step) => step.Action switch
    {
        "click" => "Click at the pointer",
        "scroll" => Step.ScrollLabel(step.Pixels),
        "type" => $"Type “{step.Text}”",
        "key" => $"Press {step.Text}",
        "done" => step.Message.Length > 0 ? step.Message : "Done",
        _ => step.Message.Length > 0 ? step.Message : "Here"
    };
}

/// Where the compact mark rests on its display.
abstract record PanelDock
{
    public sealed record TopCenter : PanelDock;
    public sealed record TopLeft : PanelDock;
    public sealed record TopRight : PanelDock;
    public sealed record Custom(double XRatio, double YRatio) : PanelDock;

    public string Encode() => this switch
    {
        Custom custom => new JsonObject { ["custom"] = new JsonObject { ["xRatio"] = custom.XRatio, ["yRatio"] = custom.YRatio } }.ToJsonString(),
        TopLeft => """{"topLeft":{}}""",
        TopRight => """{"topRight":{}}""",
        _ => """{"topCenter":{}}"""
    };

    /// Reads a saved dock. Anything unreadable rests at the top center.
    public static PanelDock Decode(string? text)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(text) && JsonNode.Parse(text) is JsonObject root)
            {
                if (root.ContainsKey("topLeft")) return new TopLeft();
                if (root.ContainsKey("topRight")) return new TopRight();
                if (root["custom"] is JsonObject custom && custom["xRatio"] is JsonValue x && custom["yRatio"] is JsonValue y)
                    return new Custom(x.GetValue<double>(), y.GetValue<double>());
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
        return new TopCenter();
    }
}

/// Placement keeps the Mac convention: x grows to the right and y grows upward, and an
/// anchor is the top center of the panel. Upward and Downward convert Windows rectangles.
static class PanelPlacement
{
    static double Rounded(double value) => Math.Round(value, MidpointRounding.AwayFromZero);

    public static CGPoint Anchor(
        PanelDock dock,
        CGRect visibleFrame,
        double panelWidth = 90,
        double margin = 14,
        double topInset = 2)
    {
        double halfWidth = Math.Min(panelWidth / 2, visibleFrame.Width / 2);
        double minX = visibleFrame.MinX + halfWidth + margin;
        double maxX = visibleFrame.MaxX - halfWidth - margin;
        double topY = visibleFrame.MaxY - topInset;

        double clampedMinX = Math.Min(minX, visibleFrame.MidX);
        double clampedMaxX = Math.Max(maxX, visibleFrame.MidX);

        switch (dock)
        {
            case PanelDock.TopLeft:
                return new(Rounded(clampedMinX), Rounded(topY));
            case PanelDock.TopRight:
                return new(Rounded(clampedMaxX), Rounded(topY));
            case PanelDock.Custom custom:
                double rx = Math.Min(1, Math.Max(0, custom.XRatio));
                double ry = Math.Min(1, Math.Max(0, custom.YRatio));
                double x = clampedMinX + (clampedMaxX - clampedMinX) * rx;
                double minY = visibleFrame.MinY + Math.Min(90, visibleFrame.Height);
                double y = minY + (topY - minY) * ry;
                return new(Rounded(x), Rounded(y));
            default:
                return new(Rounded(visibleFrame.MidX), Rounded(topY));
        }
    }

    /// Converts a drag translation (+x right, +y down) from `startAnchor`
    /// into a clamped top-center anchor (+x right, +y up) and snapped `PanelDock`.
    public static (CGPoint Anchor, PanelDock Dock) Dragged(
        CGPoint startAnchor,
        CGSize translation,
        CGRect visibleFrame,
        double panelWidth = 90,
        double panelHeight = 90,
        double margin = 14,
        double topInset = 2,
        double snapThreshold = 44)
    {
        double halfWidth = Math.Min(panelWidth / 2, visibleFrame.Width / 2);
        double minX = Math.Min(visibleFrame.MinX + halfWidth + margin, visibleFrame.MidX);
        double maxX = Math.Max(visibleFrame.MaxX - halfWidth - margin, visibleFrame.MidX);
        double topY = visibleFrame.MaxY - topInset;
        double minY = Math.Min(visibleFrame.MinY + Math.Max(panelHeight, 62), topY);

        // The translation grows downward. Anchors grow upward.
        double rawX = startAnchor.X + translation.Width;
        double rawY = startAnchor.Y - translation.Height;

        double clampedX = Math.Min(maxX, Math.Max(minX, rawX));
        double clampedY = Math.Min(topY, Math.Max(minY, rawY));

        if (Math.Abs(topY - clampedY) <= snapThreshold)
        {
            if (Math.Abs(clampedX - minX) <= snapThreshold)
                return (new(Rounded(minX), Rounded(topY)), new PanelDock.TopLeft());
            if (Math.Abs(clampedX - maxX) <= snapThreshold)
                return (new(Rounded(maxX), Rounded(topY)), new PanelDock.TopRight());
            if (Math.Abs(clampedX - visibleFrame.MidX) <= snapThreshold)
                return (new(Rounded(visibleFrame.MidX), Rounded(topY)), new PanelDock.TopCenter());
        }

        double xSpan = Math.Max(1, maxX - minX);
        double ySpan = Math.Max(1, topY - minY);
        double xRatio = (clampedX - minX) / xSpan;
        double yRatio = (clampedY - minY) / ySpan;
        return (new(Rounded(clampedX), Rounded(clampedY)), new PanelDock.Custom(xRatio, yRatio));
    }

    public static CGPoint CursorHome(CGPoint anchor, CGRect screenFrame) =>
        new(anchor.X - screenFrame.MinX + 31, screenFrame.MaxY - anchor.Y + 49);

    /// A Windows rectangle (y grows downward) in the upward convention used above.
    public static CGRect Upward(CGRect downward) =>
        new(downward.X, -(downward.Y + downward.Height), downward.Width, downward.Height);

    /// An anchor from above as a Windows point: the top center of the panel, y growing downward.
    public static CGPoint Downward(CGPoint anchor) => new(anchor.X, -anchor.Y);
}

sealed class ControlActions
{
    /// Called with the drag translation (+x right, +y down) and whether the gesture ended.
    public Action<CGSize, bool>? OnDrag;
    /// Resets the panel anchor back to top-center.
    public Action? OnResetPosition;
    /// Minimizes or hides the floating mark without altering active mic or task state.
    public Action? OnMinimize;
    /// Conditional feedback hook. When null, Send Feedback is omitted from the menu.
    public Action? OnSendFeedback;
    /// Quits the application. The app shuts down when this is null.
    public Action? OnQuit;
    /// Optional review denial hook. Falls back to stopping the active worker when null.
    public Action? OnDenyReview;
    /// Current panel dock position, used to show Reset Position when moved off top-center.
    public PanelDock Dock = new PanelDock.TopCenter();

    public ControlActions(
        Action<CGSize, bool>? onDrag = null,
        Action? onResetPosition = null,
        Action? onMinimize = null,
        Action? onSendFeedback = null,
        Action? onQuit = null,
        Action? onDenyReview = null,
        PanelDock? dock = null)
    {
        OnDrag = onDrag;
        OnResetPosition = onResetPosition;
        OnMinimize = onMinimize;
        OnSendFeedback = onSendFeedback;
        OnQuit = onQuit;
        OnDenyReview = onDenyReview;
        Dock = dock ?? new PanelDock.TopCenter();
    }
}

readonly record struct CalloutLayout(CGPoint NoteCenter, CGPoint ArrowStart, CGPoint ArrowTip, CGPoint ArrowControl);

static class FlightGeometry
{
    public static readonly CGSize NoteSize = new(268, 84);

    public static CalloutLayout CalloutLayout(CGPoint point, CGSize bounds, CGSize? noteSize = null, double edgePadding = 16)
    {
        var note = noteSize ?? NoteSize;
        double width = Math.Max(1, bounds.Width);
        double height = Math.Max(1, bounds.Height);
        double dx = point.X < width / 2 ? 1 : -1;
        double dy = point.Y < height / 2 ? 1 : -1;
        double offsetY = point.Y < 140 ? 188 : 110;

        double halfW = note.Width / 2 + edgePadding;
        double halfH = note.Height / 2 + edgePadding;
        double clampedX = Math.Min(Math.Max(halfW, width - halfW), Math.Max(halfW, point.X + dx * 190));
        double clampedY = Math.Min(Math.Max(halfH, height - halfH), Math.Max(halfH, point.Y + dy * offsetY));

        var tip = new CGPoint(
            Math.Min(width - 8, Math.Max(8, point.X + dx * 23)),
            Math.Min(height - 8, Math.Max(8, point.Y + dy * 22)));
        var start = new CGPoint(
            Math.Min(width - 12, Math.Max(12, point.X + dx * 85)),
            clampedY);
        var control = new CGPoint(
            Math.Min(width - 8, Math.Max(8, tip.X + dx * 34)),
            Math.Min(height - 8, Math.Max(8, tip.Y + dy * 34)));
        return new(new(clampedX, clampedY), start, tip, control);
    }
}
