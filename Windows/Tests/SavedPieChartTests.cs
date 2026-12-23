using System;
using System.IO;
using Xunit;

namespace DoomsMagic;

public class SavedPieChartTests
{
    [Fact]
    public void APieChartIsOneOfTheSavedCharts()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "doomsmagic-saved-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            string pie = Path.Combine(scratch, "Pie chart 3f9a.png");
            File.WriteAllText(pie, "");
            File.WriteAllText(Path.Combine(scratch, "Notes 3f9a.txt"), "");
            Assert.Equal(pie, SavedFiles.Charts.Newest(new[] { scratch }));
        }
        finally { Directory.Delete(scratch, true); }
    }
}
