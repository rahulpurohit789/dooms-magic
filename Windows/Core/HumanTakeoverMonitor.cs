namespace DoomsMagic;

enum HumanTakeoverKind
{
    ExplicitUserTakeover,
    PointerMoved,
    HardwareInput,
    FrontAppSwitched
}

readonly record struct HumanTakeoverEvent(HumanTakeoverKind Kind, DateTimeOffset DetectedAt, string Detail);

/// Reads the person's real pointer and hardware input. The Windows probe tells
/// physical input from Doom's Magic's own injected events.
interface HumanInputProbe
{
    CGPoint? CurrentPointerLocation();
    double? SecondsSinceLastHardwareInput();
}

/// The person's mouse and keyboard always win. Explicit control never expires on its own.
sealed class HumanTakeoverMonitor
{
    /// The probe a monitor uses when none is given. The Windows half installs the live one.
    public static Func<HumanInputProbe>? LiveProbe { get; set; }

    readonly HumanInputProbe probe;
    readonly Func<DateTimeOffset> now;
    public double PointerTolerance { get; }
    public TimeSpan SyntheticGraceWindow { get; }
    public TimeSpan YieldCooldown { get; }

    /// How long after Doom's Magic changed the window in front itself a change with no hand on the mouse or keyboard is still its own.
    public TimeSpan OwnActivationWindow { get; }
    /// Doom's Magic's own process: its bar or review in front is never the person taking control.
    public int OwnProcess { get; }

    public bool ExplicitHumanControl { get; private set; }
    public HumanTakeoverEvent? LastTakeover { get; private set; }
    CGPoint? expectedPointer;
    DateTimeOffset? lastSyntheticInputAt;
    DateTimeOffset? yieldUntil;
    DateTimeOffset? ownActivationAt;

    public HumanTakeoverMonitor(
        HumanInputProbe? probe = null,
        double pointerTolerance = 16,
        TimeSpan? syntheticGraceWindow = null,
        TimeSpan? yieldCooldown = null,
        Func<DateTimeOffset>? now = null,
        TimeSpan? ownActivationWindow = null,
        int? ownProcess = null)
    {
        this.probe = probe ?? LiveProbe?.Invoke() ?? new SilentProbe();
        PointerTolerance = pointerTolerance;
        SyntheticGraceWindow = syntheticGraceWindow ?? TimeSpan.FromMilliseconds(45);
        YieldCooldown = yieldCooldown ?? TimeSpan.FromMilliseconds(800);
        OwnActivationWindow = ownActivationWindow ?? TimeSpan.FromSeconds(2);
        OwnProcess = ownProcess ?? Environment.ProcessId;
        this.now = now ?? SteadyClock.Now;
    }

    public bool IsHumanInControl
    {
        get
        {
            if (ExplicitHumanControl) return true;
            if (yieldUntil is { } until && now() < until) return true;
            return false;
        }
    }

    public void MarkHumanControl(string reason = "User took control")
    {
        ExplicitHumanControl = true;
        LastTakeover = new HumanTakeoverEvent(HumanTakeoverKind.ExplicitUserTakeover, now(), reason);
    }

    public void ResumeAssistantControl()
    {
        ExplicitHumanControl = false;
        yieldUntil = null;
        LastTakeover = null;
        // No click, drag or scroll runs now, so there is no place the pointer has to stay.
        expectedPointer = null;
    }

    /// A click, drag, move or wheel scroll at a point ended, however it ended. The pointer is the person's again, and only
    /// the next such input gives it a place to stay. Keys never do.
    public void EndPointerAction() => expectedPointer = null;

    /// A new request starts. A pause that a moved pointer or a key caused between actions does not carry into it. One the
    /// person asked for, and one while a click, drag or scroll is still running, stay.
    public void BeginRequest()
    {
        if (ExplicitHumanControl || expectedPointer != null) return;
        yieldUntil = null;
        LastTakeover = null;
    }

    public void RecordSyntheticPointer(CGPoint at)
    {
        expectedPointer = at;
        lastSyntheticInputAt = now();
    }

    public void RecordSyntheticInput() => lastSyntheticInputAt = now();

    /// Doom's Magic is about to change the window in front itself: showing or hiding its bar, a review taking the
    /// keyboard, or the window a request is for getting it back.
    public void RecordOwnActivation() => ownActivationAt = now();

    // Doom's Magic's own window in front, or a change of window Doom's Magic made itself a moment ago with no hand on the
    // mouse or keyboard since, is not the person switching apps. Whoever checks the front app still refuses to send input.
    bool OwnChange(int front, DateTimeOffset at)
    {
        if (front == OwnProcess) return true;
        if (ownActivationAt is not { } own || at - own > OwnActivationWindow) return false;
        return probe.SecondsSinceLastHardwareInput() is not { } idle || at - TimeSpan.FromSeconds(idle) <= own;
    }

    public HumanTakeoverEvent? CheckTakeover(int? expectedFrontPID = null, int? currentFrontPID = null)
    {
        var current = now();
        if (ExplicitHumanControl)
        {
            var held = LastTakeover ?? new HumanTakeoverEvent(HumanTakeoverKind.ExplicitUserTakeover, current, "User has control.");
            LastTakeover = held;
            return held;
        }
        if (yieldUntil is { } until && current < until) return LastTakeover;
        if (expectedFrontPID is { } expected && currentFrontPID is { } front && expected != front && !OwnChange(front, current))
            return Yield(HumanTakeoverKind.FrontAppSwitched, current, $"Active application changed from {expected} to {front}.");
        if (expectedPointer is { } target && probe.CurrentPointerLocation() is { } actual)
        {
            double distance = Math.Sqrt(Math.Pow(actual.X - target.X, 2) + Math.Pow(actual.Y - target.Y, 2));
            if (distance > PointerTolerance)
                return Yield(HumanTakeoverKind.PointerMoved, current,
                    $"Pointer moved {(int)Math.Round(distance, MidpointRounding.AwayFromZero)} px away from assistant target.");
        }
        if (probe.SecondsSinceLastHardwareInput() is { } idleSeconds)
        {
            bool withinSyntheticGrace = lastSyntheticInputAt is { } synthetic && current - synthetic <= SyntheticGraceWindow;
            if (!withinSyntheticGrace && TimeSpan.FromSeconds(idleSeconds) <= TimeSpan.FromMilliseconds(120))
                return Yield(HumanTakeoverKind.HardwareInput, current, "Physical keyboard or mouse input detected.");
        }
        return null;
    }

    public void EnsureAssistantControl(int? expectedFrontPID = null, int? currentFrontPID = null)
    {
        if (CheckTakeover(expectedFrontPID, currentFrontPID) is { } taken)
            throw new UserIssue($"Paused because you took control ({taken.Detail}). Say “go ahead and take control” to resume.");
    }

    HumanTakeoverEvent Yield(HumanTakeoverKind kind, DateTimeOffset at, string detail)
    {
        var taken = new HumanTakeoverEvent(kind, at, detail);
        LastTakeover = taken;
        yieldUntil = at + YieldCooldown;
        return taken;
    }

    sealed class SilentProbe : HumanInputProbe
    {
        public CGPoint? CurrentPointerLocation() => null;
        public double? SecondsSinceLastHardwareInput() => null;
    }
}

/// A clock that never jumps when the system time is corrected.
static class SteadyClock
{
    static readonly DateTimeOffset origin = DateTimeOffset.UtcNow;
    static readonly Stopwatch elapsed = Stopwatch.StartNew();
    public static DateTimeOffset Now() => origin + elapsed.Elapsed;
}
