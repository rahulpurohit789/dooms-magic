using Xunit;

namespace DoomsMagic;

public class SpokenSumTests
{
    [Theory]
    [InlineData("Add 2 and 2.", "2+2")]
    [InlineData("add two and two", "2+2")]
    [InlineData("Open Calculator and add 2 and 2", "2+2")]
    [InlineData("Open the calculator and add 2 and 2.", "2+2")]
    [InlineData("open calculator, add 2 and 2", "2+2")]
    [InlineData("Use Calculator to add 12 to 30", "12+30")]
    [InlineData("add 2 and 2 and 5", "2+2+5")]
    [InlineData("add 2, 3 and 4", "2+3+4")]
    [InlineData("What is 84 times 36?", "84*36")]
    [InlineData("what's 84 x 36", "84*36")]
    [InlineData("Calculate 84 times 36.", "84*36")]
    [InlineData("84 multiplied by 36", "84*36")]
    [InlineData("84 × 36", "84*36")]
    [InlineData("10 divided by 2", "10/2")]
    [InlineData("divide 10 by 2", "10/2")]
    [InlineData("multiply 6 by 7", "6*7")]
    [InlineData("subtract 3 from 10", "10-3")]
    [InlineData("5 plus 3 minus 1", "5+3-1")]
    [InlineData("how much is twenty one plus thirty-four", "21+34")]
    [InlineData("two hundred plus 50", "200+50")]
    [InlineData("add 2 and 2 in calculator", "2+2")]
    public void ASumAsSpokenIsItsExpression(string words, string expression)
    {
        Assert.Equal(expression, SpokenSum.Expression(words));
        Assert.Equal(new Step("calculate", Text: expression), Tools.Direct(words));
    }

    [Theory]
    [InlineData("add to diagram: speech under voice control")]
    [InlineData("add fine ticks")]
    [InlineData("add 2")]
    [InlineData("add 2 and a half")]
    [InlineData("open calculator")]
    [InlineData("open calculator and notepad")]
    [InlineData("set the clock to 10:10")]
    [InlineData("go ten more")]
    [InlineData("turn the volume up by two")]
    [InlineData("zoom in 2 times")]
    [InlineData("click 7 in calculator")]
    [InlineData("click 7 and calculator")]
    [InlineData("what is on my screen")]
    [InlineData("make a bar chart with live 2, fixture 44")]
    [InlineData("2 times")]
    [InlineData("times 3")]
    [InlineData("write a note saying 2 plus 2")]
    [InlineData("type 2 plus 2")]
    [InlineData("12")]
    [InlineData("add 99999999999 and 99999999999 and 99999999999")]
    public void OtherWordsAreNotASum(string words)
    {
        Assert.Null(SpokenSum.Expression(words));
    }

    [Theory]
    [InlineData("84*36")]
    [InlineData("calculate 84 * 36")]
    public void AnExpressionStaysAsItWas(string words) =>
        Assert.Equal(new Step("calculate", Text: "84*36"), Tools.Direct(words));
}

public class SpokenSumRoutingTests
{
    [Theory]
    [InlineData("Open Calculator and add 2 and 2", true)]
    [InlineData("add 2 and 2 in calculator", true)]
    [InlineData("add 2 and 2", false)]
    [InlineData("what is 84 times 36", false)]
    [InlineData("open calculator", false)]
    public void OnlyASumThatNamesTheCalculatorAsksForIt(string words, bool named) =>
        Assert.Equal(named, SpokenSum.NamesCalculator(words));
}
