namespace DoomsMagic;

public class HumanTakeoverMonitorTests
{
    sealed class MockHumanInputProbe : HumanInputProbe
    {
        public CGPoint? Pointer = new CGPoint(100, 100);
        public double? IdleSeconds = 10.0;
        public CGPoint? CurrentPointerLocation() => Pointer;
        public double? SecondsSinceLastHardwareInput() => IdleSeconds;
    }

    [Fact]
    public void TestHumanTakeoverAndHandoff()
    {
        var probe = new MockHumanInputProbe();
        var clock = DateTimeOffset.UnixEpoch;
        var monitor = new HumanTakeoverMonitor(
            probe,
            pointerTolerance: 16,
            syntheticGraceWindow: TimeSpan.FromMilliseconds(45),
            yieldCooldown: TimeSpan.FromMilliseconds(500),
            now: () => clock);

        // Synthetic pointer movement does not trigger takeover
        monitor.RecordSyntheticPointer(new CGPoint(200, 200));
        probe.Pointer = new CGPoint(205, 204);
        probe.IdleSeconds = 0.01; // inside synthetic grace window
        Assert.Null(monitor.CheckTakeover(expectedFrontPID: 4242, currentFrontPID: 4242));

        // Human moves pointer far away
        clock += TimeSpan.FromMilliseconds(100);
        probe.IdleSeconds = 5.0;
        probe.Pointer = new CGPoint(450, 200);
        var moveEvent = monitor.CheckTakeover(expectedFrontPID: 4242, currentFrontPID: 4242);
        Assert.Equal(HumanTakeoverKind.PointerMoved, moveEvent?.Kind);
        Assert.True(monitor.IsHumanInControl);
        Assert.Throws<UserIssue>(() => monitor.EnsureAssistantControl(expectedFrontPID: 4242, currentFrontPID: 4242));

        // After cooldown expires and pointer is re-synced, hardware input triggers takeover
        clock += TimeSpan.FromMilliseconds(600);
        monitor.ResumeAssistantControl();
        clock += TimeSpan.FromMilliseconds(100);
        probe.IdleSeconds = 0.02;
        var hwEvent = monitor.CheckTakeover(expectedFrontPID: 4242, currentFrontPID: 4242);
        Assert.Equal(HumanTakeoverKind.HardwareInput, hwEvent?.Kind);

        // Explicit handoff ("I'm controlling it right now" -> "go ahead and take control")
        monitor.MarkHumanControl("I'm controlling it right now");
        Assert.True(monitor.IsHumanInControl);
        Assert.True(monitor.ExplicitHumanControl);
        clock += TimeSpan.FromSeconds(10); // explicit control does not auto-expire
        Assert.True(monitor.IsHumanInControl);
        var issue = Assert.Throws<UserIssue>(() => monitor.EnsureAssistantControl());
        Assert.Contains("Paused because you took control (I'm controlling it right now)", issue.Message);
        monitor.ResumeAssistantControl();
        Assert.False(monitor.IsHumanInControl);
        Assert.False(monitor.ExplicitHumanControl);
    }

    [Fact]
    public void TestFrontAppSwitchYieldsUntilTheCooldownEnds()
    {
        var probe = new MockHumanInputProbe();
        var clock = DateTimeOffset.UnixEpoch;
        var monitor = new HumanTakeoverMonitor(probe, now: () => clock);

        var switched = monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 11);
        Assert.Equal(HumanTakeoverKind.FrontAppSwitched, switched?.Kind);
        Assert.Equal("Active application changed from 10 to 11.", switched?.Detail);
        Assert.Equal(switched, monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 10));

        clock += TimeSpan.FromMilliseconds(801);
        Assert.False(monitor.IsHumanInControl);
        Assert.Null(monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 10));

        // Doom's Magic's own input inside the grace window is not the person.
        monitor.RecordSyntheticInput();
        probe.IdleSeconds = 0.0;
        Assert.Null(monitor.CheckTakeover());
        clock += TimeSpan.FromMilliseconds(46);
        Assert.Equal(HumanTakeoverKind.HardwareInput, monitor.CheckTakeover()?.Kind);
    }
}
