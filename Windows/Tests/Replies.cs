namespace DoomsMagic;

public class Replies
{
    [Fact]
    public void TestFollowUpsPreserveContentAndEarlierEdits()
    {
        var reply = new Reply("Yes, I can hear you");
        var red = reply.Styled(reply.Edit("Can you actually write that in red?")!.Style!);
        var large = red.Styled(red.Edit("Can you make it way bigger?")!.Style!);
        Assert.Equal(reply.Text, large.Text);
        Assert.Equal(0xff334fu, large.Style.Ink);
        Assert.Equal(3, large.Style.Size);
        Assert.Equal(red.Reveal, large.Reveal);
        Assert.True(large.Edit("Okay, nice. Um, get rid of that.")?.Dismiss == true);
        Assert.Null(reply.Edit("Don't make it bigger"));
        Assert.Null(reply.Edit("Make the chart bigger"));
        Assert.Null(reply.Edit("Write that in red and send the email"));
    }

    [Fact]
    public void TestStyledResponseAndContext()
    {
        string response = """{"action":"done","message":"Ready","style":{"color":"#77eecc","scale":12,"bold":true}}""";
        var action = Provider.Decode(new Profile { Kind = Profile.Custom, Endpoint = Profile.Endpoints[Profile.Custom] }, response);
        var bubble = new Reply(action.Message).Styled(action.Style!);
        Assert.Equal(4, bubble.Style.Size);
        Assert.Equal(0x77eeccu, bubble.Style.Ink);
        Assert.True(bubble.Style.Bold);
        string prompt = Provider.Instruction("Underline this", Array.Empty<string>(), Array.Empty<Step>(), false, reply: bubble);
        Assert.Contains("Ready", prompt);
        Assert.Contains("#77eecc", prompt);
        Assert.Equal(0.75, bubble.Styled(new ReplyStyle(color: "invalid", scale: -1)).Style.Size);
        Assert.Equal(0xffffffu, bubble.Styled(new ReplyStyle(color: "black")).Style.Ink);
    }

    [Fact]
    public void TestFollowUpsBecomeDoneActions()
    {
        var restyle = new ReplyFollowUp { Style = new ReplyStyle(color: "red") }.AsAction();
        Assert.Equal(("done", true, (bool?)null, "red"), (restyle.Action, restyle.Restyle == true, restyle.Dismiss, restyle.Style?.Color));
        var dismiss = new ReplyFollowUp { Dismiss = true }.AsAction();
        Assert.Equal(("done", (bool?)true, (bool?)null), (dismiss.Action, dismiss.Dismiss, dismiss.Restyle));
        Assert.True(new ReplyFollowUp { ClearAll = true }.AsAction().Dismiss);
    }

    [Fact]
    public void TestPlacementAndStyleTravelAsTheSameTextAsOnTheMac()
    {
        var style = Json.Decode<ReplyStyle>("""{"background":"navy","placement":"bottom-left"}""")!;
        Assert.Equal(ReplyPlacement.BottomLeft, style.Placement);
        Assert.Equal("""{"background":"navy","placement":"bottom-left"}""", Json.Encode(style));
        Assert.Equal("{}", Json.Encode(new ReplyStyle()));
        Assert.Throws<JsonException>(() => Json.Decode<ReplyStyle>("""{"placement":"sideways"}"""));
    }

    [Fact]
    public void TestWholeFollowUpStylesKeepTheirHexColorsForTheBar()
    {
        var style = new ReplyStyle().Apply(ReplyStyle.Edit("can you actually write that in red")!)
            .Apply(ReplyStyle.Edit("can you make it way bigger")!);
        Assert.Equal("#FF334F", style.Color);
        Assert.Equal(3, style.Scale);
        Assert.Null(ReplyStyle.Edit("don't make it bigger"));
        Assert.Null(ReplyStyle.Edit("make the chart bigger"));
        Assert.Null(ReplyStyle.Edit("get rid of that"));
        Assert.True(ReplyStyle.Edit("make it underlined")!.Underline);
    }
}
