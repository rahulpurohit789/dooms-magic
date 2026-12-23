namespace DoomsMagic;

file sealed class MockHumanInputProbe : HumanInputProbe
{
    public CGPoint? Pointer = new CGPoint(100, 100);
    public double? IdleSeconds = 10.0;

    public CGPoint? CurrentPointerLocation() => Pointer;
    public double? SecondsSinceLastHardwareInput() => IdleSeconds;
}

/// A clock the test moves by hand. Sleeping advances it, so no test waits for real time.
file sealed class ManualClock
{
    public TimeSpan Current = TimeSpan.FromSeconds(100);
    public int Sleeps;
    public Action<int>? OnSleep;

    public TimeSpan Now() => Current;
    public DateTimeOffset Wall() => DateTimeOffset.UnixEpoch + Current;

    public Task Sleep(TimeSpan duration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Current += duration;
        Sleeps++;
        OnSleep?.Invoke(Sleeps);
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

file abstract record RecordedEvent
{
    public sealed record Move(CGPoint Point) : RecordedEvent;
    public sealed record Click(CGPoint Point, PointerButton Button, int Clicks, KeyModifiers Modifiers) : RecordedEvent;
    public sealed record MouseDown(CGPoint Point, PointerButton Button, KeyModifiers Modifiers) : RecordedEvent;
    public sealed record MouseDrag(CGPoint Point, PointerButton Button) : RecordedEvent;
    public sealed record MouseUp(CGPoint Point, PointerButton Button, KeyModifiers Modifiers) : RecordedEvent;
    public sealed record Scroll(CGPoint Point, int DeltaY, int DeltaX) : RecordedEvent;
    public sealed record KeyDown(ushort Code, KeyModifiers Modifiers, string Units = "") : RecordedEvent;
    public sealed record KeyUp(ushort Code, KeyModifiers Modifiers, string Units = "") : RecordedEvent;
    public sealed record AxInsert(string Text, int Pid) : RecordedEvent;
}

file sealed class MockDesktopDriver : DesktopDriver
{
    public bool AccessibilityTrusted = true;
    public bool ScreenCaptureAuthorized = true;
    public CGRect Bounds = new(0, 0, 1280, 800);
    public int? FrontPID = 4242;
    public CGPoint? Pointer = new CGPoint(640, 400);
    public HashSet<int> VisibleWindowPIDs = new() { 4242 };
    public HashSet<nint> VisibleWindowIDs = new() { 101 };
    public bool AllowHit = true;
    public bool AxWritable = true;
    public List<byte[]> Frames = new() { Enumerable.Repeat((byte)40, 128 * 80).ToArray() };
    public int FrameIndex;
    public List<RecordedEvent> Events = new();
    public Action<RecordedEvent>? OnEvent;

    public Desktop MakeDesktop(ManualClock clock) =>
        new(1, new CGRect(0, 0, 1280, 800), driver: this, now: clock.Now, sleep: clock.Sleep);

    public bool IsAccessibilityTrusted() => AccessibilityTrusted;
    public bool IsScreenCaptureAuthorized() => ScreenCaptureAuthorized;
    public CGRect DisplayBounds(uint id) => Bounds;
    public int? FrontmostPID() => FrontPID;
    public CGPoint? CurrentPointerLocation() => Pointer;

    public bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds) =>
        VisibleWindowPIDs.Contains(pid) && (windowID is not nint id || VisibleWindowIDs.Contains(id));

    public void VerifyHit(CGPoint point, int pid)
    {
        if (!AllowHit) throw new UserIssue("The pointer is outside the focused window. Bring the intended app forward.");
    }

    public Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token)
    {
        if (!ScreenCaptureAuthorized)
            throw new UserIssue("Windows blocked screen capture. Unlock the desktop, then reopen Doom's Magic.");
        if (Bounds != expectedBounds) throw new UserIssue("Display changed. Reopen Doom's Magic.");
        var pixels = Frames[Math.Min(FrameIndex, Frames.Count - 1)];
        if (FrameIndex + 1 < Frames.Count) FrameIndex++;
        return Task.FromResult((new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, pixels));
    }

    void Record(RecordedEvent recorded)
    {
        Events.Add(recorded);
        OnEvent?.Invoke(recorded);
    }

    public void PostMouseMove(CGPoint point) { Pointer = point; Record(new RecordedEvent.Move(point)); }
    public void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers)
    { Pointer = point; Record(new RecordedEvent.Click(point, button, clicks, modifiers)); }
    public void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers)
    { Pointer = point; Record(new RecordedEvent.MouseDown(point, button, modifiers)); }
    public void PostMouseDrag(CGPoint point, PointerButton button)
    { Pointer = point; Record(new RecordedEvent.MouseDrag(point, button)); }
    public void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers)
    { Pointer = point; Record(new RecordedEvent.MouseUp(point, button, modifiers)); }
    public void PostScroll(CGPoint point, int deltaY, int deltaX) => Record(new RecordedEvent.Scroll(point, deltaY, deltaX));
    public void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units) =>
        Record(new RecordedEvent.KeyDown(code, modifiers, new string(units)));
    public void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units) =>
        Record(new RecordedEvent.KeyUp(code, modifiers, new string(units)));

    public bool InsertAXText(string text, int pid)
    {
        if (!AxWritable) return false;
        Record(new RecordedEvent.AxInsert(text, pid));
        return true;
    }
}

public class ActionExecutionTests
{
    const ushort Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28, W = 0x57, Q = 0x51;
    static readonly CGRect testBounds = new(0, 0, 1280, 800);
    static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    static byte[] BlankFrame(byte value = 40) => Enumerable.Repeat(value, 128 * 80).ToArray();

    static void PaintRect(byte[] frame, int x, int y, int w, int h, byte value)
    {
        for (int py = Math.Max(0, y); py < Math.Min(80, y + h); py++)
            for (int px = Math.Max(0, x); px < Math.Min(128, x + w); px++)
                frame[py * 128 + px] = value;
    }

    [Fact]
    public void TestInputValidationAndKeyMapping()
    {
        Assert.Equal(Left, DesktopKeyCode.Code("left"));
        Assert.Equal(W, DesktopKeyCode.Code("W"));
        Assert.Equal(Q, DesktopKeyCode.Code(" q "));
        Assert.Null(DesktopKeyCode.Code("command"));
        Assert.Equal(DesktopKeyCode.Code("backspace"), DesktopKeyCode.Code("delete"));
        Assert.NotEqual(DesktopKeyCode.Code("forwarddelete"), DesktopKeyCode.Code("delete"));

        new DesktopInput.Move(new(0.5, 0.5), 4).Validated();
        new DesktopInput.Click(new(0.25, 0.75), PointerButton.Right, 2, KeyModifiers.Ctrl).Validated();
        new DesktopInput.Scroll(new(0.5, 0.5), -120, 20, 3).Validated();
        new DesktopInput.Drag(new CGPoint[] { new(0.1, 0.1), new(0.8, 0.8) }).Validated();
        new DesktopInput.Key("w", KeyModifiers.Ctrl).Validated();
        new DesktopInput.KeyHold("w", Ms(50)).Validated();
        new DesktopInput.Type("hello").Validated();

        var bridged = DesktopInput.FromAction(new Step("click", X: 0.3, Y: 0.4));
        Assert.Equal(new DesktopInput.Click(new(0.3, 0.4)), bridged);

        Assert.Throws<UserIssue>(() => new DesktopInput.Move(new(-0.1, 0.5)).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Move(new(0.5, 0.5), 0).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Click(new(0.5, 0.5), Clicks: 4).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Scroll(new(0.5, 0.5), 0, 0).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Scroll(new(0.5, 0.5), 3000).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Drag(new CGPoint[] { new(0.2, 0.2) }).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Key("unknown_key").Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.KeyHold("w", Ms(5)).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.KeyHold("w", TimeSpan.FromSeconds(5)).Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Type("").Validated());
        Assert.Throws<UserIssue>(() => new DesktopInput.Type("line1\nline2").Validated());
        Assert.Throws<UserIssue>(() => DesktopInput.FromAction(new Step("click", Control: 1)));
    }

    [Fact]
    public async Task TestDeniedAccessAccessibilityAndScreenCapture()
    {
        var driver = new MockDesktopDriver { AccessibilityTrusted = false };
        var desktop = driver.MakeDesktop(new());

        Assert.Throws<UserIssue>(() => desktop.Perform(new Step("key", Text: "left"), 4242));
        var denied = await Assert.ThrowsAsync<UserIssue>(() => desktop.Perform(new DesktopInput.Click(new(0.5, 0.5)), 4242));
        Assert.Contains("blocked desktop input", denied.Message);
        Assert.Empty(driver.Events);

        driver.AccessibilityTrusted = true;
        driver.ScreenCaptureAuthorized = false;
        denied = await Assert.ThrowsAsync<UserIssue>(() => desktop.Screenshot());
        Assert.Contains("blocked screen capture", denied.Message);
    }

    [Fact]
    public async Task TestChangedTargetDisplayAndFrontmostApp()
    {
        var driver = new MockDesktopDriver();
        var desktop = driver.MakeDesktop(new());

        driver.FrontPID = 9999;
        Assert.Throws<UserIssue>(() => desktop.Perform(new Step("key", Text: "return"), 4242));
        Assert.Empty(driver.Events);

        driver.FrontPID = 4242;
        driver.Bounds = new(0, 0, 1920, 1080);
        Assert.Throws<UserIssue>(() => desktop.Perform(new Step("key", Text: "return"), 4242));

        driver.Bounds = testBounds;
        driver.AllowHit = false;
        var outside = await Assert.ThrowsAsync<UserIssue>(() => desktop.Perform(new DesktopInput.Click(new(0.5, 0.5)), 4242));
        Assert.Contains("outside the focused window", outside.Message);

        // The front app switches in the middle of typing one character at a time.
        driver.AllowHit = true;
        driver.AxWritable = false;
        int keyCount = 0;
        driver.OnEvent = recorded =>
        {
            if (recorded is RecordedEvent.KeyUp && ++keyCount == 2) driver.FrontPID = 7777;
        };
        var stopped = await Assert.ThrowsAsync<UserIssue>(() => desktop.Perform(new DesktopInput.Type("abcdef"), 4242));
        Assert.Contains("active app changed", stopped.Message);
        Assert.Equal(2, keyCount);
    }

    [Fact]
    public async Task TestPreciseMovementScrollDragAndKeyHold()
    {
        var driver = new MockDesktopDriver { Pointer = new CGPoint(0, 0) };
        var desktop = driver.MakeDesktop(new());

        await desktop.Perform(new DesktopInput.Move(new(0.5, 0.5), 4), 4242);
        var movePoints = driver.Events.OfType<RecordedEvent.Move>().Select(move => move.Point).ToList();
        Assert.Equal(4, movePoints.Count);
        Assert.Equal(new CGPoint(640, 400), movePoints[^1]);

        driver.Events.Clear();
        await desktop.Perform(new DesktopInput.Scroll(new(0.5, 0.5), -103, 11, 3), 4242);
        var scrollEvents = driver.Events.OfType<RecordedEvent.Scroll>().ToList();
        Assert.Equal(3, scrollEvents.Count);
        Assert.Equal(-103, scrollEvents.Sum(scroll => scroll.DeltaY));
        Assert.Equal(11, scrollEvents.Sum(scroll => scroll.DeltaX));

        driver.Events.Clear();
        var path = new CGPoint[] { new(0.1, 0.2), new(0.4, 0.5), new(0.7, 0.8) };
        await desktop.Perform(new DesktopInput.Drag(path, PointerButton.Left, Ms(2)), 4242);
        Assert.Equal(new RecordedEvent[]
        {
            new RecordedEvent.MouseDown(desktop.GlobalPoint(path[0]), PointerButton.Left, KeyModifiers.None),
            new RecordedEvent.MouseDrag(desktop.GlobalPoint(path[1]), PointerButton.Left),
            new RecordedEvent.MouseDrag(desktop.GlobalPoint(path[2]), PointerButton.Left),
            new RecordedEvent.MouseUp(desktop.GlobalPoint(path[2]), PointerButton.Left, KeyModifiers.None)
        }, driver.Events);

        driver.Events.Clear();
        await desktop.Perform(new DesktopInput.KeyHold("w", KeyModifiers.Shift, Ms(35)), 4242);
        Assert.Equal(new RecordedEvent[]
        {
            new RecordedEvent.KeyDown(W, KeyModifiers.Shift),
            new RecordedEvent.KeyUp(W, KeyModifiers.Shift)
        }, driver.Events);
    }

    [Fact]
    public async Task TestCancellationMidDragAndKeyHoldReleasesInput()
    {
        var driver = new MockDesktopDriver();
        var clock = new ManualClock();
        var desktop = driver.MakeDesktop(clock);

        var dragPath = Enumerable.Range(0, 10).Select(index => new CGPoint(0.1 + index * 0.08, 0.5)).ToArray();
        using var dragStop = new CancellationTokenSource();
        clock.OnSleep = count => { if (count == 2) dragStop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            desktop.Perform(new DesktopInput.Drag(dragPath, stepInterval: Ms(25)), 4242, token: dragStop.Token));
        Assert.Contains(driver.Events, recorded => recorded is RecordedEvent.MouseDown);
        Assert.IsType<RecordedEvent.MouseUp>(driver.Events[^1]);
        Assert.Single(driver.Events.OfType<RecordedEvent.MouseUp>());

        driver.Events.Clear();
        clock.Sleeps = 0;
        using var holdStop = new CancellationTokenSource();
        clock.OnSleep = count => { if (count == 2) holdStop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            desktop.Perform(new DesktopInput.KeyHold("w", Ms(400)), 4242, token: holdStop.Token));
        Assert.Equal(new RecordedEvent[]
        {
            new RecordedEvent.KeyDown(W, KeyModifiers.None),
            new RecordedEvent.KeyUp(W, KeyModifiers.None)
        }, driver.Events);
    }

    [Fact]
    public async Task TestRetriesAndConsequentialSafety()
    {
        var driver = new MockDesktopDriver();
        var baseFrame = BlankFrame(40);
        var changed = BlankFrame(40);
        PaintRect(changed, 20, 20, 30, 30, 200);
        var desktop = driver.MakeDesktop(new());
        var fastPolicy = new ObservationPolicy(Ms(30), Ms(15), 12, 0.01, null, 0.05, false, null);

        // A click changes things, so it is never sent again, even when three attempts are allowed.
        driver.Frames = new() { baseFrame, baseFrame, baseFrame, baseFrame };
        driver.FrameIndex = 0;
        var clickResult = await desktop.ExecuteAndObserve(new DesktopInput.Click(new(0.5, 0.5)), 4242,
            baseline: baseFrame, policy: fastPolicy, retry: ExecutionRetryPolicy.Safe(3, Ms(5)));
        Assert.Equal(1, clickResult.Attempts);
        Assert.Equal(ObservationOutcome.Stalled, clickResult.Observation.Outcome);
        Assert.Single(driver.Events.OfType<RecordedEvent.Click>());

        // Moving the pointer changes nothing by itself, so it may be retried until the screen responds.
        driver.Events.Clear();
        driver.Frames = new() { baseFrame, baseFrame, baseFrame, changed };
        driver.FrameIndex = 0;
        int moveCount = 0;
        driver.OnEvent = recorded =>
        {
            if (recorded is RecordedEvent.Move && ++moveCount == 2)
            {
                driver.Frames = new() { changed };
                driver.FrameIndex = 0;
            }
        };
        var moveResult = await desktop.ExecuteAndObserve(new DesktopInput.Move(new(0.25, 0.3)), 4242,
            baseline: baseFrame, policy: fastPolicy, retry: ExecutionRetryPolicy.Safe(3, Ms(5)));
        Assert.Equal(2, moveResult.Attempts);
        Assert.Equal(ObservationOutcome.Changed, moveResult.Observation.Outcome);
        Assert.True(moveResult.Observation.Changed);
    }

    [Fact]
    public void TestPixelDiffWholeFrameAndLocalizedRegion()
    {
        var before = BlankFrame(50);
        var after = BlankFrame(50);
        // A 6 by 6 block is 36 of 10,240 pixels: under the whole-frame threshold, clear inside its region.
        PaintRect(after, 60, 36, 6, 6, 210);
        var region = new CGRect(0.45, 0.42, 0.10, 0.12);
        var diff = Desktop.PixelDiff(before, after, region: region);
        Assert.Equal(36, diff.ChangedPixels);
        Assert.True(diff.Ratio < 0.005);
        Assert.True((diff.RegionRatio ?? 0) > 0.20);
    }

    [Fact]
    public void TestHumanTakeoverAndHandoff()
    {
        var probe = new MockHumanInputProbe();
        var clock = new ManualClock();
        var monitor = new HumanTakeoverMonitor(probe, 16, Ms(45), Ms(500), clock.Wall);

        // The pointer Doom's Magic moved does not count as the person moving it.
        monitor.RecordSyntheticPointer(new(200, 200));
        probe.Pointer = new CGPoint(205, 204);
        probe.IdleSeconds = 0.01;
        Assert.Null(monitor.CheckTakeover(4242, 4242));

        // The person moves the pointer far away.
        clock.Current += Ms(100);
        probe.IdleSeconds = 5.0;
        probe.Pointer = new CGPoint(450, 200);
        var moveEvent = monitor.CheckTakeover(4242, 4242);
        Assert.Equal(HumanTakeoverKind.PointerMoved, moveEvent?.Kind);
        Assert.True(monitor.IsHumanInControl);
        Assert.Throws<UserIssue>(() => monitor.EnsureAssistantControl(4242, 4242));

        // After the cooldown and a fresh pointer position, a key or button press takes over.
        clock.Current += Ms(600);
        monitor.ResumeAssistantControl();
        clock.Current += Ms(100);
        probe.IdleSeconds = 0.02;
        var hardwareEvent = monitor.CheckTakeover(4242, 4242);
        Assert.Equal(HumanTakeoverKind.HardwareInput, hardwareEvent?.Kind);

        // Control taken in words stays with the person until they hand it back.
        monitor.MarkHumanControl("I'm controlling it right now");
        Assert.True(monitor.IsHumanInControl);
        clock.Current += TimeSpan.FromSeconds(10);
        Assert.True(monitor.IsHumanInControl);
        monitor.ResumeAssistantControl();
        Assert.False(monitor.IsHumanInControl);
    }

    [Fact]
    public void TestLatencyTrackerStages()
    {
        var clock = new ManualClock();
        var tracker = new ActionLatencyTracker(clock.Current, clock.Now);

        clock.Current += Ms(120);
        tracker.MarkFirstFeedback();

        clock.Current += Ms(80);
        tracker.MarkActionDispatched();
        clock.Current += Ms(150);
        tracker.MarkVerifiedAction();

        clock.Current += Ms(50);
        tracker.MarkActionDispatched();
        clock.Current += Ms(110);
        tracker.MarkVerifiedAction();

        clock.Current += Ms(40);
        tracker.MarkCompleted();

        var snapshot = tracker.Snapshot();
        Assert.Equal(Ms(120), snapshot.RequestToFirstFeedback);
        Assert.Equal(Ms(350), snapshot.RequestToFirstVerifiedAction);
        Assert.Equal(Ms(230), snapshot.FirstFeedbackToFirstVerifiedAction);
        Assert.Equal(Ms(550), snapshot.RequestToCompletion);
        Assert.Equal(2, snapshot.DispatchedActionCount);
        Assert.Equal(2, snapshot.VerifiedActionCount);
        Assert.Equal(Ms(130), snapshot.AverageVerifiedActionLatency);
        Assert.Contains("verified=2/2", snapshot.Summary);
        Assert.Equal("feedback=120.0 ms, first_verified=350.0 ms, total=550.0 ms, verified=2/2", snapshot.Summary);
    }

    [Fact]
    public async Task TestManualDirectionsToDelegatedPlayAndWindowClose()
    {
        // A four by four sliding-tile board drawn into the same small gray frames the display sampler makes.
        int[][] board =
        {
            new[] { 2, 0, 0, 0 },
            new[] { 0, 2, 0, 0 },
            new[] { 0, 0, 0, 0 },
            new[] { 0, 0, 0, 0 }
        };
        int spawnStep = 0;

        byte[] RenderBoard()
        {
            var frame = BlankFrame(20);
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    if (board[r][c] > 0)
                        PaintRect(frame, 16 + c * 24, 8 + r * 16, 20, 12, (byte)Math.Min(240, 80 + board[r][c] * 12));
            return frame;
        }

        static int[] SlideLeft(IEnumerable<int> line)
        {
            var compact = line.Where(value => value != 0).ToList();
            var merged = new List<int>();
            for (int i = 0; i < compact.Count; i++)
            {
                if (i + 1 < compact.Count && compact[i] == compact[i + 1]) { merged.Add(compact[i] * 2); i++; }
                else merged.Add(compact[i]);
            }
            while (merged.Count < 4) merged.Add(0);
            return merged.ToArray();
        }

        bool ApplyDirection(ushort code)
        {
            string before = string.Join(",", board.SelectMany(row => row));
            switch (code)
            {
                case Left:
                    board = board.Select(row => SlideLeft(row)).ToArray();
                    break;
                case Right:
                    board = board.Select(row => SlideLeft(row.Reverse()).Reverse().ToArray()).ToArray();
                    break;
                case Up:
                    for (int c = 0; c < 4; c++)
                    {
                        var column = SlideLeft(Enumerable.Range(0, 4).Select(r => board[r][c]));
                        for (int r = 0; r < 4; r++) board[r][c] = column[r];
                    }
                    break;
                case Down:
                    for (int c = 0; c < 4; c++)
                    {
                        var column = SlideLeft(Enumerable.Range(0, 4).Reverse().Select(r => board[r][c])).Reverse().ToArray();
                        for (int r = 0; r < 4; r++) board[r][c] = column[r];
                    }
                    break;
                default:
                    return false;
            }
            if (string.Join(",", board.SelectMany(row => row)) == before) return false;
            // A new tile always lands in the first empty cell.
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    if (board[r][c] == 0)
                    {
                        board[r][c] = spawnStep % 3 == 0 ? 2 : 4;
                        spawnStep++;
                        return true;
                    }
            return true;
        }

        var driver = new MockDesktopDriver();
        driver.Frames = new() { RenderBoard() };
        driver.OnEvent = recorded =>
        {
            if (recorded is not RecordedEvent.KeyDown key) return;
            if (key.Code == W && key.Modifiers.HasFlag(KeyModifiers.Ctrl))
            {
                // Ctrl+W closes the game window.
                driver.VisibleWindowPIDs.Remove(4242);
                driver.FrontPID = 1000;
            }
            else if (key.Modifiers == KeyModifiers.None)
            {
                ApplyDirection(key.Code);
                driver.Frames = new() { RenderBoard() };
                driver.FrameIndex = 0;
            }
        };

        var desktop = driver.MakeDesktop(new());
        var policy = new ObservationPolicy(Ms(60), Ms(10), 12, 0.005, null, 0.02, false, null);
        var tracker = new ActionLatencyTracker();

        // Directions the person gives one at a time. Some are blocked by the board.
        int legalManualChanges = 0;
        var baseline = (await desktop.Screenshot()).Pixels;
        foreach (string move in new[] { "left", "down", "right", "up" })
        {
            var result = await desktop.ExecuteAndObserve(new DesktopInput.Key(move), 4242, baseline: baseline,
                policy: policy, tracker: tracker);
            if (!result.Observation.Changed) continue;
            legalManualChanges++;
            baseline = result.Observation.Pixels;
        }
        Assert.True(legalManualChanges >= 3);

        // Then Doom's Magic plays by itself.
        int autonomousChanges = 0;
        foreach (string move in new[] { "left", "down", "left", "right", "up" })
        {
            var result = await desktop.ExecuteAndObserve(new DesktopInput.Key(move), 4242, baseline: baseline,
                policy: policy, tracker: tracker);
            if (!result.Observation.Changed) continue;
            autonomousChanges++;
            baseline = result.Observation.Pixels;
        }
        Assert.True(autonomousChanges >= 3);
        Assert.Equal(9, tracker.DispatchedActionCount);
        Assert.Equal(legalManualChanges + autonomousChanges, tracker.VerifiedActionCount);

        // Close the window and see it go before anything else is sent.
        var closeResult = await desktop.ExecuteAndObserve(new DesktopInput.Key("w", KeyModifiers.Ctrl), 4242,
            baseline: Array.Empty<byte>(), policy: ObservationPolicy.WindowClose(101, Ms(200), Ms(10)), tracker: tracker);
        Assert.Equal(ObservationOutcome.WindowClosed, closeResult.Observation.Outcome);
        Assert.False(closeResult.Observation.TargetWindowPresent);

        Assert.True(await desktop.WaitForWindowDisappearance(4242, 101, Ms(100)));

        // The closed window takes no further input.
        var rejected = await Assert.ThrowsAsync<UserIssue>(() => desktop.Perform(new DesktopInput.Key("left"), 4242));
        Assert.Contains("active app or display changed", rejected.Message);
    }

    [Fact]
    public async Task TestTargetTrackingComparativeSpeedAndRateVsTotal()
    {
        // Clicking the lit cell clears it and lights the next one.
        var targets = new CGPoint[] { new(0.2, 0.2), new(0.7, 0.2), new(0.2, 0.7), new(0.7, 0.7), new(0.5, 0.5) };

        byte[] RenderTarget(CGPoint point)
        {
            var frame = BlankFrame(30);
            PaintRect(frame, (int)(point.X * 128) - 5, (int)(point.Y * 80) - 5, 10, 10, 230);
            return frame;
        }

        var driver = new MockDesktopDriver();
        int currentIndex = 0;
        driver.Frames = new() { RenderTarget(targets[currentIndex]) };
        driver.OnEvent = recorded =>
        {
            if (recorded is not RecordedEvent.Click { Button: PointerButton.Left, Clicks: 1, Modifiers: KeyModifiers.None } click) return;
            var expected = new CGPoint(targets[currentIndex].X * 1280, targets[currentIndex].Y * 800);
            if (Math.Sqrt(Math.Pow(click.Point.X - expected.X, 2) + Math.Pow(click.Point.Y - expected.Y, 2)) >= 20) return;
            currentIndex = (currentIndex + 1) % targets.Length;
            driver.Frames = new() { RenderTarget(targets[currentIndex]) };
            driver.FrameIndex = 0;
        };

        var clock = new ManualClock();
        var desktop = driver.MakeDesktop(clock);
        var baseline = (await desktop.Screenshot()).Pixels;
        int verifiedHits = 0;
        var latenciesMs = new List<double>();

        for (int round = 0; round < 5; round++)
        {
            var stepStart = clock.Current;
            var result = await desktop.ExecuteAndObserve(new DesktopInput.Click(targets[currentIndex]), 4242,
                baseline: baseline, policy: ObservationPolicy.Fast);
            if (!result.Observation.Changed) continue;
            verifiedHits++;
            baseline = result.Observation.Pixels;
            latenciesMs.Add((clock.Current - stepStart).TotalMilliseconds);
        }
        Assert.Equal(5, verifiedHits);

        // A full minute against an eight second excerpt: totals differ, rates compare.
        var gDefault = new TargetLaneMetrics("Default (60s)", 210, TimeSpan.FromSeconds(60), maxStallDuration: Ms(1370));
        var gFastest = new TargetLaneMetrics("Fastest (60s)", 322, TimeSpan.FromSeconds(60));
        var sDefault = new TargetLaneMetrics("Default (8s excerpt)", 30, TimeSpan.FromSeconds(8));
        var sFastest = new TargetLaneMetrics("Fastest (8s excerpt)", 47, TimeSpan.FromSeconds(8));

        Assert.Equal(30, sDefault.Hits);
        Assert.Equal(225.0, sDefault.HitsPerMinute, 1);
        Assert.Equal(47, sFastest.Hits);
        Assert.Equal(352.5, sFastest.HitsPerMinute, 1);
        Assert.True(gFastest.Hits > gDefault.Hits);
        Assert.Equal(Ms(1370), gDefault.MaxStallDuration);
        Assert.Equal(5, new TargetLaneMetrics("Local fixture", verifiedHits, TimeSpan.FromSeconds(1), latenciesMs).Hits);
        Assert.Equal("Default (60s): 210 hits (210.0/min, 286 ms avg)", gDefault.CardSummary);
    }

    [Fact]
    public async Task TestInterruptionTakeoverStalledDestinationAndQuit()
    {
        var driver = new MockDesktopDriver();
        var probe = new MockHumanInputProbe();
        var clock = new ManualClock();
        var monitor = new HumanTakeoverMonitor(probe, now: clock.Wall);
        var desktop = driver.MakeDesktop(clock);

        var baseFrame = BlankFrame(40);
        var moved = BlankFrame(40);
        PaintRect(moved, 40, 20, 40, 40, 180);
        driver.Frames = new() { baseFrame };
        driver.OnEvent = recorded =>
        {
            if (recorded is not RecordedEvent.KeyDown key) return;
            if (key.Code == Q && key.Modifiers.HasFlag(KeyModifiers.Ctrl))
            {
                // Ctrl+Q quits the game.
                driver.VisibleWindowPIDs.Remove(4242);
                driver.FrontPID = 100;
            }
            else if (key.Code == W)
            {
                // W moves forward once.
                driver.Frames = new() { moved };
                driver.FrameIndex = 0;
            }
        };

        // 1. The person says they are in control: nothing is sent.
        monitor.MarkHumanControl("I'm controlling it right now");
        var paused = await Assert.ThrowsAsync<UserIssue>(() => desktop.ExecuteAndObserve(
            new DesktopInput.KeyHold("w", Ms(30)), 4242, baseline: baseFrame, takeover: monitor));
        Assert.Contains("Paused because you took control", paused.Message);
        Assert.Empty(driver.Events);

        // 2. They hand control back: the input goes out and the movement is seen.
        monitor.ResumeAssistantControl();
        var resumeResult = await desktop.ExecuteAndObserve(new DesktopInput.KeyHold("w", Ms(25)), 4242,
            baseline: baseFrame, policy: ObservationPolicy.Fast, takeover: monitor);
        Assert.Equal(ObservationOutcome.Changed, resumeResult.Observation.Outcome);

        // 3. The position stops getting closer to the destination.
        var stall = new StallDetector(2);
        var destination = new CGPoint(500, 500);
        Assert.False(stall.RecordProgress(new(100, 100), destination));
        Assert.False(stall.RecordProgress(new(99.5, 100), destination));
        Assert.True(stall.RecordProgress(new(99.2, 100), destination));
        Assert.True(stall.IsStalled);

        // 4. Quit, and see the window go.
        var quitResult = await desktop.ExecuteAndObserve(new DesktopInput.Key("q", KeyModifiers.Ctrl), 4242,
            baseline: Array.Empty<byte>(), policy: ObservationPolicy.WindowClose(101, Ms(200), Ms(10)), takeover: monitor);
        Assert.Equal(ObservationOutcome.WindowClosed, quitResult.Observation.Outcome);
        Assert.False(quitResult.Observation.TargetWindowPresent);
    }

    [Fact]
    public async Task TestObservationYieldsWhenThePersonTakesOver()
    {
        var driver = new MockDesktopDriver();
        var probe = new MockHumanInputProbe { Pointer = new CGPoint(640, 400) };
        var clock = new ManualClock();
        var monitor = new HumanTakeoverMonitor(probe, now: clock.Wall);
        var desktop = driver.MakeDesktop(clock);
        var baseFrame = BlankFrame(40);
        driver.Frames = new() { baseFrame };

        // The person grabs the mouse while Doom's Magic waits for the click to show.
        clock.OnSleep = count => { if (count == 2) probe.Pointer = new CGPoint(900, 120); };
        var result = await desktop.ExecuteAndObserve(new DesktopInput.Click(new(0.5, 0.5)), 4242,
            baseline: baseFrame, retry: ExecutionRetryPolicy.Safe(3), takeover: monitor);
        Assert.Equal(ObservationOutcome.HumanTakeover, result.Observation.Outcome);
        Assert.Equal(HumanTakeoverKind.PointerMoved, result.Observation.Takeover?.Kind);
        Assert.False(result.Observation.Changed);
        Assert.Equal(1, result.Attempts);
        Assert.Single(driver.Events);

        // Another app comes forward: reported as a change of front app, and nothing more is sent.
        monitor.ResumeAssistantControl();
        driver.Events.Clear();
        clock.OnSleep = count => { driver.FrontPID = 31; };
        var switched = await desktop.ExecuteAndObserve(new DesktopInput.Move(new(0.5, 0.5)), 4242,
            baseline: baseFrame, retry: ExecutionRetryPolicy.Safe(3));
        Assert.Equal(ObservationOutcome.FrontAppChanged, switched.Observation.Outcome);
        Assert.Equal(1, switched.Attempts);
    }

    [Fact]
    public async Task TestStalledObservationIsBoundedAndCounted()
    {
        var driver = new MockDesktopDriver();
        var clock = new ManualClock();
        var desktop = driver.MakeDesktop(clock);
        var baseFrame = BlankFrame(40);
        var start = clock.Current;

        var observation = await desktop.ObserveChange(baseFrame, 4242);
        Assert.Equal(ObservationOutcome.Stalled, observation.Outcome);
        Assert.Equal(ObservationPolicy.Default.Timeout, observation.Elapsed);
        Assert.Equal(ObservationPolicy.Default.Timeout, clock.Current - start);
        Assert.Equal(16, observation.Samples);

        var detector = new StallDetector(2);
        Assert.False(detector.Record(observation));
        Assert.True(detector.Record(observation));
        detector.Reset();
        Assert.False(detector.IsStalled);
    }
}
