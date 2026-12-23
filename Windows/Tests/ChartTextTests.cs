namespace DoomsMagic;

public class ChartTextTests
{
    public static TheoryData<string, string, string[], double[]> Tables => new()
    {
        { "May\t32\nJune\t45.5", "Selected table", new[] { "May", "June" }, new[] { 32, 45.5 } },
        { "Month\tVisitors\r\nMay\t32\r\nJune\t45\r\n\r\n", "Visitors", new[] { "May", "June" }, new[] { 32d, 45 } },
        { "May, 32\nJune, 45", "Selected table", new[] { "May", "June" }, new[] { 32d, 45 } },
        { "May 32\nJune 45\n", "Selected table", new[] { "May", "June" }, new[] { 32d, 45 } },
        { "  North America   1,200\nEurope 950.5", "Selected table", new[] { "North America", "Europe" }, new[] { 1200, 950.5 } },
        { "Status, Count\nLive, 2\nFixture, 44\nBlocked, 1", "Count", new[] { "Live", "Fixture", "Blocked" }, new[] { 2d, 44, 1 } },
        { "Status Count\nLive 2\nFixture 44", "Status Count", new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Ticket status\nLive 2\nFixture 44", "Ticket status", new[] { "Live", "Fixture" }, new[] { 2d, 44 } },
        { "Live: 45%\nBlocked; 5 %\nOther=50", "Selected table", new[] { "Live", "Blocked", "Other" }, new[] { 45d, 5, 50 } },
        { "Region\tQ1\tQ2\nNorth\t3\t4\nSouth\t5\t6", "Q1", new[] { "North", "South" }, new[] { 3d, 5 } },
        { "Name\tTeam\tScore\nAna\tRed\t7\nBo\tBlue\t9", "Score", new[] { "Ana", "Bo" }, new[] { 7d, 9 } },
        { "Plan,Cost\nBasic,$1,200\nPro,$2,400.50", "Cost", new[] { "Basic", "Pro" }, new[] { 1200, 2400.5 } },
        { "2024 Q1 10\n2024 Q2 12", "Selected table", new[] { "2024 Q1", "2024 Q2" }, new[] { 10d, 12 } },
    };

    [Theory]
    [MemberData(nameof(Tables))]
    public void ASelectedTableBecomesABarChart(string selection, string title, string[] labels, double[] values)
    {
        var step = ChartText.Table(selection);
        Assert.Equal(("bar", title), (step.Action, step.Title));
        Assert.Equal(labels, step.Labels);
        Assert.Equal(values, step.Values);
        Assert.Equal("bar", step.Validate(true).Action);
        Assert.Equal(values, new ChartData(step, null).Values);
    }

    [Theory]
    [InlineData("Hello world\nGoodbye for now", ChartText.NoNumbers)]
    [InlineData("Month\tVisitors\nMay\tmany\nJune\tsome", ChartText.NoNumbers)]
    [InlineData("Month\tVisitors\nMay\t32\nJune\tsome", "“June some” needs a label and a number. Select rows such as “May 32”.")]
    [InlineData("May 32", ChartText.RowCount)]
    [InlineData("Month\tVisitors\nMay\t32", ChartText.RowCount)]
    [InlineData("A 1\nB 2\nC 3\nD 4\nE 5\nF 6\nG 7\nH 8\nI 9", ChartText.RowCount)]
    [InlineData("May 32\nJune\nJuly 18", "“June” needs a label and a number. Select rows such as “May 32”.")]
    [InlineData("32\n45", "“32” needs a label and a number. Select rows such as “May 32”.")]
    [InlineData("\t32\nJune\t45", "“32” needs a label and a number. Select rows such as “May 32”.")]
    [InlineData(" \n\n", "Select some text first.")]
    public void ASelectionThatIsNotATableSaysWhatIsMissing(string selection, string message) =>
        Assert.Equal(message, Assert.Throws<UserIssue>(() => ChartText.Table(selection)).Message);

    [Fact]
    public void NumbersAreReadAsPeopleWriteThem()
    {
        Assert.Equal(1234.5, ChartText.Number("1,234.5"));
        Assert.Equal(45, ChartText.Number(" 45% "));
        Assert.Equal(-3, ChartText.Number("-3"));
        Assert.Equal(20, ChartText.Number("€20"));
        foreach (string text in new[] { "", "12,34", "1.2.3", "four", "1e3", "12a" })
            Assert.Null(ChartText.Number(text));
    }
}
