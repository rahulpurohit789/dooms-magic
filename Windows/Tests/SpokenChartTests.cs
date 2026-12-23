namespace DoomsMagic;

public class SpokenChartTests
{
    const string Demo = "Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.";

    [Fact]
    public void TheDemoSentenceDrawsFiveBarsWithoutAModel()
    {
        var step = Tools.Direct(Demo)!;
        Assert.Equal("bar", step.Action);
        Assert.Null(step.Title);
        Assert.Equal(new[] { "Live", "Fixture", "Partial", "Reference", "Blocked" }, step.Labels);
        Assert.Equal(new[] { 2d, 44, 20, 3, 1 }, step.Values);
        Assert.Equal("bar", step.Validate(true).Action);
        var chart = new ChartData(step, null);
        Assert.Equal(("Overview", 5), (chart.Title, new ChartArt(chart).Bars().Count));
    }

    [Fact]
    public void TheDemoSentenceRunsWithoutAModelAndWithoutAReview() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        Assert.Null(session.Settings);
        session.Submit(Demo, true);
        await session.Current.Settled(desktop.Clock);
        Assert.Null(session.Pending);
        Assert.Equal(new[] { "direct " + session.Current.Title }, desktop.Calls);
        Assert.StartsWith("direct Make a bar chart with Live 2", session.Reply?.Text);
        session.Submit("make a bar chart of last quarter's sales", true);
        Assert.Equal(Session.NeedsModel, session.Status);
    });

    public static TheoryData<string, string, string?, string[], double[]> Requests => new()
    {
        { "Make a bar chart with Live 2, Fixture 44", "bar", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "make a bar chart with live two fixture forty four", "bar", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Make a bar chart with Live: 2; Fixture: 44.", "bar", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Make a pie chart with Live at 2 and Fixture at 44", "pie", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "A pie chart of Live 2 and Fixture 44.", "pie", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Chart Live 2, Fixture 44 as a donut", "donut", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "chart live two and fixture forty-four as a doughnut chart.", "donut", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Make a donut chart titled Test status with Live 2, Fixture 44", "donut", "Test status", new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Make a bar chart called “Tests” with Live 2 and Fixture 44!", "bar", "Tests", new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Draw a bar chart with Live 2, Fixture 44, titled test status", "bar", "Test status", new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Please create a pie chart: apples 3, oranges 5, pears 2", "pie", null, new[] { "Apples", "Oranges", "Pears" }, new[] { 3d, 5, 2 } },
        { "Can you make me a bar graph of North America 1,200 and Europe 950.5", "bar", null, new[] { "North America", "Europe" }, new[] { 1200, 950.5 } },
        { "make a bar chart with Q1 is twelve, Q2 is one hundred and five", "bar", null, new[] { "Q1", "Q2" }, new[] { 12d, 105 } },
        { "make a pie chart with yes 45% and no 55 percent", "pie", null, new[] { "Yes", "No" }, new[] { 45d, 55 } },
        { "make a bar chart with Live 2 Fixture 44 Partial twenty Reference three Blocked one", "bar", null,
            new[] { "Live", "Fixture", "Partial", "Reference", "Blocked" }, new[] { 2d, 44, 20, 3, 1 } },
        { "make a bar chart with Live-2, Fixture-44", "bar", null, new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "make a bar chart with growth two point five and decline one point two five", "bar", null, new[] { "Growth", "Decline" }, new[] { 2.5, 1.25 } },
        { "make a bar chart with sales two thousand five hundred and costs nineteen hundred", "bar", null, new[] { "Sales", "Costs" }, new[] { 2500d, 1900 } },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void SpokenLabelsAndNumbersBecomeAChart(string words, string action, string? title, string[] labels, double[] values)
    {
        var step = Tools.Direct(words);
        Assert.NotNull(step);
        Assert.Equal((action, title), (step!.Action, step.Title));
        Assert.Equal(labels, step.Labels);
        Assert.Equal(values, step.Values);
    }

    [Theory]
    [InlineData("make a bar chart of last quarter's sales")]
    [InlineData("make a bar chart")]
    [InlineData("Make a pie chart of the top 5 products")]
    [InlineData("make a bar chart of sales for 2024")]
    [InlineData("make a bar chart with Live 2")]
    [InlineData("make a bar chart comparing Q1 and Q2 revenue")]
    [InlineData("make a bar chart of 3 cats and 4 dogs")]
    [InlineData("make a bar chart of revenue up 20% in May and 30% in June")]
    [InlineData("make a bar chart with Live 2, Fixture 44 and the rest from my email")]
    [InlineData("make a line chart with Live 2, Fixture 44")]
    [InlineData("tell me about pie charts with 2 slices and 3 colours")]
    [InlineData("Live 2, Fixture 44")]
    [InlineData("make a bar chart with phase one 4, phase two 5")]
    public void RequestsThatAreNotPlainlyLabelsAndNumbersGoToTheModel(string words) => Assert.Null(Tools.Direct(words));

    [Fact]
    public void NumbersSaidInWordsBecomeDigits()
    {
        Assert.Equal("Live 2 Fixture 44", ChartText.Numerals("Live two Fixture forty four"));
        Assert.Equal("21 and 105 and 1900, 2500", ChartText.Numerals("twenty-one and one hundred and five and nineteen hundred, two thousand five hundred"));
        Assert.Equal("four four", ChartText.Numerals("four four"));
        Assert.Equal("twenty twenty", ChartText.Numerals("twenty twenty"));
        Assert.Equal("someone", ChartText.Numerals("someone"));
    }
}
