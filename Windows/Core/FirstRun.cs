namespace DoomsMagic;

// The words of the first-run window and when it opens, apart from the window so tests hold them to the code.
static class FirstRun
{
    public const string RemindersOffKey = "microphoneRemindersOff";

    /// Requests that need no model and no key, as the window lists them: what to say or type, and what follows.
    public static readonly IReadOnlyList<(string Request, string? Then)> Examples = new (string, string?)[]
    {
        ("Can you hear me?", null),
        ("Open Calculator", "then “Click 7 in Calculator”"),
        ("Calculate 84 * 36", null),
        ("Write a note saying hello", null)
    };

    /// Every request the examples name, in order, follow-ups included.
    public static IEnumerable<string> Requests =>
        Examples.SelectMany(example => example.Then is { } then && Quoted(then) is { } next
            ? new[] { example.Request, next } : new[] { example.Request });

    static string? Quoted(string text)
    {
        int start = text.IndexOf('“'), end = text.IndexOf('”');
        return start >= 0 && end > start ? text[(start + 1)..end] : null;
    }

    public static string Line((string Request, string? Then) example) =>
        "“" + example.Request + "”" + (example.Then is { } then ? ", " + then : "");

    public const string Title = "Welcome to Doom's Magic";
    public const string Heading = "Doom's Magic is ready";
    public const string Subheading = "Try these now. No model or key needed.";
    public const string HowTo = "Click the two strokes at the top of the screen or press Ctrl+Alt+G, then type. " +
        "To talk, press Ctrl+D or the microphone button and wait for Listening.";
    public const string WindowsHeading = "What Windows allows";
    public const string ModelHeading = "Add a model (optional)";
    public const string ModelNote = "A model adds new charts from a description, summaries and anything that has to see the screen. " +
        "Its key stays in Windows Credential Manager.";
    public const string Again = "Open this again from the tray icon → Permissions.";

    public enum Launch { None, Welcome, Microphone }

    /// What a launch opens first: everything on a fresh profile, later only a microphone Windows keeps switched off,
    /// until it is on or the person asks not to be reminded. Typed requests never wait for either.
    public static Launch AtLaunch(bool finished, bool microphoneSwitchedOff, bool remindersOff) =>
        !finished ? Launch.Welcome : microphoneSwitchedOff && !remindersOff ? Launch.Microphone : Launch.None;
}
