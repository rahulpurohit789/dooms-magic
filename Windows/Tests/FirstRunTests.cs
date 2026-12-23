namespace DoomsMagic;

public class FirstRunTests
{
    [Fact]
    public void TheWindowListsFourRequestsAndTheirFollowUp()
    {
        Assert.Equal(4, FirstRun.Examples.Count);
        Assert.Equal("“Open Calculator”, then “Click 7 in Calculator”", FirstRun.Line(FirstRun.Examples[1]));
        Assert.Equal("“Can you hear me?”", FirstRun.Line(FirstRun.Examples[0]));
        Assert.Equal(new[] { "Can you hear me?", "Open Calculator", "Click 7 in Calculator", "Calculate 84 * 36", "Write a note saying hello" },
            FirstRun.Requests);
        Assert.Contains("Credential Manager", FirstRun.ModelNote);
        Assert.Contains("Permissions", FirstRun.Again);
    }

    // What the window promises must hold with no model and no key: each request runs here and none asks for a model.
    [Fact]
    public void EveryExampleRunsWithoutAModel() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        int asked = 0;
        session.OpenSettings = () => asked++;
        desktop.Controls.Add(new FakeControl { Name = "7" });
        var replies = new List<string>();
        foreach (string request in FirstRun.Requests)
        {
            desktop.Front = request.Contains("Calculator") ? "Calculator" : null;
            session.Stop();
            session.Submit(request);
            Assert.NotEqual("Choose a model in Settings to continue.", session.Status);
            for (int i = 0; i < 50 && session.Pending == null && session.Current.Running; i++) await Task.Delay(1);
            // Nothing asks first: the press names the key and the app, and the rest are Doom's Magic's own.
            Assert.Null(session.Pending);
            await session.Current.Settled(desktop.Clock);
            replies.Add(session.Reply?.Text ?? session.Status);
        }
        Assert.Equal(0, asked);
        Assert.Equal(1, desktop.Controls[0].Presses);
        Assert.Equal("I can read your message", replies[0]);
        Assert.Equal("open Calculator", replies[1]);
        Assert.StartsWith("Pressed 7", replies[2]);
        Assert.Equal("direct Calculate 84 * 36", replies[3]);
        Assert.Equal("direct Write a note saying hello", replies[4]);
    });

    [Fact]
    public void OnlyAFreshProfileOrASwitchedOffMicrophoneOpensAWindowAtLaunch()
    {
        Assert.Equal(FirstRun.Launch.Welcome, FirstRun.AtLaunch(false, false, false));
        Assert.Equal(FirstRun.Launch.Welcome, FirstRun.AtLaunch(false, true, true));
        Assert.Equal(FirstRun.Launch.None, FirstRun.AtLaunch(true, false, false));
        Assert.Equal(FirstRun.Launch.Microphone, FirstRun.AtLaunch(true, true, false));
        Assert.Equal(FirstRun.Launch.None, FirstRun.AtLaunch(true, true, true));
        Assert.True((PermissionSnapshot.Empty with { Microphone = PermissionGrant.Denied }).MicrophoneSwitchedOff);
        Assert.True((PermissionSnapshot.Empty with { Microphone = PermissionGrant.Restricted }).MicrophoneSwitchedOff);
        Assert.False((PermissionSnapshot.Empty with { Microphone = PermissionGrant.Granted }).MicrophoneSwitchedOff);
        // No microphone at all is not something a switch fixes, so it does not come back at every launch.
        Assert.False((PermissionSnapshot.Empty with { Microphone = PermissionGrant.NeedsSettings }).MicrophoneSwitchedOff);
    }
}
