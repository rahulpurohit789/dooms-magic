namespace DoomsMagic;

/// How a person answers a review: aimed at one choice with the pointer, a touch or a screen reader, or with a key.
enum ReviewInputKind { Pointer, Key }

/// Decides whether an answer to a review may allow the step now. A review that has just taken the keyboard can catch
/// keys typed for the app that had it a moment before, such as Tab and Enter in a form or Alt+A for that app's menu.
/// So for a short time after the review gets the keyboard, keys allow nothing; declining and cancelling never wait,
/// and a click is aimed at its choice, so it allows at once. A key counts only once it has gone down after that time:
/// one already down when the keyboard arrived, or pressed during the wait, allows nothing until it has been let go,
/// and a key held down repeating never allows.
sealed class ReviewKeyGuard
{
    /// Long enough for keys already on their way to the other app to land here and be dropped: typing runs a key every
    /// 100 to 300 ms, and a person takes about half a second to notice that a review has appeared and read its first
    /// words. Short enough that someone who reads it and reaches for Alt+A or Tab and Enter is not kept waiting.
    public static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(700);

    readonly Func<TimeSpan> now;
    TimeSpan? arrived;
    readonly HashSet<int> held = new();

    public ReviewKeyGuard(Func<TimeSpan>? now = null) => this.now = now ?? (() => Stopwatch.GetElapsedTime(0));

    /// True while the review has the keyboard.
    public bool HasKeyboard => arrived != null;

    /// True once the review has had the keyboard for the whole grace time.
    public bool Settled => arrived is { } at && now() - at >= Grace;

    /// The review got the keyboard, with these keys down at that moment. Nothing changes while it already has it.
    public void Arrived(IEnumerable<int> down)
    {
        if (arrived != null) return;
        arrived = now();
        held.Clear();
        held.UnionWith(down);
    }

    /// The review lost the keyboard. When it comes back, the grace time starts again.
    public void Left()
    {
        arrived = null;
        held.Clear();
    }

    /// A key went down while the review had the keyboard. During the grace time it is held back until it is let go.
    public void Pressed(int key)
    {
        if (!Settled) held.Add(key);
    }

    /// A key was let go, so its next press counts.
    public void Released(int key) => held.Remove(key);

    /// True when this answer may allow the step now. A key answer names every key of its chord, such as Alt and A.
    public bool MayAllow(ReviewInputKind kind, bool repeat = false, params int[] chord)
    {
        if (kind == ReviewInputKind.Pointer) return true;
        if (repeat || !Settled) return false;
        return !chord.Any(held.Contains);
    }
}
