using System.Globalization;

namespace DoomsMagic;

public class PieChartTests
{
    static Step Visits(string action) => new(action, Title: "Visits", Labels: new[] { "North", "South", "East" }, Values: new[] { 50d, 30d, 20d });

    [Fact]
    public void PieAndDonutAreSpokenAsTheirOwnCharts()
    {
        foreach (string words in new[] { "Make it a pie chart.", "make it a pie chart", "Change it to a pie chart!" })
            Assert.Equal(new Step("pie"), Tools.Direct(words));
        foreach (string words in new[] { "Make it a donut chart.", "change it to a donut chart" })
            Assert.Equal(new Step("donut"), Tools.Direct(words));
        Assert.Null(Tools.Direct("make it a pie"));
    }

    [Fact]
    public async Task AModelAskedForAPieReturnsAPie()
    {
        Assert.Contains("Pie chart: {\"action\":\"pie\"", Tools.Instructions);
        Assert.Contains("Donut chart: {\"action\":\"donut\"", Tools.Instructions);
        Assert.DoesNotContain("Donut or pie", Tools.Instructions);
        Assert.Equal("Drawing chart", Tools.Progress("pie"));
        Assert.Equal("pie", new Step("pie").Validate(true).Action);

        var model = new FakeModel();
        model.Replies.Enqueue("""{"action":"pie","title":"Visits","labels":["North","South"],"values":[80,20]}""");
        var provider = new Provider(new Profile { Kind = Profile.Tools, Endpoint = "http://127.0.0.1:9090/v1/chat/completions", Model = "m" },
            "key", new HttpClient(model));
        var step = await provider.Plan("Make a pie chart of visits", "");
        Assert.Equal(("pie", "Visits"), (step.Action, step.Title));
        Assert.Equal(new[] { 80d, 20d }, step.Values);
        Assert.Contains("Pie chart:", model.Asked.Single());
    }

    [Fact]
    public void APieIsFilledToTheCentreAndADonutKeepsItsHole()
    {
        var art = new ChartArt(new ChartData(Visits("pie"), null));
        var scene = art.Scene();
        var wedges = scene.Items.OfType<SceneLine>().Where(line => line.Id?.StartsWith("wedge-") == true).ToList();
        Assert.Equal(3, wedges.Count);
        Assert.Empty(scene.Items.OfType<SceneArc>());
        Assert.All(wedges, wedge =>
        {
            Assert.True(wedge.Closed);
            Assert.NotNull(wedge.Fill);
            Assert.Equal(ChartArt.Centre, wedge.Points[0]);
            Assert.All(wedge.Points.Skip(1), point =>
                Assert.Equal(ChartArt.PieRadius, Math.Sqrt(Math.Pow(point.X - ChartArt.Centre.X, 2) + Math.Pow(point.Y - ChartArt.Centre.Y, 2)), 6));
        });
        Assert.Equal(new[] { ChartArt.Colors[0], ChartArt.Colors[1], ChartArt.Colors[2] }, wedges.Select(w => w.Fill!.Hex));
        // The wedges turn as far as the ring segments of the same data.
        var segments = art.Segments();
        Assert.Equal(1 - 0.004, segments[^1].To, 9);
        Assert.Contains("id=\"wedge-0\"", scene.Svg());

        // Painted without a graphics library, the centre is wedge, not background.
        var pie = scene.Paint(1);
        var donut = new ChartArt(new ChartData(Visits("donut"), null)).Scene().Paint(1);
        Assert.Equal(Hex("#45D6C4"), Pixel(pie, ChartArt.Centre.X + 6, ChartArt.Centre.Y));
        Assert.Equal(Hex("#45D6C4"), Pixel(pie, ChartArt.Centre.X + 150, ChartArt.Centre.Y - 20));
        Assert.True(Dark(Pixel(donut, ChartArt.Centre.X + 6, ChartArt.Centre.Y)), "The donut keeps an open centre");
        Assert.Equal(Hex("#45D6C4"), Pixel(donut, ChartArt.Centre.X + 158, ChartArt.Centre.Y - 20));
    }

    [Fact]
    public void APieKeepsTheDonutLegendAndClosesItWithTheTotal() => InEnglish(() =>
    {
        var pie = new ChartArt(new ChartData(Visits("pie"), null)).Scene();
        var donut = new ChartArt(new ChartData(Visits("donut"), null)).Scene();
        string[] Texts(VisualScene scene) => scene.Items.OfType<SceneText>().Select(t => t.Text).ToArray();
        foreach (string text in new[] { "Visits", "North", "South", "East", "50", "30", "20", "50.0%", "30.0%", "20.0%", "Total", "100" })
        {
            Assert.Contains(text, Texts(pie));
            Assert.Contains(text, Texts(donut));
        }
        var total = pie.Items.OfType<SceneText>().Single(t => t.Text == "Total");
        Assert.True(total.Box.MinX > ChartArt.Centre.X + ChartArt.PieRadius, "The total sits in the legend, not on the wedges");
        Assert.All(pie.Items.OfType<SceneText>(), t => Assert.True(t.Box.MinX >= 0 && t.Box.MaxX <= 1040 && t.Box.MinY >= 0 && t.Box.MaxY <= 620));
        var eight = new ChartArt(new ChartData(new Step("pie", Labels: Enumerable.Range(0, 8).Select(i => "L" + i).ToArray(),
            Values: Enumerable.Repeat(3d, 8).ToArray()), null)).Scene();
        Assert.All(eight.Items.OfType<SceneText>(), t => Assert.True(t.Box.MinY >= 0 && t.Box.MaxY <= 620));
    });

    [Fact]
    public void APieRevisionKeepsTheDataAndIsSavedAndReviewedAsAPie()
    {
        var tools = new Tools();
        var bars = new Step("bar", Title: "Visitors", Labels: new[] { "Mon", "Tue" }, Values: new[] { 40d, 90d });
        var bar = tools.Chart(bars);
        tools.KeepChart(bars, bar, ChartArtRenderer.RenderPNG(new ChartArt(bar)).Data);
        var command = Tools.Direct("make it a pie chart")!;
        var pie = tools.Chart(command);
        string file = tools.KeepChart(command, pie, ChartArtRenderer.RenderPNG(new ChartArt(pie)).Data);
        Assert.Equal(("pie", "Visitors"), (pie.Action, pie.Title));
        Assert.Equal(new[] { "Mon", "Tue" }, pie.Labels);
        Assert.Equal(new[] { 40d, 90d }, pie.Values);
        Assert.StartsWith("Pie chart ", Path.GetFileName(file));
        Assert.Equal("""{"action":"pie","title":"Visitors","labels":["Mon","Tue"],"values":[40,90]}""", tools.Context);
        Assert.Equal(("pie", "Visitors"), (tools.LastOutput?.Action, tools.LastOutput?.Title));
        Assert.Equal(new[] { 40d, 90d }, Tools.Data(new Step("pie"), bars).Values);

        var donut = tools.Chart(Tools.Direct("make it a donut chart")!);
        Assert.StartsWith("Donut chart ", Path.GetFileName(tools.KeepChart(new Step("donut"), donut, new byte[] { 1 })));
        Assert.Equal("donut", tools.LastChart?.Action);

        // A pie chart is saved into Doom's Magic's own folder, so it shows the passing safety check with every provider.
        var cloud = new ReviewContext(Prompt: "Make a pie chart", Provider: Profile.Anthropic);
        var notice = Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("pie", Title: "Sales"), cloud)).Notice;
        Assert.True(notice?.IsTransientBanner);
        Assert.Equal("Drawing chart", Tools.Progress("pie"));
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("pie"), cloud with { Provider = Profile.Tools }));
    }

    static (byte R, byte G, byte B) Hex(string hex)
    {
        DoomsMagic.Hex.TryParse(hex, out var c);
        return (c.R, c.G, c.B);
    }

    static (byte R, byte G, byte B) Pixel((byte[] Rgba, int Width, int Height) image, double x, double y)
    {
        int at = ((int)y * image.Width + (int)x) * 4;
        return (image.Rgba[at], image.Rgba[at + 1], image.Rgba[at + 2]);
    }

    static bool Dark((byte R, byte G, byte B) c) => c.R < 40 && c.G < 50 && c.B < 70;

    static void InEnglish(Action test)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try { test(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }
}
