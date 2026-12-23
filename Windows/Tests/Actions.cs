namespace DoomsMagic;

public class Actions
{
    [Fact]
    public void TestNativeButtonLabels()
    {
        Assert.Equal("Continue", NativeControl.ControlName(null, null, "  Continue ", null));
        Assert.Equal("7", NativeControl.ControlName(null, null, null, "Seven"));
        Assert.Null(NativeControl.ControlName(null, null, null, "SevenPercent"));
        Assert.Equal(NativeControl.Digit("seven"), NativeControl.Digit("7"));
        Assert.Null(NativeControl.Digit("17"));
    }

    [Fact]
    public void TestFrontWindowBehindDoomsMagic()
    {
        var pip = new NativeControl.WindowCandidate(1, 10, Ordinary: true, Topmost: true);
        var tool = new NativeControl.WindowCandidate(2, 11, Ordinary: false, Topmost: false);
        var editor = new NativeControl.WindowCandidate(3, 12, Ordinary: true, Topmost: false);
        // An always-on-top window of another app does not become the front app while a normal one is there.
        Assert.Equal((3, 12), NativeControl.PickFront(null, new[] { pip, tool, editor }));
        Assert.Equal((1, 10), NativeControl.PickFront(null, new[] { tool, pip }));
        Assert.Equal((0, -1), NativeControl.PickFront(null, new[] { tool }));
        // The app last in front wins over the stacking order.
        var recent = new NativeControl.WindowCandidate(4, 13, Ordinary: true, Topmost: false);
        Assert.Equal((4, 13), NativeControl.PickFront(recent, new[] { pip, editor }));
        Assert.Equal((3, 12), NativeControl.PickFront(recent with { Ordinary = false }, new[] { pip, editor }));
    }

    [Fact]
    public void TestNativeControlReferences()
    {
        var click = Assert.IsType<NamedClick>(NamedClick.Parse("Click the Save button in Notepad."));
        Assert.Equal("Save", click.Label);
        Assert.Equal("Notepad", click.App);
        Assert.Equal("7", NamedClick.Parse("click on 7")?.Label);
        Assert.Null(NamedClick.Parse("Please explain how to click Save"));
        var step = new Step("click", Control: 1).Validated();
        Assert.Equal(1, step.Control);
        Assert.Throws<UserIssue>(() => DesktopInput.FromAction(step));
        Assert.Throws<UserIssue>(() => new Step("click", Control: 0).Validated());
        Assert.Throws<UserIssue>(() => new Step("click", X: 0.2, Y: 0.1, Control: 2).Validated());
        Assert.Throws<UserIssue>(() => new Step("type", Text: "hello", Control: 1).Validated());
        Assert.Throws<UserIssue>(() => new Step("click", Control: 0).Validate(false));
        Assert.Throws<UserIssue>(() => new Step("click", X: 0.2, Y: 0.1, Control: 2).Validate(false));
        Assert.Throws<UserIssue>(() => new Step("type", Text: "hello", Control: 1).Validate(false));
        // The gate the provider uses rejects a bad control with the Mac's words.
        foreach (var bad in new[] { new Step("click", Control: 0), new Step("point", Control: 49),
            new Step("click", X: 0.2, Y: 0.1, Control: 2), new Step("point", X: 0.2, Y: 0.1, Control: 2) })
            Assert.Equal("Invalid action from model. Try again.", Assert.Throws<UserIssue>(() => bad.Validate(false)).Message);
    }

    [Fact]
    public void TestBoundaries()
    {
        var size = new CGSize(1400, 900);
        var click = new Step("click", X: 1, Y: 0.5).Validated();
        Assert.Equal(new CGPoint(1399, 450), click.Position(size));
        Assert.Throws<UserIssue>(() => new Step("click", X: 0.1).Validated());
        Assert.Throws<UserIssue>(() => new Step("point", X: -0.1, Y: 0.2).Validated());
        Assert.Throws<UserIssue>(() => new Step("highlight", X: 0.5, Y: 0, Width: 0.7, Height: 0.1).Validated());
        Assert.Throws<UserIssue>(() => new Step("scroll", X: 0.2, Y: 0.2, Pixels: int.MinValue).Validated());
        Assert.Throws<UserIssue>(() => new Step("type", Text: "hi\n").Validated());
        Assert.Throws<UserIssue>(() => new Step("key", Text: "command").Validated());
        Assert.True(new Step("type", Text: "苹果").Validated().NeedsInput);
        Assert.False(new Step("point", X: 0.2, Y: 0.1).Validated().NeedsInput);
    }

    [Fact]
    public void TestModelActionsKeepTheirShape()
    {
        Assert.Throws<UserIssue>(() => new Step("done", Message: new string('a', 2049)).Validated());
        Assert.Throws<UserIssue>(() => new Step("done", Message: new string('a', 2049)).Validate(false));
        Assert.Throws<UserIssue>(() => new Step("type", Text: "a​b").Validated());
        Assert.Throws<UserIssue>(() => new Step("leap", X: 0.2, Y: 0.2).Validated());
        Assert.True(new Step("click", X: 1, Y: 0).Validate(false).Input);
        Assert.Equal(3, new Step("point", Control: 3).Validate(false).Control);
        Assert.Throws<UserIssue>(() => new Step("click", X: 0.2, Y: 0.3).Validate(true));
        Assert.Equal("Here", new Step("answer", Text: "Here").Validate(true).Text);

        var restyle = Json.Decode<Step>("""{"action":"done","restyle":true,"style":{"scale":3}}""")!.Validated();
        Assert.True(restyle.Restyle);
        Assert.Null(restyle.Dismiss);
        Assert.True(Json.Decode<Step>("""{"action":"done","dismiss":true}""")!.Validated().Dismiss);

        // Explicit nulls read as absent fields, as the Mac decodes them.
        var click = Json.Decode<Step>("""{"action":"click","x":0.5,"y":0.5,"text":null,"message":null}""")!;
        Assert.Equal(("", ""), (click.Validated().Text, click.Validate(false).Message));
        var done = Json.Decode<Step>("""{"action":"done","message":null,"text":null}""")!;
        Assert.Equal("Done", done.Validate(false).Label);
        Assert.Throws<UserIssue>(() => Json.Decode<Step>("""{"action":"key","text":null}""")!.Validated());
        Assert.Throws<UserIssue>(() => Json.Decode<Step>("""{"action":"type","text":null}""")!.Validate(false));

        // The message limit counts characters as a person sees them.
        string emoji = string.Concat(Enumerable.Repeat("😀", 1100));
        Assert.Equal(emoji, new Step("done", emoji).Validated().Message);
        Assert.Equal(emoji, new Step("done", emoji).Validate(false).Message);
        Assert.Throws<UserIssue>(() => new Step("done", string.Concat(Enumerable.Repeat("😀", 2049))).Validated());
    }

    [Fact]
    public void TestActionLabels()
    {
        Assert.Equal("Click at the pointer", new Step("click", X: 0.5, Y: 0.5).Label);
        Assert.Equal("Scroll -240 (wheel delta, 120 per notch)", new Step("scroll", X: 0.5, Y: 0.5, Pixels: -240).Label);
        Assert.Equal("Type “hello”", new Step("type", Text: "hello").Label);
        Assert.Equal("Press return", new Step("key", Text: "return").Label);
        Assert.Equal("Done", new Step("done").Label);
        Assert.Equal("Saved", new Step("done", "Saved").Label);
        Assert.Equal("Here", new Step("point", X: 0.1, Y: 0.1).Label);
        Assert.Equal("The Save button", new Step("highlight", "The Save button", 0.1, 0.1, 0.2, 0.2).Label);
    }

    [Fact]
    public async Task TestActionPaceSavesAndPaces()
    {
        var saved = UserDefaults.Standard;
        try
        {
            UserDefaults.Standard = new UserDefaults();
            Assert.Equal(ActionPace.Normal, ActionPace.Current);
            ActionPace.Current = ActionPace.Guided;
            Assert.Equal("Slow · follow pointer", UserDefaults.Standard.String("actionPace"));
            Assert.Equal(ActionPace.Guided, ActionPace.Current);
            UserDefaults.Standard.Set("Hasty", "actionPace");
            Assert.Equal(ActionPace.Normal, ActionPace.Current);
        }
        finally { UserDefaults.Standard = saved; }

        Assert.Equal(new[] { "Responsive", "Standard", "Slow · follow pointer" }, ActionPace.AllCases.Select(pace => pace.RawValue));
        Assert.Equal(ActionPace.Responsive, ActionPace.FromRawValue("Responsive"));
        Assert.Null(ActionPace.FromRawValue("responsive"));

        var type = new Step("type", Text: "a");
        var click = new Step("click", X: 0.5, Y: 0.5);
        Assert.Equal(TimeSpan.FromMilliseconds(100), ActionPace.Responsive.ObservationDelay(type));
        Assert.Equal(TimeSpan.FromMilliseconds(200), ActionPace.Responsive.ObservationDelay(click));
        Assert.Equal(TimeSpan.FromMilliseconds(160), ActionPace.Normal.ObservationDelay(type));
        Assert.Equal(TimeSpan.FromMilliseconds(440), ActionPace.Normal.ObservationDelay(click));
        Assert.Equal(TimeSpan.FromMilliseconds(800), ActionPace.Guided.ObservationDelay(type));

        var waits = new List<TimeSpan>();
        Task Sleep(TimeSpan duration, CancellationToken token) { waits.Add(duration); return Task.CompletedTask; }
        await ActionPace.Normal.BeforeInput(sleep: Sleep);
        await ActionPace.Responsive.BeforeInput(sleep: Sleep);
        Assert.Empty(waits);
        await ActionPace.Guided.BeforeInput(sleep: Sleep);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(750) }, waits);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ActionPace.Normal.BeforeInput(stopped.Token, Sleep));
    }
}
