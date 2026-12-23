namespace DoomsMagic;

/// Whisper often writes “in Calculator” as “and Calculator”, and some labels really hold “and”.
public class HeardInAppTests
{
    [Theory]
    [InlineData("Click 7 and Calculator", "Click 7 in Calculator", "Calculator")]
    [InlineData("click 7 an calculator.", "click 7 in calculator", "calculator")]
    [InlineData("Click 7 inn Calculator", "Click 7 in Calculator", "Calculator")]
    [InlineData("Click 7 on Calculator", "Click 7 in Calculator", "Calculator")]
    [InlineData("Click 7 and the Calculator", "Click 7 in Calculator", "Calculator")]
    [InlineData("Click 7, and Calculator.", "Click 7 in Calculator", "Calculator")]
    [InlineData("Click Find and Replace and Notepad", "Click Find and Replace in Notepad", "Notepad")]
    [InlineData("Point to Edit and Notepad", "Point to Edit in Notepad", "Notepad")]
    public void TheWordsAfterAMishearingOfInAreTheAppToCheck(string heard, string request, string app) =>
        Assert.Equal((request, app), NamedClick.HeardIn(heard));

    [Theory]
    [InlineData("click on File")]
    [InlineData("click File in Notepad")]
    [InlineData("click Find in Notepad and Calculator")]
    [InlineData("Open Notepad and search")]
    [InlineData("click Save")]
    public void OtherWordsHaveNoAppToCheck(string heard) => Assert.Null(NamedClick.HeardIn(heard));

    [Fact]
    public void ALabelWithAndIsAClickOnlyWhenReadLiterally()
    {
        Assert.Null(NamedClick.Parse("click Find and Replace"));
        Assert.Equal(new NamedClick("Find and Replace", null), NamedClick.Literal("click Find and Replace"));
        Assert.Equal(new NamedClick("Terms and Conditions", "Edge"), NamedClick.Literal("Please click the Terms and Conditions button in Edge"));
        Assert.Equal(NamedClick.Parse("click File in Notepad"), NamedClick.Literal("click File in Notepad"));
    }

    // The heard words, the app in front, the controls it has, then the control pressed and the task's title.
    [Theory]
    [InlineData("Click 7 and Calculator", "Calculator", "7|8", "7", "Click 7 in Calculator")]
    [InlineData("click 7 an calculator.", "Calculator", "7|8", "7", "click 7 in calculator")]
    [InlineData("Click 7 inn Calculator", "Calculator", "7|8", "7", "Click 7 in Calculator")]
    [InlineData("Click 7 on Calculator", "Calculator", "7|8", "7", "Click 7 in Calculator")]
    [InlineData("Click 7 and the Calculator", "Calculator", "7|8", "7", "Click 7 in Calculator")]
    [InlineData("Click 7, and Calculator.", "Calculator", "7|8", "7", "Click 7 in Calculator")]
    [InlineData("Click 7 in Calculator", "Calculator", "7|8", "7", "Click 7 in Calculator")]
    [InlineData("Click 7 and Calculator", "Calculator", "7 and Calculator|7", "7 and Calculator", "Click 7 and Calculator")]
    [InlineData("Click 7 on Calculator", "Calculator", "7 on Calculator|7", "7 on Calculator", "Click 7 on Calculator")]
    [InlineData("click Find and Replace", "notepad", "Find and Replace|File", "Find and Replace", "click Find and Replace")]
    [InlineData("Click drag and drop.", "notepad", "Drag and drop", "Drag and drop", "Click drag and drop.")]
    [InlineData("Please click the Terms and Conditions button", "msedge", "Terms and Conditions", "Terms and Conditions",
        "Please click the Terms and Conditions button")]
    [InlineData("Click Find and Replace and Notepad", "notepad", "Find and Replace", "Find and Replace", "Click Find and Replace in Notepad")]
    [InlineData("Click Go and Frobnicator", "Frobnicator", "Go", "Go", "Click Go in Frobnicator")]
    public void AHeardClickPressesTheControlItMeans(string heard, string front, string labels, string pressed, string title) =>
        MainActor.Run(async () =>
        {
            var (session, desktop, controls) = Make(front, labels);
            session.Submit(heard);
            for (int i = 0; i < 50 && session.Pending == null && session.Current.Running; i++) await Task.Delay(1);
            // Words heard only after a fix, or with no app named, are reviewed, and the review names the control
            // pressed. "Click 7 in Calculator" names both and runs without one.
            Assert.Equal(heard != "Click 7 in Calculator", session.Pending != null);
            if (session.Pending != null)
            {
                Assert.Contains($"“{pressed}”", session.Pending.Message);
                session.Approve();
            }
            await session.Current.Settled(desktop.Clock);
            Assert.Equal(new[] { pressed }, controls.Where(control => control.Presses == 1).Select(control => control.Name));
            Assert.Equal(1, controls.Sum(control => control.Presses));
            Assert.Equal(title, session.Current.Title);
            Assert.StartsWith("Pressed " + pressed, session.Reply?.Text);
        });

    [Theory]
    [InlineData("Click 7 and Calculator", "notepad", "7", "Bring Calculator to the front, then try again.")]
    [InlineData("click Save and close the window", "notepad", "Save|Close", "Couldn’t identify one visible “Save and close the window” control in notepad.")]
    [InlineData("click Find and Replace", "notepad", "Find|Replace", "Couldn’t identify one visible “Find and Replace” control in notepad.")]
    public void AHeardClickWithoutItsControlPressesNothing(string heard, string front, string labels, string status) =>
        MainActor.Run(async () =>
        {
            var (session, desktop, controls) = Make(front, labels);
            session.Submit(heard);
            // A control that is not found is looked for a second time, a moment later on the clock.
            await session.Current.Settled(desktop.Clock);
            Assert.Null(session.Pending);
            Assert.Equal(0, controls.Sum(control => control.Presses));
            Assert.Equal(status, session.Status);
        });

    [Fact]
    public void TwoRequestsJoinedByAndGoToTheModelWhenNoControlHasTheWholeLabel() => MainActor.Run(async () =>
    {
        var (session, desktop, controls) = Make("notepad", "Save|Close");
        session.LaunchSettings = Profile.Local;
        var model = session.Answering();
        // An answer is only words for a request to act, so the model is asked once more for an action.
        model.Replies.Enqueue("""{"action":"answer","text":"Save, then close."}""");
        model.Replies.Enqueue("""{"action":"answer","text":"Save, then close."}""");
        session.Submit("click Save and close the window");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(2, model.Asked.Count);
        Assert.Contains(ActionReply.NotDone, model.Asked[1]);
        Assert.Equal(0, controls.Sum(control => control.Presses));
        Assert.Equal("click Save and close the window", session.Current.Title);
    });

    [Theory]
    [InlineData("Point to 7 and Calculator", "Calculator", "7|8", "Located 7")]
    [InlineData("Point to 7 an Calculator", "Calculator", "7|8", "Located 7")]
    [InlineData("Point to 7 and Calculator", "Calculator", "7 and Calculator|7", "Located 7 and Calculator")]
    [InlineData("point to Find and Replace", "notepad", "Find and Replace|File", "Located Find and Replace")]
    public void AHeardPointFindsTheControlItMeans(string heard, string front, string labels, string reply) =>
        MainActor.Run(async () =>
        {
            var (session, desktop, _) = Make(front, labels);
            session.Submit(heard);
            await session.Current.Settled(desktop.Clock);
            Assert.Equal(reply, session.Reply?.Text);
        });

    static (Session, FakeDesktop, List<FakeControl>) Make(string front, string labels)
    {
        var (session, desktop, _) = Sessions.Make();
        var controls = labels.Split('|').Select((label, index) =>
            new FakeControl { Name = label, Frame = new(100 + index * 120, 100, 80, 30) }).ToList();
        desktop.Controls.AddRange(controls);
        desktop.Front = front;
        return (session, desktop, controls);
    }
}
