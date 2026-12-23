namespace DoomsMagic;

public class MarkPointerProgressTests
{
    // Position, drag, snap, multi-display, minimize, quit, conditional feedback

    [Fact]
    public void TestPanelPlacementAnchorsAndMultiDisplayNegativeOrigin()
    {
        var primary = new CGRect(0, 25, 1440, 875);
        var center = PanelPlacement.Anchor(new PanelDock.TopCenter(), primary);
        Assert.Equal(new CGPoint(720, 898), center);

        var left = PanelPlacement.Anchor(new PanelDock.TopLeft(), primary, panelWidth: 90, margin: 14);
        Assert.Equal(new CGPoint(59, 898), left);

        var right = PanelPlacement.Anchor(new PanelDock.TopRight(), primary, panelWidth: 90, margin: 14);
        Assert.Equal(new CGPoint(1381, 898), right);

        // Secondary display with negative x origin.
        var secondary = new CGRect(-1920, 0, 1920, 1055);
        var secCenter = PanelPlacement.Anchor(new PanelDock.TopCenter(), secondary);
        Assert.Equal(new CGPoint(-960, 1053), secCenter);
        var secLeft = PanelPlacement.Anchor(new PanelDock.TopLeft(), secondary, panelWidth: 90, margin: 14);
        Assert.Equal(new CGPoint(-1861, 1053), secLeft);
    }

    [Fact]
    public void TestPanelDragSnapsToCornersAndClampsToVisibleFrame()
    {
        var visible = new CGRect(0, 25, 1440, 875);
        var start = PanelPlacement.Anchor(new PanelDock.TopCenter(), visible);

        // Drag far left along top edge -> snaps to topLeft and clamps inside frame.
        var draggedLeft = PanelPlacement.Dragged(start, new CGSize(-900, -50), visible);
        Assert.Equal(new PanelDock.TopLeft(), draggedLeft.Dock);
        Assert.Equal(59, draggedLeft.Anchor.X);
        Assert.Equal(898, draggedLeft.Anchor.Y);

        // Drag far right along top edge -> snaps to topRight.
        var draggedRight = PanelPlacement.Dragged(start, new CGSize(900, 10), visible);
        Assert.Equal(new PanelDock.TopRight(), draggedRight.Dock);
        Assert.Equal(1381, draggedRight.Anchor.X);
        Assert.Equal(898, draggedRight.Anchor.Y);

        // Drag back near top center -> snaps to topCenter.
        var backToCenter = PanelPlacement.Dragged(draggedLeft.Anchor, new CGSize(650, 0), visible);
        Assert.Equal(new PanelDock.TopCenter(), backToCenter.Dock);
        Assert.Equal(start, backToCenter.Anchor);

        // Drag down into workspace -> custom placement clamped above bottom edge.
        var custom = PanelPlacement.Dragged(start, new CGSize(200, 300), visible);
        var dock = Assert.IsType<PanelDock.Custom>(custom.Dock);
        Assert.True(dock.XRatio > 0.5);
        Assert.True(dock.YRatio < 0.8);
        Assert.Equal(920, custom.Anchor.X);
        Assert.Equal(598, custom.Anchor.Y);

        // Cursor home tracks moved anchor cleanly.
        var screen = new CGRect(0, 0, 1440, 900);
        var home = PanelPlacement.CursorHome(draggedRight.Anchor, screen);
        Assert.Equal(new CGPoint(1412, 51), home);
    }

    // The session half of this test runs on a real desktop as the check
    // "Folding keeps the draft, the microphone and the task".
    [Fact]
    public void TestFoldAndMinimizePreserveIndependentMicAndTaskState()
    {
        // Conditional feedback and minimize hooks behave independently.
        var withoutFeedback = new ControlActions();
        Assert.Null(withoutFeedback.OnSendFeedback);
        Assert.Equal(new PanelDock.TopCenter(), withoutFeedback.Dock);

        bool minimized = false, feedbackTriggered = false, quitTriggered = false;
        var withHooks = new ControlActions(
            onMinimize: () => minimized = true,
            onSendFeedback: () => feedbackTriggered = true,
            onQuit: () => quitTriggered = true,
            dock: new PanelDock.TopRight());
        Assert.NotNull(withHooks.OnSendFeedback);
        withHooks.OnMinimize?.Invoke();
        withHooks.OnSendFeedback?.Invoke();
        withHooks.OnQuit?.Invoke();
        Assert.True(minimized);
        Assert.True(feedbackTriggered);
        Assert.True(quitTriggered);
        Assert.Equal(new PanelDock.TopRight(), withHooks.Dock);
    }

    // Status, progress, review, retries, error, cancellation

    [Fact]
    public void TestStatusPresentationAcrossLifecycleStates()
    {
        // Idle folded: no badge.
        var idle = StatusPresentation.Resolve(
            workerTitle: "", workerProgress: "", workerRunning: false, workerError: null,
            sessionStatus: "", selected: true, team: false, folded: true, pending: null,
            listening: false, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal(MarkState.Idle, idle.State);
        Assert.False(idle.ShowBadge);
        Assert.False(idle.ShowStop);

        // Listening folded: compact status strip with Stop.
        var listening = StatusPresentation.Resolve(
            workerTitle: "", workerProgress: "", workerRunning: false, workerError: null,
            sessionStatus: "", selected: true, team: false, folded: true, pending: null,
            listening: true, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal(MarkState.Listening, listening.State);
        Assert.Equal("Listening", listening.Caption);
        Assert.True(listening.ShowBadge);
        Assert.True(listening.ShowStop);

        // Single-worker active task with title and progress (no dangling separators).
        var workingBoth = StatusPresentation.Resolve(
            workerTitle: "Play 2048 autonomously", workerProgress: "Press New Game",
            workerRunning: true, workerError: null, sessionStatus: "",
            selected: true, team: false, folded: true, pending: null,
            listening: true, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal(MarkState.Working, workingBoth.State);
        Assert.Equal("Press New Game · Play 2048 autonomously", workingBoth.Caption);
        Assert.True(workingBoth.ShowBadge);
        Assert.True(workingBoth.ShowStop);

        // Single-worker active task with title only (no leading " · ").
        var workingTitleOnly = StatusPresentation.Resolve(
            workerTitle: "Build the Swiss clock", workerProgress: "",
            workerRunning: true, workerError: null, sessionStatus: "",
            selected: true, team: true, folded: true, pending: null,
            listening: false, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal("Build the Swiss clock", workingTitleOnly.Caption);

        // Expanded composer while worker is running still shows task progress badge.
        var workingExpanded = StatusPresentation.Resolve(
            workerTitle: "Play 2048 autonomously", workerProgress: "",
            workerRunning: true, workerError: null, sessionStatus: "",
            selected: true, team: false, folded: false, pending: null,
            listening: false, speaking: false, synthesizing: false, previewing: false);
        Assert.True(workingExpanded.ShowBadge);
        Assert.True(workingExpanded.ShowStop);

        // Retrying / connection stall status.
        var retrying = StatusPresentation.Resolve(
            workerTitle: "Paint Starry Night", workerProgress: "",
            workerRunning: true, workerError: null, sessionStatus: "Reconnecting…",
            selected: true, team: false, folded: true, pending: null,
            listening: false, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal(MarkState.Retrying, retrying.State);
        Assert.Equal("Reconnecting…", retrying.Caption);

        // Review / consequential action check takes priority over running.
        var pending = new Step("click", X: 0.42, Y: 0.65, Message: "Click Send");
        var review = StatusPresentation.Resolve(
            workerTitle: "Draft email", workerProgress: "Confirming",
            workerRunning: true, workerError: null, sessionStatus: "Working",
            selected: true, team: false, folded: true, pending: pending,
            listening: true, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal(MarkState.Review, review.State);
        Assert.True(review.ShowReview);
        Assert.True(review.ShowStop);
        Assert.False(review.ShowDismiss);
        Assert.Equal("Click Send", review.ReviewHeading);
        Assert.Equal("Target 42% across · 65% down", review.ReviewTarget);

        // Denied access / error state shows error and Dismiss button.
        var denied = StatusPresentation.Resolve(
            workerTitle: "Open Notes", workerProgress: "",
            workerRunning: false, workerError: "Accessibility access is required.",
            sessionStatus: "", selected: true, team: false, folded: true, pending: null,
            listening: false, speaking: false, synthesizing: false, previewing: false);
        Assert.Equal(MarkState.Error, denied.State);
        Assert.Equal("Accessibility access is required.", denied.Caption);
        Assert.True(denied.ShowDismiss);
        Assert.False(denied.ShowStop);
    }

    // Independent pointers, changed targets, Flight geometry

    [Fact]
    public void TestFlightBoundsDegenerateDurationAndLongSettledElapsed()
    {
        var shortFlight = new Flight(new CGPoint(100, 100), new CGPoint(500, 400)) { Duration = 0 };
        Assert.True(shortFlight.SafeDuration > 0);
        Assert.Equal(1, shortFlight.Progress(0.01, reduceMotion: false));
        Assert.Equal(shortFlight.Origin, shortFlight.Point(-0.5));
        Assert.Equal(shortFlight.Target, shortFlight.Point(1.5));

        // Long duration flight still settles completely at settledElapsed.
        var longFlight = new Flight(new CGPoint(50, 50), new CGPoint(900, 700))
            { Duration = 1.4, Click = true, Callout = "New Game", WorkerLabel = "2048" };
        Assert.Equal(1, longFlight.Progress(longFlight.SettledElapsed, reduceMotion: false));
        Assert.Equal(1, longFlight.Pulse(longFlight.SettledElapsed, reduceMotion: false));
        Assert.Equal(1, longFlight.Reveal(longFlight.SettledElapsed, reduceMotion: false));
        Assert.Equal(1, longFlight.Fade(longFlight.SettledElapsed, reduceMotion: false));
        Assert.Equal("2048", longFlight.WorkerLabel);

        // Reduce motion snaps immediately even at elapsed == 0.
        Assert.Equal(1, longFlight.Progress(0, reduceMotion: true));
        Assert.Equal(1, longFlight.Pulse(0, reduceMotion: true));
        Assert.Equal(1, longFlight.Reveal(0, reduceMotion: true));
        Assert.Equal(1, longFlight.Fade(0, reduceMotion: true));
    }

    [Fact]
    public void TestCalloutLayoutStaysInsideScreenBoundsAtAllCorners()
    {
        var bounds = new CGSize(1280, 800);
        var noteSize = new CGSize(268, 84);
        var corners = new[]
        {
            new CGPoint(10, 10),
            new CGPoint(1270, 10),
            new CGPoint(10, 790),
            new CGPoint(1270, 790)
        };
        foreach (var corner in corners)
        {
            var layout = FlightGeometry.CalloutLayout(corner, bounds, noteSize);
            Assert.True(layout.NoteCenter.X - noteSize.Width / 2 >= 0);
            Assert.True(layout.NoteCenter.X + noteSize.Width / 2 <= bounds.Width);
            Assert.True(layout.NoteCenter.Y - noteSize.Height / 2 >= 0);
            Assert.True(layout.NoteCenter.Y + noteSize.Height / 2 <= bounds.Height);
        }
    }

    [Fact]
    public void TestIndependentWorkerPointersAndChangedTarget()
    {
        var first = new WorkerPointer();
        var second = new WorkerPointer();
        var size = new CGSize(1440, 900);

        first.Fly(new Step("click", X: 0.25, Y: 0.30, Message: "New Game"), size);
        second.Fly(new Step("point", X: 0.75, Y: 0.60, Message: "Clock hand"), size);

        Assert.Equal(new CGPoint(360, 270), first.Flight?.Target);
        Assert.Equal(new CGPoint(1080, 540), second.Flight?.Target);
        Assert.True(first.Flight?.Click);
        Assert.Equal("Clock hand", second.Flight?.Callout);

        // Changed target on first worker starts from previous target and leaves second untouched.
        first.Fly(new Step("click", X: 0.50, Y: 0.50), size);
        Assert.Equal(new CGPoint(360, 270), first.Flight?.Origin);
        Assert.Equal(new CGPoint(720, 450), first.Flight?.Target);
        Assert.Equal(new CGPoint(1080, 540), second.Flight?.Target);

        // Cancelling first worker clears only its cursor.
        first.ClearCursor();
        Assert.Null(first.Flight);
        Assert.NotNull(second.Flight);
    }

    // Frame pacing, smooth state transitions and reduced motion

    [Fact]
    public void TestMarkClockMonotonicPhaseStallClampingAndReduceMotion()
    {
        var clock = new MarkClock(initialPhase: 1.0);
        var t = new DateTimeOffset(2032, 9, 10, 0, 0, 0, TimeSpan.Zero);
        clock.Advance(t, MarkState.Idle, rawLevel: 0, reduceMotion: false);

        // 60 fps steady pacing with active mic level and state transitions.
        var states = new[] { MarkState.Idle, MarkState.Listening, MarkState.Working, MarkState.Review,
            MarkState.Retrying, MarkState.Speaking, MarkState.Idle };
        double previousPhase = clock.Phase;
        foreach (var state in states)
        {
            for (int frame = 0; frame < 15; frame++)
            {
                t = t.AddSeconds(1.0 / 60.0);
                double mic = state == MarkState.Listening ? frame % 5 * 0.2 : 0.0;
                clock.Advance(t, state, mic, reduceMotion: false);
                Assert.True(clock.Phase >= previousPhase, $"Phase must remain monotonic across state {state}");
                previousPhase = clock.Phase;
            }
        }
        Assert.Equal(0, clock.Metrics.DroppedFrames);
        Assert.True(clock.Metrics.AverageDelta < 0.02);

        // A 450 ms interface stall during model or microphone work: the step is clamped to 50 ms.
        double beforeStall = clock.Phase;
        t = t.AddSeconds(0.45);
        clock.Advance(t, MarkState.Working, rawLevel: 0.9, reduceMotion: false);
        double maxPhaseJump = MarkClock.MaxStep * MarkState.Working.AngularVelocity + 1e-9;
        Assert.True(clock.Phase - beforeStall <= maxPhaseJump);
        Assert.Equal(1, clock.Metrics.DroppedFrames);

        // Reduced motion freezes the phase and snaps to the static activity of the state.
        double frozenPhase = clock.Phase;
        t = t.AddSeconds(0.5);
        clock.Advance(t, MarkState.Working, rawLevel: 1.0, reduceMotion: true);
        Assert.Equal(frozenPhase, clock.Phase);
        Assert.Equal(0, clock.SmoothedLevel);
        Assert.Equal(MarkState.Working.ReduceMotionActivity, clock.SmoothedActivity);
    }

    // Baseline signatures and rendering. Hosting the views runs on a real desktop
    // as the check "Controls, mark image and flight render".
    [Fact]
    public void TestControlsAndMotionBaselineSignaturesRenderCleanly()
    {
        var actions = new ControlActions(dock: new PanelDock.TopLeft());
        Assert.Equal(new PanelDock.TopLeft(), actions.Dock);
        Assert.Null(actions.OnDrag);

        // The symbol starts with its closed hexagon and stays inside its square, loud or at rest.
        foreach (bool small in new[] { false, true })
        {
            var lines = MarkStroke.Lines(18, time: 0, level: 1, activity: 1, MarkState.Listening, small);
            Assert.Equal(7, lines[0].Length);
            Assert.Equal(lines[0][0], lines[0][^1]);
            Assert.All(lines.SelectMany(line => line), p => Assert.True(p.X > 0 && p.X < 18 && p.Y > 0 && p.Y < 18));
        }

        // A flight poses cleanly from its first frame to rest.
        var flight = new Flight(CGPoint.Zero, new CGPoint(200, 150)) { Click = true, Callout = "Target", WorkerLabel = "W1" };
        var first = FlightPose.At(flight, 0, reduce: false);
        Assert.Equal(CGPoint.Zero, first.Point);
        Assert.False(first.ShowClick);
        Assert.False(first.ShowCallout);
        var rest = FlightPose.At(flight, flight.SettledElapsed, reduce: false);
        Assert.Equal(flight.Target, rest.Point);
        Assert.True(rest.ShowClick && rest.ShowCallout);
        Assert.Equal(1, rest.ScaleX);
        Assert.Equal(1, rest.ScaleY);
        Assert.Equal(0, rest.Rotation, 9);
        var reduced = FlightPose.At(flight, 0, reduce: true);
        Assert.Equal(flight.Target, reduced.Point);
        Assert.Equal(0, reduced.Stretch);
        Assert.Equal(0.24, reduced.HaloOpacity);
    }
}
