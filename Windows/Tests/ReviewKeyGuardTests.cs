using System;

namespace DoomsMagic;

public class ReviewKeyGuardTests
{
    const int Alt = 0x12, A = 0x41, Enter = 0x0D, Tab = 0x09;

    static (ReviewKeyGuard Guard, Action<int> Wait) Make()
    {
        var clock = TimeSpan.FromSeconds(10);
        return (new ReviewKeyGuard(() => clock), milliseconds => clock += TimeSpan.FromMilliseconds(milliseconds));
    }

    [Fact]
    public void AClickAllowsAtOnceAndKeysWaitForTheGraceTime()
    {
        var (guard, wait) = Make();
        Assert.True(guard.MayAllow(ReviewInputKind.Pointer));
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
        guard.Arrived(Array.Empty<int>());
        Assert.True(guard.HasKeyboard);
        Assert.True(guard.MayAllow(ReviewInputKind.Pointer));
        wait(100);
        guard.Pressed(Tab);
        guard.Released(Tab);
        guard.Pressed(Enter);
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
        guard.Released(Enter);
        wait(599);
        Assert.False(guard.Settled);
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
        wait(1);
        Assert.True(guard.Settled);
        guard.Pressed(Alt);
        guard.Pressed(A);
        Assert.True(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
        Assert.Equal(TimeSpan.FromMilliseconds(700), ReviewKeyGuard.Grace);
    }

    [Fact]
    public void AKeyAlreadyDownWhenTheKeyboardArrivedAllowsNothingUntilItIsLetGo()
    {
        var (guard, wait) = Make();
        guard.Arrived(new[] { Alt, Enter });
        wait(900);
        guard.Pressed(A);
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
        // Held down, it repeats: a repeat never allows, before or after the key is let go.
        Assert.False(guard.MayAllow(ReviewInputKind.Key, repeat: true, chord: Enter));
        guard.Released(Alt);
        guard.Pressed(Alt);
        Assert.True(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
        guard.Released(Enter);
        guard.Pressed(Enter);
        Assert.True(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
        Assert.False(guard.MayAllow(ReviewInputKind.Key, repeat: true, chord: Enter));
    }

    [Fact]
    public void AKeyPressedDuringTheGraceTimeAndStillHeldAllowsNothing()
    {
        var (guard, wait) = Make();
        guard.Arrived(Array.Empty<int>());
        wait(300);
        guard.Pressed(Alt);
        wait(600);
        guard.Pressed(A);
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
        guard.Released(Alt);
        guard.Pressed(Alt);
        Assert.True(guard.MayAllow(ReviewInputKind.Key, chord: new[] { Alt, A }));
    }

    [Fact]
    public void TheGraceTimeStartsAgainWhenTheReviewLosesAndRegainsTheKeyboard()
    {
        var (guard, wait) = Make();
        guard.Arrived(Array.Empty<int>());
        wait(500);
        // Arriving again while it still has the keyboard changes nothing.
        guard.Arrived(Array.Empty<int>());
        wait(200);
        Assert.True(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
        guard.Left();
        Assert.False(guard.HasKeyboard);
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
        wait(1000);
        guard.Arrived(Array.Empty<int>());
        wait(100);
        Assert.False(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
        Assert.True(guard.MayAllow(ReviewInputKind.Pointer));
        wait(600);
        Assert.True(guard.MayAllow(ReviewInputKind.Key, chord: Enter));
    }
}
