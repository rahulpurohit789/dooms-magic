using System.Globalization;

namespace DoomsMagic;

// Stages of one launch in milliseconds since Windows created the process, and how long each took after the one before.
sealed class StartupReport
{
    readonly List<(string Stage, double Milliseconds)> marks = new();
    readonly List<string> notes = new();

    public IReadOnlyList<(string Stage, double Milliseconds)> Marks => marks;

    /// Records a stage once. A stage reached again later keeps its first time.
    public void Mark(string stage, double milliseconds)
    {
        if (!marks.Exists(mark => mark.Stage == stage)) marks.Add((stage, milliseconds));
    }

    public double? At(string stage) => marks.Exists(mark => mark.Stage == stage) ? marks.Find(mark => mark.Stage == stage).Milliseconds : null;

    /// A measurement that is not a stage of the launch, such as one speech decode, kept below the stages.
    public void Note(string what, double milliseconds) =>
        notes.Add(string.Create(CultureInfo.InvariantCulture, $"{what,-34} {milliseconds,8:F0} ms"));

    public void Note(string line) => notes.Add(line);

    public string Format()
    {
        var text = new StringBuilder();
        double before = 0;
        foreach (var (stage, at) in marks.OrderBy(mark => mark.Milliseconds))
        {
            text.Append(string.Create(CultureInfo.InvariantCulture, $"{stage,-34} {at,8:F0} ms  +{at - before,7:F0}\n"));
            before = at;
        }
        foreach (string note in notes) text.Append(note).Append('\n');
        return text.ToString();
    }
}
