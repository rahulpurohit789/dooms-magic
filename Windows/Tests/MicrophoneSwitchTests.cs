namespace DoomsMagic;

// A run Windows refused the microphone may keep being refused for a while after the switch is turned on. Doom's Magic
// notices that moment so it can open the microphone again before listening, and say so honestly if it still cannot.
public class MicrophoneSwitchTests
{
    static MicrophoneAccess.Readings Read(string? device, string? apps, string? desktop, int? policy = null,
        MicrophoneAccess.Capture probe = MicrophoneAccess.Capture.NotTried) => new(device, apps, desktop, policy, true, true, probe);

    [Fact]
    public void ASwitchTurnedOnSinceTheRefusalIsNoticed()
    {
        var refused = Read("Allow", null, null, probe: MicrophoneAccess.Capture.Denied);
        Assert.True(MicrophoneAccess.SwitchTurnedOn(refused, Read("Allow", "Allow", "Allow")));
        Assert.True(MicrophoneAccess.SwitchTurnedOn(refused, Read("Allow", "Allow", null)));
        Assert.True(MicrophoneAccess.SwitchTurnedOn(Read("Allow", "Deny", null), Read("Allow", "Allow", null)));
        Assert.True(MicrophoneAccess.SwitchTurnedOn(Read("Allow", "Allow", "Allow", policy: 2), Read("Allow", "Allow", "Allow")));
        // Nothing changed: what was refused stays refused, with no extra open.
        Assert.False(MicrophoneAccess.SwitchTurnedOn(refused, Read("Allow", null, null, probe: MicrophoneAccess.Capture.Opened)));
        Assert.False(MicrophoneAccess.SwitchTurnedOn(refused, refused));
        // Changed, but something still refuses.
        Assert.False(MicrophoneAccess.SwitchTurnedOn(refused, Read("Allow", "Allow", "Deny")));
        Assert.False(MicrophoneAccess.SwitchTurnedOn(refused, Read("Deny", null, null)));
        Assert.False(MicrophoneAccess.SwitchTurnedOn(refused, Read("Allow", "Allow", "Allow", policy: 2)));
    }

    [Fact]
    public void WhatTheBarSaysWhileWindowsHasNotCaughtUp()
    {
        Assert.Equal("Windows has not let Doom's Magic open the microphone yet. Press the microphone again, or restart Doom's Magic.", MicrophoneAccess.NotYet);
        Assert.DoesNotContain("Sound", MicrophoneAccess.NotYet);
    }
}
