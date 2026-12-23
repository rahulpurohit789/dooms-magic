namespace DoomsMagic;

public class MotionTests
{
    [Fact]
    public void SpringsRiseOnceAndSettleNearTheirDuration()
    {
        foreach (var spring in new[] { Motion.Panel, Motion.Smooth })
        {
            Assert.Equal(0, spring.Value(0));
            double settle = spring.SettlingDuration();
            Assert.InRange(settle, spring.Duration, spring.Duration * 2);
            Assert.InRange(spring.Value(settle), 0.994, 1.006);
            Assert.Equal(0, spring.Ease(0));
            Assert.Equal(1, spring.Ease(1));
            double previous = 0;
            for (int i = 1; i <= 100; i++)
            {
                double value = spring.Ease(i / 100.0);
                Assert.InRange(value, previous - 0.002, 1.002);
                previous = value;
            }
        }
        // A smooth spring never overshoots. The panel spring overshoots by well under one percent.
        Assert.True(Enumerable.Range(0, 200).All(i => Motion.Smooth.Value(i * 0.005) <= 1));
        Assert.InRange(Enumerable.Range(0, 200).Max(i => Motion.Panel.Value(i * 0.005)), 1, 1.01);
    }

    [Fact]
    public void CurvesStartAtRestEndExactlyAndNeverGoBack()
    {
        foreach (var curve in new Func<double, double>[] { Motion.EaseOutValue, Motion.CubicOut, Motion.Panel.Ease, Motion.Smooth.Ease })
        {
            Assert.Equal(0, curve(0));
            Assert.Equal(1, curve(1));
            Assert.Equal(40, Motion.Tween(10, 40, 1.5, curve));
            Assert.Equal(10, Motion.Tween(10, 40, -1, curve));
            Assert.InRange(Motion.Tween(10, 40, 0.5, curve), 25, 40.3);
        }
        // An ease-out covers most of the distance in the first half.
        Assert.InRange(Motion.EaseOutValue(0.5), 0.65, 0.9);
        Assert.Equal(0.875, Motion.CubicOut(0.5));
        double previous = 0;
        for (int i = 1; i <= 50; i++)
        {
            double value = Motion.EaseOutValue(i / 50.0);
            Assert.True(value >= previous);
            previous = value;
        }
    }

    [Fact]
    public void RestingCursorCirclesOnlyWhileRunning()
    {
        Assert.Equal(CGPoint.Zero, Motion.RestingCursorOffset(3, 1, running: false, reduceMotion: false));
        Assert.Equal(CGPoint.Zero, Motion.RestingCursorOffset(3, 1, running: true, reduceMotion: true));
        var a = Motion.RestingCursorOffset(3, 0.2, running: true, reduceMotion: false);
        var b = Motion.RestingCursorOffset(3, 1.9, running: true, reduceMotion: false);
        Assert.Equal(Motion.RestingCursorRadius, Math.Sqrt(a.X * a.X + a.Y * a.Y), 9);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void PointerOutlineScalesIntoItsRectangle()
    {
        Assert.StartsWith("M0.05,0.21", Pointer.Data);
        string scaled = Pointer.Path(new CGRect(10, 20, 21, 21));
        Assert.StartsWith("M11.05,24.41 Q10,20 14.62,21.05", scaled);
        Assert.EndsWith("Z", scaled);
    }

    [Fact]
    public void MarkStatesMoveDistinctly()
    {
        Assert.Equal(7, MarkState.All.Select(s => s.AngularVelocity).Distinct().Count());
        Assert.Equal(0, MarkState.Error.AngularVelocity);
        // An error holds perfectly still whatever the clock says.
        var still = MarkStroke.Lines(62, 0, 0, 0, MarkState.Error);
        Assert.Equal(still, MarkStroke.Lines(62, 4.2, 0, 0, MarkState.Error));
        Assert.NotEqual(MarkStroke.Lines(62, 1, 0, 0, MarkState.Idle), MarkStroke.Lines(62, 1, 0, 0, MarkState.Review));
        Assert.NotEqual(MarkStroke.Lines(62, 1, 0, 0, MarkState.Idle), MarkStroke.Lines(62, 1, 0.5, 0, MarkState.Idle));
    }

    [Fact]
    public void FlightWindowsHugTheirContent()
    {
        var plain = FlightWindows.PointerFrame(new CGPoint(300, 200));
        Assert.Equal(new CGRect(256, 156, 88, 88), plain);
        var labelled = FlightWindows.PointerFrame(new CGPoint(300, 200), labelWidth: 120);
        Assert.Equal(plain.Origin, labelled.Origin);
        Assert.Equal(44 + 34 + 60 + 8, labelled.Width);
        Assert.True(FlightWindows.PointerFrame(new CGPoint(0, 0), 5000).Width <= 44 + 34 + 110 + 8);

        Assert.Equal(new CGRect(96, 46, 208, 108), FlightWindows.HighlightFrame(new CGRect(100, 50, 200, 100)));

        // The callout window holds the whole note and every arrow point at each corner.
        var bounds = new CGSize(1280, 800);
        foreach (var corner in new[] { new CGPoint(10, 10), new CGPoint(1270, 10), new CGPoint(10, 790), new CGPoint(1270, 790), new CGPoint(640, 400) })
        {
            var layout = FlightGeometry.CalloutLayout(corner, bounds);
            var frame = FlightWindows.CalloutFrame(layout, corner, bounds, FlightGeometry.NoteSize);
            Assert.True(frame.Contains(layout.ArrowStart) && frame.Contains(layout.ArrowTip) && frame.Contains(layout.ArrowControl));
            Assert.True(frame.Contains(new CGRect(layout.NoteCenter.X - 134, layout.NoteCenter.Y - 42, 268, 84)));
            Assert.True(frame.Width < 520 && frame.Height < 330, "A callout never needs a window the size of the display");
        }
    }

    [Fact]
    public void FlightWindowsMapToPixelsOnScaledAndNegativeDisplays()
    {
        var frame = FlightWindows.PointerFrame(new CGPoint(100, 100));
        // 100 percent scale on the primary display.
        Assert.Equal(new CGRect(56, 56, 88, 88), FlightWindows.ToPixels(frame, new CGRect(0, 0, 1920, 1080), 1));
        // 150 percent scale.
        Assert.Equal(new CGRect(84, 84, 132, 132), FlightWindows.ToPixels(frame, new CGRect(0, 0, 2880, 1620), 1.5));
        // A display to the left of and above the primary one, at 200 percent.
        var px = FlightWindows.ToPixels(frame, new CGRect(-3840, -2160, 3840, 2160), 2);
        Assert.Equal(new CGRect(-3728, -2048, 176, 176), px);
        // The pointer tip lands on the same pixel the step named.
        Assert.Equal(-3840 + 100 * 2, px.X + FlightWindows.PointerReach * 2);
    }

    [Fact]
    public void ArrowTrimDrawsTheCurveBeforeTheSecondArm()
    {
        var layout = FlightGeometry.CalloutLayout(new CGPoint(400, 300), new CGSize(1280, 800));
        double length = FlightWindows.ArrowLength(layout);
        Assert.True(length > FlightWindows.ArrowArm + 60);
        Assert.Equal((0, 0), FlightWindows.ArrowTrim(length, 0));
        var half = FlightWindows.ArrowTrim(length, 0.5);
        Assert.InRange(half.Main, 0.4, 0.7);
        Assert.Equal(0, half.Arm);
        Assert.Equal((1, 1), FlightWindows.ArrowTrim(length, 1));
    }

    [Fact]
    public void PanelDockSurvivesSavingAndWindowsCoordinatesFlip()
    {
        foreach (var dock in new PanelDock[] { new PanelDock.TopCenter(), new PanelDock.TopLeft(), new PanelDock.TopRight(), new PanelDock.Custom(0.25, 0.75) })
            Assert.Equal(dock, PanelDock.Decode(dock.Encode()));
        Assert.Equal(new PanelDock.TopCenter(), PanelDock.Decode("not json"));
        Assert.Equal(new PanelDock.TopCenter(), PanelDock.Decode(null));

        // A work area on a display above and to the left of the primary one.
        var work = new CGRect(-1920, -1080, 1920, 1040);
        var anchor = PanelPlacement.Anchor(new PanelDock.TopCenter(), PanelPlacement.Upward(work));
        Assert.Equal(new CGPoint(-960, -1078), PanelPlacement.Downward(anchor));
        var dragged = PanelPlacement.Dragged(anchor, new CGSize(0, 300), PanelPlacement.Upward(work));
        Assert.Equal(new CGPoint(-960, -778), PanelPlacement.Downward(dragged.Anchor));
    }

    [Fact]
    public async Task WorkerPointerExpiresOnlyItsLatestFlight()
    {
        var sleeps = new List<TaskCompletionSource>();
        Task Sleep(double seconds, CancellationToken token)
        {
            var source = new TaskCompletionSource();
            token.Register(() => source.TrySetCanceled(token));
            sleeps.Add(source);
            return source.Task;
        }
        var pointer = new WorkerPointer(phase: 1, sleep: Sleep);
        int changes = 0;
        pointer.Changed += () => changes++;
        var size = new CGSize(1000, 500);

        pointer.Fly(new Step("highlight", X: 0.1, Y: 0.2, Width: 0.3, Height: 0.4), size, duration: 2);
        Assert.Equal(pointer.CursorHome, pointer.Flight!.Origin);
        Assert.Equal(new CGRect(100, 100, 300, 200), pointer.Flight.Highlight);
        pointer.Fly(new Step("point", X: 1, Y: 1), size, duration: 2);
        Assert.Equal(new CGPoint(999, 499), pointer.Flight.Target);
        Assert.Null(pointer.Flight.Callout);

        // The first expiry was replaced, so finishing it changes nothing.
        sleeps[0].TrySetResult();
        await Task.Yield();
        Assert.NotNull(pointer.Flight);
        sleeps[1].TrySetResult();
        await Task.Delay(20);
        Assert.Null(pointer.Flight);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void FrameProbeSummarizesIntervalsAndStalls()
    {
        var probe = new FrameProbe("fold");
        Assert.Equal(0, probe.Summary.Frames);
        double t = 5;
        probe.Frame(t);
        probe.Frame(t);
        for (int i = 0; i < 19; i++) probe.Frame(t += 1.0 / 60);
        probe.Frame(t += 0.1);
        // The pause between two repetitions is not an interval.
        probe.Gap();
        probe.Frame(t += 3);
        probe.Stall(0.004);
        probe.Stall(0.031);
        probe.Stall(0.002);
        var summary = probe.Summary;
        Assert.Equal(20, summary.Frames);
        Assert.Equal(1.0 / 60, summary.Median, 6);
        Assert.Equal(1.0 / 60, summary.P95, 6);
        Assert.Equal(0.1, summary.Worst, 6);
        Assert.Equal(0.031, summary.LongestStall);
        Assert.Equal(1, summary.Dropped);
        Assert.Equal("fold: 20 frames, median 16.7 ms, p95 16.7 ms, worst 100.0 ms, longest stall 31.0 ms, over 22 ms 1", summary.Line);
    }
}
