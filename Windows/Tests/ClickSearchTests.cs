using System;
using System.Threading.Tasks;
using Xunit;

namespace DoomsMagic;

public class ClickSearchTests
{
    [Fact]
    public void AControlMissedByTheFirstSearchIsFoundByTheSecond() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        var button = new FakeControl { Name = "New Tab", Role = "Button" };
        desktop.Controls.Add(button);
        desktop.Front = "msedge";
        desktop.Title = "New Tab - Microsoft Edge";
        desktop.EmptyScans = 1;
        session.Submit("Click New tab in Microsoft Edge");
        for (int i = 0; i < 50 && session.Pending == null && session.Current.Running; i++)
        {
            await Task.Delay(1);
            desktop.Clock.Advance(100);
        }
        // The press names the control and the app, so it may run without a review; one that appears is allowed.
        if (session.Pending != null) session.Approve();
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(2, desktop.Scans);
        Assert.Equal(1, button.Presses);
        session.Stop();
    });

    [Fact]
    public void AControlThatIsNotThereIsSearchedForTwiceAndNoMore() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Front = "msedge";
        desktop.Title = "New Tab - Microsoft Edge";
        session.Submit("Click New tab in Microsoft Edge");
        await session.Current.Settled(desktop.Clock);
        Assert.StartsWith("Couldn’t identify one visible “New tab” control in ", session.Status);
        Assert.Equal(2, desktop.Scans);
        session.Stop();
    });

    [Fact]
    public void TwoControlsWithOneNameAreNotSearchedForAgain() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Controls.Add(new FakeControl { Name = "Save", Role = "Button", Frame = new(10, 10, 40, 20) });
        desktop.Controls.Add(new FakeControl { Name = "Save", Role = "Button", Frame = new(300, 10, 40, 20) });
        desktop.Front = "notepad";
        session.Submit("Click Save in Notepad");
        await session.Current.Settled(desktop.Clock);
        Assert.StartsWith("Couldn’t identify one visible “Save” control in ", session.Status);
        Assert.Equal(1, desktop.Scans);
        session.Stop();
    });
}
