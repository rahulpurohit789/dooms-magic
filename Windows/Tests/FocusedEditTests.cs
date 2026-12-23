namespace DoomsMagic;

public class FocusedEditTests
{
    [Fact]
    public void TypeRequestsCarryTheirExactText()
    {
        Assert.Equal("hello", FocusedEdit.Parse("type hello")?.Text);
        Assert.Equal("Hello, World", FocusedEdit.Parse("Please type “Hello, World”")?.Text);
        Assert.Equal("a \"b\" c", FocusedEdit.Parse("Can you type \"a \"b\" c\"")?.Text);
        Assert.Equal("x = 1", FocusedEdit.Parse("could you type the following: x = 1")?.Text);
        Assert.Equal("x = 1", FocusedEdit.Parse("Type the following, x = 1")?.Text);
        Assert.Equal("Hello 世界", FocusedEdit.Parse("type the following , “Hello 世界”")?.Text);
        Assert.Equal("the following day works", FocusedEdit.Parse("type the following day works")?.Text);
        Assert.Equal("the following,", FocusedEdit.Parse("type the following,")?.Text);
        Assert.Equal("“open", FocusedEdit.Parse("TYPE “open")?.Text);
        Assert.Null(FocusedEdit.Parse("type "));
        Assert.Null(FocusedEdit.Parse("typewriter sounds"));
        Assert.Null(FocusedEdit.Parse("What type of file is this?"));
        Assert.Null(FocusedEdit.Parse("don't type hello"));
    }

    [Fact]
    public void ReplacementIsBoundToTheReviewedSelection()
    {
        Assert.Equal("Dear team, goodbye there.", FocusedEdit.Replacing("Dear team, hello there.", 11, 5, "goodbye"));
        Assert.Equal("abc", FocusedEdit.Replacing("ac", 1, 0, "b"));
        Assert.Equal("ab", FocusedEdit.Replacing("a", 1, 0, "b"));
        Assert.True(FocusedEdit.Fits("", 0, 0));
        Assert.False(FocusedEdit.Fits("abc", 2, 2));
        Assert.False(FocusedEdit.Fits("abc", -1, 1));
        Assert.Throws<UserIssue>(() => FocusedEdit.Replacing("abc", 4, 0, "d"));
    }

    [Fact]
    public void ReviewNamesTheTextAndTheApp()
    {
        var edit = FocusedEdit.Parse("type Launch at noon")!;
        Assert.Equal("Insert “Launch at noon” in Notepad", edit.Review(0, "Notepad"));
        Assert.Equal("Replace selection with “Launch at noon” in Word", edit.Review(7, "Word"));
    }
}
