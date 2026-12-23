using System.Globalization;

namespace DoomsMagic;

// The platform-neutral half of Desktop: what to send, when to stop, and what counts as a result.
// Every system call goes through a DesktopDriver, so this runs in tests with scripted observations.
sealed partial class Desktop
{
    public uint Id { get; private set; }
    public CGRect Bounds { get; private set; }
    public CGRect Frame { get; private set; }

    /// Makes the driver for a Desktop created without one. The Windows app provides it.
    public static Func<DesktopDriver> LiveDriver = () => throw new UserIssue("Desktop input needs the Windows app.");

    DesktopDriver? driver;
    DesktopDriver Driver => driver ??= LiveDriver();
    Func<TimeSpan> now = () => Stopwatch.GetElapsedTime(0);
    Func<TimeSpan, CancellationToken, Task> sleep = Task.Delay;

    public Desktop() { }

    public Desktop(uint id, CGRect bounds, CGRect? frame = null, DesktopDriver? driver = null,
        Func<TimeSpan>? now = null, Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        Id = id;
        Bounds = bounds;
        Frame = frame ?? bounds;
        this.driver = driver;
        if (now != null) this.now = now;
        if (sleep != null) this.sleep = sleep;
    }

    static UserIssue InputFailed => new("Windows could not create the input event.");

    public CGPoint GlobalPoint(CGPoint normalized)
    {
        double localX = Math.Min(Math.Max(0, Bounds.Width - 1), normalized.X * Bounds.Width);
        double localY = Math.Min(Math.Max(0, Bounds.Height - 1), normalized.Y * Bounds.Height);
        return new(Bounds.MinX + localX, Bounds.MinY + localY);
    }

    public static PixelDiff PixelDiff(byte[] before, byte[] after, int width = 128, int height = 80,
        int threshold = 12, CGRect? region = null) =>
        DoomsMagic.PixelDiff.Compute(before, after, width, height, threshold, region);

    public async Task<(byte[] Jpeg, byte[] Pixels)> Screenshot(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Driver.IsScreenCaptureAuthorized())
            throw new UserIssue("Windows blocked screen capture. Unlock the desktop, then reopen Doom's Magic.");
        return await Driver.CaptureScreen(Id, Bounds, token);
    }

    public void Perform(Step step, int pid, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        step.Validated();
        if (step.Control != null) throw new UserIssue("Choose a control from the current window.");
        ValidateTarget(pid, null);

        var local = step.Position(Bounds.Size);
        var point = new CGPoint(Bounds.MinX + local.X, Bounds.MinY + local.Y);
        switch (step.Action)
        {
            case "click":
                Driver.VerifyHit(point, pid);
                Driver.PostMouseClick(point, PointerButton.Left, 1, KeyModifiers.None);
                break;
            case "scroll":
                Driver.VerifyHit(point, pid);
                Driver.PostScroll(point, step.Pixels ?? throw InputFailed, 0);
                break;
            case "key":
                SendKey(DesktopKeyCode.Code(step.Text ?? "") ?? throw InputFailed);
                break;
            case "type":
                Insert(step.Text ?? throw InputFailed, pid, null, token);
                break;
        }
    }

    /// Sends one input. The place a click, drag or scroll put the pointer stops counting once it has gone out, however
    /// that ends.
    public async Task Perform(DesktopInput input, int pid, HumanTakeoverMonitor? takeover = null,
        CancellationToken token = default)
    {
        try { await Send(input, pid, takeover, token); }
        finally { if (input.UsesPointer) takeover?.EndPointerAction(); }
    }

    async Task Send(DesktopInput input, int pid, HumanTakeoverMonitor? takeover, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var validated = input.Validated();
        ValidateTarget(pid, takeover);

        switch (validated)
        {
            case DesktopInput.Move move:
            {
                var end = GlobalPoint(move.To);
                if (move.Steps <= 1)
                {
                    takeover?.RecordSyntheticPointer(end);
                    Driver.PostMouseMove(end);
                    return;
                }
                var start = Driver.CurrentPointerLocation() ?? GlobalPoint(new(0.5, 0.5));
                for (int index = 1; index <= move.Steps; index++)
                {
                    token.ThrowIfCancellationRequested();
                    ValidateTarget(pid, takeover);
                    double t = (double)index / move.Steps;
                    var next = new CGPoint(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t);
                    takeover?.RecordSyntheticPointer(next);
                    Driver.PostMouseMove(next);
                    if (index < move.Steps) await sleep(TimeSpan.FromMilliseconds(4), token);
                }
                break;
            }

            case DesktopInput.Click click:
            {
                var point = GlobalPoint(click.At);
                Driver.VerifyHit(point, pid);
                takeover?.RecordSyntheticPointer(point);
                Driver.PostMouseClick(point, click.Button, click.Clicks, click.Modifiers);
                break;
            }

            case DesktopInput.Scroll scroll:
            {
                // The wheel goes to whatever is under the pointer, so the point must still belong to the target.
                var point = GlobalPoint(scroll.At);
                int baseY = scroll.DeltaY / scroll.Steps, remY = scroll.DeltaY % scroll.Steps;
                int baseX = scroll.DeltaX / scroll.Steps, remX = scroll.DeltaX % scroll.Steps;
                for (int index = 0; index < scroll.Steps; index++)
                {
                    token.ThrowIfCancellationRequested();
                    ValidateTarget(pid, takeover);
                    int stepY = baseY + (index < Math.Abs(remY) ? Math.Sign(remY) : 0);
                    int stepX = baseX + (index < Math.Abs(remX) ? Math.Sign(remX) : 0);
                    if (stepY == 0 && stepX == 0) continue;
                    Driver.VerifyHit(point, pid);
                    takeover?.RecordSyntheticPointer(point);
                    Driver.PostScroll(point, stepY, stepX);
                    if (index + 1 < scroll.Steps) await sleep(TimeSpan.FromMilliseconds(6), token);
                }
                break;
            }

            case DesktopInput.Drag drag:
            {
                var points = drag.Path.Select(GlobalPoint).ToList();
                if (points.Count == 0) return;
                var start = points[0];
                Driver.VerifyHit(start, pid);
                takeover?.RecordSyntheticPointer(start);
                Driver.PostMouseDown(start, drag.Button, KeyModifiers.None);
                var lastPoint = start;
                bool released = false;
                try
                {
                    foreach (var waypoint in points.Skip(1))
                    {
                        if (drag.StepInterval > TimeSpan.Zero) await sleep(drag.StepInterval, token);
                        token.ThrowIfCancellationRequested();
                        ValidateTarget(pid, takeover);
                        takeover?.RecordSyntheticPointer(waypoint);
                        Driver.PostMouseDrag(waypoint, drag.Button);
                        lastPoint = waypoint;
                    }
                    takeover?.RecordSyntheticPointer(lastPoint);
                    Driver.PostMouseUp(lastPoint, drag.Button, KeyModifiers.None);
                    released = true;
                }
                finally
                {
                    // Never leave a button held, whatever stopped the drag.
                    if (!released)
                    {
                        takeover?.RecordSyntheticPointer(lastPoint);
                        try { Driver.PostMouseUp(lastPoint, drag.Button, KeyModifiers.None); }
                        catch (UserIssue) { }
                    }
                }
                break;
            }

            case DesktopInput.Key key:
            {
                ushort code = DesktopKeyCode.Code(key.Name) ?? throw InputFailed;
                for (int count = 0; count < key.RepeatCount; count++)
                {
                    token.ThrowIfCancellationRequested();
                    ValidateTarget(pid, takeover);
                    takeover?.RecordSyntheticInput();
                    SendKey(code, key.Modifiers);
                    if (count + 1 < key.RepeatCount) await sleep(TimeSpan.FromMilliseconds(16), token);
                }
                break;
            }

            case DesktopInput.KeyHold hold:
            {
                ushort code = DesktopKeyCode.Code(hold.Name) ?? throw InputFailed;
                takeover?.RecordSyntheticInput();
                Driver.PostKeyDown(code, hold.Modifiers, Array.Empty<char>());
                bool released = false;
                try
                {
                    var deadline = now() + hold.Duration;
                    while (now() < deadline)
                    {
                        var remaining = deadline - now();
                        var slice = remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25);
                        if (slice > TimeSpan.Zero) await sleep(slice, token);
                        token.ThrowIfCancellationRequested();
                        ValidateTarget(pid, takeover);
                    }
                    takeover?.RecordSyntheticInput();
                    Driver.PostKeyUp(code, hold.Modifiers, Array.Empty<char>());
                    released = true;
                }
                finally
                {
                    if (!released)
                    {
                        takeover?.RecordSyntheticInput();
                        try { Driver.PostKeyUp(code, hold.Modifiers, Array.Empty<char>()); }
                        catch (UserIssue) { }
                    }
                }
                break;
            }

            case DesktopInput.Type type:
                Insert(type.Text, pid, takeover, token);
                break;
        }
    }

    /// Watches the display until it changes, the target goes away, the person takes over or the time runs out.
    public async Task<DesktopObservation> ObserveChange(byte[] baseline, int pid, ObservationPolicy? policy = null,
        HumanTakeoverMonitor? takeover = null, CancellationToken token = default)
    {
        policy ??= ObservationPolicy.Default;
        var start = now();
        var deadline = start + policy.Timeout;
        int samples = 0;
        byte[] latestPixels = baseline;
        byte[]? latestJpeg = null;
        var latestDiff = DoomsMagic.PixelDiff.Empty;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            int currentFront = Driver.FrontmostPID() ?? -1;
            bool windowPresent = Driver.HasVisibleWindow(pid, policy.TargetWindowID, Bounds);
            DesktopObservation Report(ObservationOutcome outcome, bool changed, HumanTakeoverEvent? taken = null) =>
                new(outcome, changed, latestDiff, currentFront, windowPresent, now() - start, samples, latestPixels, latestJpeg, taken);

            if (takeover?.CheckTakeover(policy.ExpectWindowDisappearance ? null : pid, currentFront) is { } taken)
                return Report(ObservationOutcome.HumanTakeover, false, taken);
            if (policy.ExpectWindowDisappearance && !windowPresent)
                return Report(ObservationOutcome.WindowClosed, true);
            if (!policy.ExpectWindowDisappearance && currentFront != pid)
                return Report(ObservationOutcome.FrontAppChanged, true);

            if (!policy.ExpectWindowDisappearance && baseline.Length > 0)
            {
                var frame = await Screenshot(token);
                samples++;
                latestPixels = frame.Pixels;
                latestJpeg = frame.Jpeg;
                latestDiff = DoomsMagic.PixelDiff.Compute(baseline, frame.Pixels, threshold: policy.PixelThreshold,
                    region: policy.FocusRegion);
                bool wholeChanged = latestDiff.Ratio >= policy.MinChangedFraction;
                bool regionChanged = (latestDiff.RegionRatio ?? 0) >= policy.MinRegionChangedFraction;
                if (wholeChanged || regionChanged) return Report(ObservationOutcome.Changed, true);
            }
            else samples++;

            var current = now();
            if (current >= deadline) return Report(ObservationOutcome.Stalled, false);
            var remaining = deadline - current;
            var wait = remaining < policy.PollInterval ? remaining : policy.PollInterval;
            if (wait > TimeSpan.Zero) await sleep(wait, token);
        }
    }

    public async Task<bool> WaitForWindowDisappearance(int pid, nint? windowID = null, TimeSpan? timeout = null,
        TimeSpan? pollInterval = null, CancellationToken token = default)
    {
        var policy = ObservationPolicy.WindowClose(windowID, timeout, pollInterval);
        var observation = await ObserveChange(Array.Empty<byte>(), pid, policy, null, token);
        return observation.Outcome == ObservationOutcome.WindowClosed;
    }

    public Task<ActionExecutionResult> ExecuteAndObserve(Step step, int pid, byte[]? baseline = null,
        ObservationPolicy? policy = null, ExecutionRetryPolicy? retry = null, HumanTakeoverMonitor? takeover = null,
        ActionLatencyTracker? tracker = null, CancellationToken token = default) =>
        ExecuteAndObserve(DesktopInput.FromAction(step), pid, baseline, policy, retry, takeover, tracker, token);

    /// Sends one input and waits a bounded time for its effect. An input that changes anything is
    /// sent once, however the observation ends, unless the retry policy says otherwise.
    public async Task<ActionExecutionResult> ExecuteAndObserve(DesktopInput input, int pid, byte[]? baseline = null,
        ObservationPolicy? policy = null, ExecutionRetryPolicy? retry = null, HumanTakeoverMonitor? takeover = null,
        ActionLatencyTracker? tracker = null, CancellationToken token = default)
    {
        retry ??= ExecutionRetryPolicy.None;
        var validated = input.Validated();
        // The pointer keeps its place while what the input did is watched, and is the person's again afterwards.
        try { return await SendAndObserve(validated, pid, baseline, policy, retry, takeover, tracker, token); }
        finally { if (validated.UsesPointer) takeover?.EndPointerAction(); }
    }

    async Task<ActionExecutionResult> SendAndObserve(DesktopInput validated, int pid, byte[]? baseline, ObservationPolicy? policy,
        ExecutionRetryPolicy retry, HumanTakeoverMonitor? takeover, ActionLatencyTracker? tracker, CancellationToken token)
    {
        tracker?.MarkFirstFeedback();
        var effectivePolicy = (policy ?? ObservationPolicy.Default).Focused(validated.FocusPoint);
        int allowedAttempts = validated.IsConsequential && !retry.AllowRetryForConsequential
            ? 1 : Math.Max(1, retry.MaxAttempts);

        byte[] currentBaseline = baseline ??
            (effectivePolicy.ExpectWindowDisappearance ? Array.Empty<byte>() : (await Screenshot(token)).Pixels);

        int attempts = 0;
        DesktopObservation? lastObservation = null;
        while (attempts < allowedAttempts)
        {
            token.ThrowIfCancellationRequested();
            attempts++;
            tracker?.MarkActionDispatched();
            await Send(validated, pid, takeover, token);
            var observation = await ObserveChange(currentBaseline, pid, effectivePolicy, takeover, token);
            lastObservation = observation;
            if (observation.Changed)
            {
                tracker?.MarkVerifiedAction();
                tracker?.MarkCompleted();
                return new(validated, observation, tracker?.Snapshot(), attempts);
            }
            if (observation.Outcome is ObservationOutcome.HumanTakeover or ObservationOutcome.FrontAppChanged) break;
            if (attempts < allowedAttempts)
            {
                currentBaseline = observation.Pixels;
                if (retry.RetryDelay > TimeSpan.Zero) await sleep(retry.RetryDelay, token);
            }
        }

        tracker?.MarkCompleted();
        var finalObservation = lastObservation ?? new DesktopObservation(ObservationOutcome.Stalled, false,
            DoomsMagic.PixelDiff.Empty, Driver.FrontmostPID() ?? -1,
            Driver.HasVisibleWindow(pid, effectivePolicy.TargetWindowID, Bounds), TimeSpan.Zero, 0, currentBaseline, null, null);
        return new(validated, finalObservation, tracker?.Snapshot(), attempts);
    }

    // The last look before any input: the person has not taken over, the display is the one that
    // was observed, the target is still in front and Windows will accept the input.
    void ValidateTarget(int pid, HumanTakeoverMonitor? takeover)
    {
        int? currentFront = Driver.FrontmostPID();
        takeover?.EnsureAssistantControl(pid, currentFront);
        if (Driver.DisplayBounds(Id) != Bounds || currentFront != pid || pid == Environment.ProcessId)
            throw new UserIssue("The active app or display changed. Send a new request.");
        if (!Driver.IsAccessibilityTrusted())
            throw new UserIssue("Windows blocked desktop input. Unlock the desktop, or run Doom's Magic with the same rights as the app, before approving an action.");
    }

    void Insert(string text, int pid, HumanTakeoverMonitor? takeover, CancellationToken token)
    {
        takeover?.RecordSyntheticInput();
        if (Driver.InsertAXText(text, pid)) return;
        var characters = StringInfo.GetTextElementEnumerator(text);
        while (characters.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            int? currentFront = Driver.FrontmostPID();
            takeover?.EnsureAssistantControl(pid, currentFront);
            if (currentFront != pid) throw new UserIssue("Stopped typing because the active app changed.");
            takeover?.RecordSyntheticInput();
            SendKey(0, KeyModifiers.None, characters.GetTextElement().ToCharArray());
        }
    }

    void SendKey(ushort code, KeyModifiers modifiers = KeyModifiers.None, char[]? units = null)
    {
        units ??= Array.Empty<char>();
        Driver.PostKeyDown(code, modifiers, units);
        Driver.PostKeyUp(code, modifiers, units);
    }
}
