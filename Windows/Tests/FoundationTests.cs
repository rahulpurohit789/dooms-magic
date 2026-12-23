namespace DoomsMagic;

public class FoundationTests
{
    [Fact]
    public void RectanglesIntersectAndUnion()
    {
        var a = new CGRect(0, 0, 10, 10);
        var b = new CGRect(5, 5, 10, 10);
        Assert.Equal(new CGRect(5, 5, 5, 5), a.Intersection(b));
        Assert.Equal(new CGRect(0, 0, 15, 15), a.Union(b));
        Assert.True(a.Intersects(b));
        Assert.True(a.Intersection(new CGRect(10, 0, 5, 5)).IsNull);
        Assert.True(a.Intersection(new CGRect(20, 20, 5, 5)).IsEmpty);
        Assert.Equal(b, CGRect.Null.Union(b));
    }

    [Fact]
    public void RectanglesContainAndInset()
    {
        var r = new CGRect(-200, 0, 200, 100);
        Assert.True(r.Contains(new CGPoint(-200, 0)));
        Assert.False(r.Contains(new CGPoint(0, 0)));
        Assert.True(r.Contains(new CGRect(-150, 10, 20, 20)));
        Assert.False(r.Contains(new CGRect(-10, 10, 20, 20)));
        Assert.Equal(new CGRect(-190, 10, 180, 80), r.InsetBy(10, 10));
        Assert.True(r.InsetBy(60, 60).IsNull);
        Assert.Equal(-100, r.MidX);
        Assert.Equal(new CGRect(0, 0, 10, 10), new CGRect(10, 10, -10, -10).Standardized);
    }

    [Fact]
    public void HexReadsShortLongAndNamedColors()
    {
        Assert.True(Hex.TryParse("#FF334F", out var red));
        Assert.Equal((255, 51, 79), (red.R, red.G, red.B));
        Assert.True(Hex.TryParse("#0f0", out var green) && green == (0, 255, 0));
        Assert.True(Hex.TryParse("#80FFFFFF", out var white) && white == (255, 255, 255));
        Assert.True(Hex.TryParse("Purple", out var purple) && purple == (128, 0, 128));
        Assert.False(Hex.TryParse("not a color", out _));
        Assert.False(Hex.TryParse("#12345", out _));
        Assert.False(Hex.TryParse(null, out _));
    }

    [Fact]
    public void DefaultsRoundTripAndPersist()
    {
        string file = Path.Combine(AppPaths.Data, "defaults-" + Guid.NewGuid().ToString("N") + ".json");
        var store = new UserDefaults(file);
        Assert.False(store.Bool("automatic"));
        Assert.Null(store.String("pace"));
        store.Set(true, "automatic");
        store.Set("Standard", "pace");
        store.Set(new[] { "a", "b" }, "names");
        store.Set(new byte[] { 1, 2, 3 }, "blob");
        var reopened = new UserDefaults(file);
        Assert.True(reopened.Bool("automatic"));
        Assert.Equal("Standard", reopened.String("pace"));
        Assert.Equal(new[] { "a", "b" }, reopened.StringArray("names"));
        Assert.Equal(new byte[] { 1, 2, 3 }, reopened.Data("blob"));
        Assert.Equal(0, reopened.Integer("pace"));
        reopened.RemoveObject("pace");
        Assert.False(new UserDefaults(file).Has("pace"));
    }

    [Fact]
    public void MemoryDefaultsStayInMemory()
    {
        var store = new UserDefaults();
        store.Set(3, "count");
        Assert.Equal(3, store.Integer("count"));
        Assert.Equal(0, new UserDefaults().Integer("count"));
    }

    [Fact]
    public void ReplyStyleKeepsColorThroughEnlargement()
    {
        var style = new ReplyStyle().Apply(ReplyStyle.Edit("can you actually write that in red")!)
            .Apply(ReplyStyle.Edit("can you make it way bigger")!);
        Assert.Equal("#FF334F", style.Color);
        Assert.Equal(3, style.Scale);
        Assert.Null(ReplyStyle.Edit("don't make it bigger"));
        Assert.Null(ReplyStyle.Edit("make the chart bigger"));
        var black = new ReplyStyle().Apply(new("black"));
        Assert.Equal("black", black.Color);
        Assert.Equal(0xffffffu, black.Ink);
        // The requested dark ink comes back once the fill turns light, as on the Mac.
        Assert.Equal(0x000000u, black.Apply(new ReplyStyle(background: "orange")).Ink);
        Assert.Equal("#FF334F", style.Apply(new("no such color")).Color);
    }

    [Fact]
    public void StepsValidateTheirShape()
    {
        Assert.True(new Step("click", X: 1, Y: 0).Validate(false).Input);
        Assert.ThrowsAny<Exception>(() => new Step("click", X: .1).Validate(false));
        Assert.ThrowsAny<Exception>(() => new Step("highlight", X: .5, Y: 0, Width: .7, Height: .2).Validate(false));
        Assert.ThrowsAny<Exception>(() => new Step("scroll", X: 0, Y: 0, Pixels: int.MinValue).Validate(false));
        Assert.ThrowsAny<Exception>(() => new Step("type", Text: "test\n").Validate(false));
        Assert.ThrowsAny<Exception>(() => new Step("key", Text: "ctrl").Validate(false));
        Assert.ThrowsAny<Exception>(() => new Step("click", X: .2, Y: .3).Validate(true));
        Assert.ThrowsAny<Exception>(() => new Step("click", Control: 0).Validate(false));
        Assert.ThrowsAny<Exception>(() => new Step("click", Control: 1, X: .4, Y: .8).Validate(false));
    }

    [Fact]
    public void ProfilesRejectUnsafeEndpoints()
    {
        var profile = new Profile { Model = "vision" };
        foreach (string bad in new[] { "http://remote.example", "file:///local", "https://u:p@example.org" })
            Assert.ThrowsAny<Exception>(() => (profile with { Endpoint = bad }).Url);
        Assert.Equal("http://127.0.0.1:8080/v1/chat/completions", Profile.Local.Url.AbsoluteUri);
        Assert.NotEqual(profile.Account, (profile with { Endpoint = "https://example.org" }).Account);
        Assert.NotEqual(profile.Account, (profile with { Id = Guid.NewGuid() }).Account);
    }

    [Fact]
    public void RepeatedAttemptsCompareScreens()
    {
        var attempt = new Attempt(new("click", X: .25, Y: .6), new byte[1024], 7);
        var similar = new Attempt(new("click", X: .251, Y: .6), new byte[1024], 7);
        similar.Pixels[3] = 250;
        Assert.True(attempt.Repeats(similar));
        Assert.False(attempt.Repeats(similar with { Process = 8 }));
    }

    [Fact]
    public void RectanglesPrintWithoutRecursing()
    {
        Assert.Equal("(1, 2.5, 3, 4)", new CGRect(1, 2.5, 3, 4).ToString());
        Assert.Contains("(1, 2.5, 3, 4)", $"{new CGRect(1, 2.5, 3, 4)}");
        Assert.False(string.IsNullOrEmpty(CGRect.Null.ToString()));
    }

    [Fact]
    public void RectanglesEncodeOnlyTheirFourNumbers()
    {
        var r = new CGRect(-200, 10.5, 300, 40);
        Assert.Equal("{\"x\":-200,\"y\":10.5,\"width\":300,\"height\":40}", Json.Encode(r));
        Assert.Equal(r, Json.Decode<CGRect>(Json.Encode(r)));
        Assert.True(Json.Decode<CGRect>(Json.Encode(CGRect.Null)).IsNull);
        Assert.Equal(new CGPoint(1, 2), Json.Decode<CGPoint>(Json.Encode(new CGPoint(1, 2))));
        Assert.Equal(new CGSize(3, 4), Json.Decode<CGSize>(Json.Encode(new CGSize(3, 4))));
    }

    [Fact]
    public void JsonUsesWebNamesAndTextEnums()
    {
        Assert.Equal("{\"day\":\"friday\"}", Json.Encode(new { Day = DayOfWeek.Friday }));
        Assert.Equal(.5, Json.Decode<Step>("{\"action\":\"point\",\"x\":0.5,\"y\":0.2}")!.X);
    }
}
