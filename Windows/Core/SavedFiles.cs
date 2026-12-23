namespace DoomsMagic;

/// The files Doom's Magic saves, by the kind a person asks for. "Show my files" selects the newest of
/// them in File Explorer, "show my diagrams" the newest diagram, and each kind says plainly when
/// there is none yet.
sealed record SavedFiles(string Name, string Shown, string None, Func<string, bool> Matches)
{
    // What the tools write: chart pictures and notes, diagram and capture pictures, clocks and other
    // vector documents, unsent messages, movie exports and recordings, reports and calendar exports.
    static readonly string[] userFacing =
        { ".png", ".jpg", ".svg", ".txt", ".rtf", ".csv", ".eml", ".mp4", ".avi", ".ics", ".excalidraw", ".glsl" };

    static bool Named(string file, string prefix, params string[] extensions) =>
        Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    static bool Extension(string file, params string[] extensions) =>
        extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    public static readonly SavedFiles Files = new("files", "Here are your files",
        "Create a chart, document, diagram or clock first.", file => Extension(file, userFacing));
    public static readonly SavedFiles Last = Files with { Name = "last file", Shown = "Here is your last file" };
    public static readonly SavedFiles Charts = new("charts", "Here are your charts", "No charts yet. Ask for a chart to start one.",
        file => Named(file, "Bar chart ", ".png") || Named(file, "Pie chart ", ".png") || Named(file, "Donut chart ", ".png"));
    public static readonly SavedFiles Notes = new("notes", "Here are your notes",
        "No notes yet. Say “write a note saying Hello” to start one.",
        file => Extension(file, ".txt", ".rtf", ".csv") && !Named(file, "draft-", ".rtf"));
    public static readonly SavedFiles Diagrams = new("diagrams", "Here are your diagrams",
        "No diagrams yet. Say “draw what we talk about” to start one.", file => Named(file, "Live-Diagram-", ".png", ".excalidraw"));
    public static readonly SavedFiles Clocks = new("clocks", "Here are your clocks",
        "No clocks yet. Say “draw a clock”, then “save the clock”.",
        file => Extension(file, ".svg") && !Named(file, "Portrait-", ".svg") ||
            Path.GetFileName(file).Contains("clock", StringComparison.OrdinalIgnoreCase) && Extension(file, ".png", ".svg"));
    public static readonly SavedFiles Drafts = new("email drafts", "Here are your email drafts",
        "No email drafts yet. After a chart, say “draft the chart for” and an email address.", file => Extension(file, ".eml"));
    public static readonly SavedFiles Movies = new("movie exports", "Here are your movie exports",
        "No movie exports yet. In the movie editor, say “export this as” and a name.", file => Extension(file, ".mp4"));
    public static readonly SavedFiles Captures = new("captures", "Here are your captures",
        "No captures yet. Say “take a screenshot of this chart” to make one.",
        file => Named(file, "Region-Capture-", ".png") || Named(file, "Region-Clip-", ".avi"));

    public static readonly IReadOnlyList<SavedFiles> AllCases =
        new[] { Files, Last, Charts, Notes, Diagrams, Clocks, Drafts, Movies, Captures };

    public override string ToString() => Name;

    // The words after "show my" or "show the" for each kind, as people say them and Whisper writes them.
    static readonly Dictionary<string, SavedFiles> words = new()
    {
        ["files"] = Files, ["charts"] = Charts, ["graphs"] = Charts, ["notes"] = Notes, ["documents"] = Notes,
        ["diagrams"] = Diagrams, ["drawings"] = Diagrams, ["clocks"] = Clocks,
        ["drafts"] = Drafts, ["emails"] = Drafts, ["e-mails"] = Drafts, ["email drafts"] = Drafts, ["e-mail drafts"] = Drafts,
        ["mail drafts"] = Drafts, ["movies"] = Movies, ["exports"] = Movies, ["videos"] = Movies, ["movie exports"] = Movies,
        ["captures"] = Captures, ["screenshots"] = Captures, ["recordings"] = Captures,
        ["last file"] = Last, ["latest file"] = Last, ["newest file"] = Last, ["last saved file"] = Last
    };

    static readonly Regex spoken = new(@"^(?:please )?show (?:(?<whose>my|the|that) )?(?<what>[\p{L} -]+?)(?: in (?:file )?explorer)?$",
        RegexOptions.CultureInvariant);

    /// The kind a request asks to see: "show my files", "show my diagrams", "show that file". The request
    /// is lowercase without closing punctuation.
    public static SavedFiles? Spoken(string request)
    {
        if (request is "show in explorer" or "show in file explorer") return Files;
        if (spoken.Match(request) is not { Success: true } match || !match.Groups["whose"].Success) return null;
        string whose = match.Groups["whose"].Value, what = match.Groups["what"].Value;
        if (whose == "that") return what == "file" ? Last : null;
        return words.GetValueOrDefault(what);
    }

    /// The kind a reveal step names, as Direct writes it into the step's text. A reveal without one shows all files.
    public static SavedFiles Kind(string? name) => AllCases.FirstOrDefault(kind => kind.Name == name) ?? Files;

    /// The newest file of this kind in the folders, by when it was last written, or nothing. The search goes
    /// three folders deep and skips hidden and half-written files.
    public string? Newest(IEnumerable<string> folders)
    {
        string? newest = null;
        var latest = DateTime.MinValue;
        foreach (string file in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(folder => Under(folder, 3)))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith('.') || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || !Matches(file)) continue;
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (written > latest || written == latest && newest != null && string.CompareOrdinal(file, newest) > 0)
                (newest, latest) = (file, written);
        }
        return newest;
    }

    static IEnumerable<string> Under(string folder, int depth)
    {
        string[] files, folders;
        try
        {
            files = Directory.GetFiles(folder);
            folders = depth > 0 ? Directory.GetDirectories(folder) : Array.Empty<string>();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (string file in files) yield return file;
        foreach (string inner in folders)
            if (!Path.GetFileName(inner).StartsWith('.'))
                foreach (string file in Under(inner, depth - 1)) yield return file;
    }
}
