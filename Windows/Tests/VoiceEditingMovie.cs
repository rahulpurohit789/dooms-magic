namespace DoomsMagic;

/// The movie tests of the Mac VoiceEditing suite. The voice tests live with the voice sources.
public class VoiceEditingMovie
{
    [Fact]
    public void TestRelativeEditsRespectContextAndBounds()
    {
        var state = new Movie();
        Assert.Null(Edit.Parse("Go ten more.", null));
        foreach (string words in new[] { "Zoom in a little.", "Go 10 more." })
        {
            var edit = Edit.Parse(words, state.Last);
            Assert.NotNull(edit);
            state = state.Apply(edit!, 11);
        }
        Assert.Equal(125, state.Zoom);
        Assert.Throws<UserIssue>(() => state.Apply(Edit.Adjust(Adjustment.Zoom, 500, true), 11));
        Assert.Equal(125, state.Zoom);
        Assert.Equal(Edit.Undo, Edit.Parse("Actually, go back.", state.Last));
        Assert.Null(Edit.Parse("Don't raise the volume by two.", state.Last));
    }

    [Fact]
    public void TestSeekAndTrim()
    {
        var state = new Movie();
        var edit = Edit.Parse("Put the playhead at 1 minute and 40 seconds.", null);
        Assert.NotNull(edit);
        state = state.Apply(edit!, 120);
        state = state.Apply(Edit.Cut, 120);
        Assert.Equal(100, state.Start);
        Assert.Throws<UserIssue>(() => state.Apply(Edit.Seek(99), 120));
        Assert.Throws<UserIssue>(() => state.Apply(Edit.Seek(120), 120));
    }
}
