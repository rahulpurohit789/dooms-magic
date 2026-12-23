namespace DoomsMagic;

/// How much a desktop action can change. The review that runs before each action may use it; an action
/// whose risk is not known is always asked about.
enum ActionRisk { Ask, Harmless, ChangesContent, CanLoseWork }

/// Who chose a desktop action: the person's own words, through the exact commands that need no model, or a model.
enum ActionSource { Model, Words }

/// One keyboard shortcut or window command from the fixed list Doom's Magic may send to the app in front.
/// Nothing outside this list is ever pressed: no other key combination and nothing with the Windows key.
/// A shortcut with no modifier whose key the model contract already names, such as Enter, travels as a key step.
sealed record Shortcut(string Name, string Keys, string Purpose, ActionRisk Risk, string Key = "",
    KeyModifiers Modifiers = KeyModifiers.None, int Wheel = 0, string Window = "")
{
    public static readonly IReadOnlyList<Shortcut> All = new Shortcut[]
    {
        new("close tab", "Ctrl+W", "close this tab", ActionRisk.CanLoseWork, "w", KeyModifiers.Ctrl),
        new("new tab", "Ctrl+T", "open a new tab", ActionRisk.Harmless, "t", KeyModifiers.Ctrl),
        new("new window", "Ctrl+N", "open a new window", ActionRisk.Harmless, "n", KeyModifiers.Ctrl),
        new("reopen tab", "Ctrl+Shift+T", "reopen the last closed tab", ActionRisk.Harmless, "t", KeyModifiers.Ctrl | KeyModifiers.Shift),
        new("next tab", "Ctrl+Tab", "go to the next tab", ActionRisk.Harmless, "tab", KeyModifiers.Ctrl),
        new("previous tab", "Ctrl+Shift+Tab", "go to the previous tab", ActionRisk.Harmless, "tab", KeyModifiers.Ctrl | KeyModifiers.Shift),
        new("back", "Alt+Left", "go back", ActionRisk.Harmless, "left", KeyModifiers.Alt),
        new("forward", "Alt+Right", "go forward", ActionRisk.Harmless, "right", KeyModifiers.Alt),
        new("refresh", "F5", "refresh the page", ActionRisk.Harmless, "f5"),
        new("copy", "Ctrl+C", "copy the selection", ActionRisk.Harmless, "c", KeyModifiers.Ctrl),
        new("paste", "Ctrl+V", "paste", ActionRisk.ChangesContent, "v", KeyModifiers.Ctrl),
        new("cut", "Ctrl+X", "cut the selection", ActionRisk.CanLoseWork, "x", KeyModifiers.Ctrl),
        new("select all", "Ctrl+A", "select everything", ActionRisk.Harmless, "a", KeyModifiers.Ctrl),
        new("undo", "Ctrl+Z", "undo the last change", ActionRisk.CanLoseWork, "z", KeyModifiers.Ctrl),
        new("redo", "Ctrl+Y", "redo the last change", ActionRisk.CanLoseWork, "y", KeyModifiers.Ctrl),
        new("save", "Ctrl+S", "save", ActionRisk.ChangesContent, "s", KeyModifiers.Ctrl),
        new("find", "Ctrl+F", "open Find", ActionRisk.Harmless, "f", KeyModifiers.Ctrl),
        // Ctrl+= is the Ctrl+Plus key on the main keyboard.
        new("zoom in", "Ctrl+Plus", "zoom in", ActionRisk.Harmless, "equal", KeyModifiers.Ctrl),
        new("zoom out", "Ctrl+Minus", "zoom out", ActionRisk.Harmless, "minus", KeyModifiers.Ctrl),
        new("close window", "Alt+F4", "close this window", ActionRisk.CanLoseWork, "f4", KeyModifiers.Alt),
        new("page up", "Page Up", "scroll up one page", ActionRisk.Harmless, "pageup"),
        new("page down", "Page Down", "scroll down one page", ActionRisk.Harmless, "pagedown"),
        new("top", "Ctrl+Home", "go to the top", ActionRisk.Harmless, "home", KeyModifiers.Ctrl),
        new("bottom", "Ctrl+End", "go to the bottom", ActionRisk.Harmless, "end", KeyModifiers.Ctrl),
        new("new line", "Shift+Enter", "start a new line", ActionRisk.ChangesContent, "return", KeyModifiers.Shift),
        new("delete word", "Ctrl+Backspace", "delete the previous word", ActionRisk.CanLoseWork, "backspace", KeyModifiers.Ctrl),
        new("enter", "Enter", "", ActionRisk.ChangesContent, "return"),
        new("escape", "Esc", "", ActionRisk.Harmless, "escape"),
        new("tab", "Tab", "", ActionRisk.Harmless, "tab"),
        new("backspace", "Backspace", "", ActionRisk.ChangesContent, "delete"),
        new("scroll down", "", "scroll down", ActionRisk.Harmless, Wheel: -360),
        new("scroll up", "", "scroll up", ActionRisk.Harmless, Wheel: 360),
        new("minimize window", "", "minimize", ActionRisk.Harmless, Window: "minimize"),
        new("maximize window", "", "maximize", ActionRisk.Harmless, Window: "maximize")
    };

    /// The part of every model contract that offers these actions. They need no screenshot, and each one waits for review.
    public const string Contract = """
    To act in the app the user is using, return one action; the user approves each one first:
    Keys: {"action":"shortcut","text":"close tab"} with text one of close tab, new tab, new window, reopen tab, next tab, previous tab, back, forward, refresh, copy, paste, cut, select all, undo, redo, save, find, zoom in, zoom out, close window, minimize window, maximize window, scroll up, scroll down, page up, page down, top, bottom, enter, escape, tab, backspace, new line, delete word.
    Type into the focused field: {"action":"type","text":"hello"}. Click a button or menu by its visible name: {"action":"click","text":"Save"}. Open or switch to an app: {"action":"open","text":"Notepad"}.
    Return the action instead of explaining how to do it.
    """;

    /// The chord as the review policy reads key chords, such as "ctrl+w", or nothing for a wheel or window command.
    public string? Chord => Key.Length == 0 ? null : string.Join("+", new[] { (KeyModifiers.Ctrl, "ctrl"), (KeyModifiers.Alt, "alt"),
        (KeyModifiers.Shift, "shift") }.Where(part => Modifiers.HasFlag(part.Item1)).Select(part => part.Item2).Append(Key));

    /// A key the step contract already has a name for, sent as a key step so every rule for keys still applies.
    public bool IsKey => Modifiers == KeyModifiers.None && Step.Keys.ContainsKey(Key);

    static string Spaced(string text) => Regex.Replace(text.Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' '), @"\s+", " ");

    // Chords as models write them: "Ctrl+W", "control + w", "ctrl+plus".
    static string Chorded(string text) => Regex.Replace(text.Trim().ToLowerInvariant(), @"\s*\+\s*", "+")
        .Replace("control+", "ctrl+").Replace("ctl+", "ctrl+").Replace("+plus", "+equal").Replace("+=", "+equal").Replace("+-", "+minus")
        .Replace("enter", "return").Replace("esc", "escape").Replace("escapeape", "escape").Replace("left arrow", "left").Replace("right arrow", "right");

    /// The shortcut a name or a chord means, or nothing when it is not on the list.
    public static Shortcut? Find(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string name = Spaced(text);
        if (All.FirstOrDefault(item => item.Name == name) is { } named) return named;
        string chord = Chorded(text);
        return All.FirstOrDefault(item => item.Chord != null && SameChord(item.Chord, chord));
    }

    static bool SameChord(string a, string b)
    {
        static HashSet<string> Parts(string chord) => chord.Split('+', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        return Parts(a).SetEquals(Parts(b)) && a.Split('+')[^1] == b.Split('+')[^1];
    }

    /// The listed plain key a key step presses, such as Enter for "return".
    public static Shortcut? ForKey(string? key) => All.FirstOrDefault(item => item.IsKey && item.Key == key);

    /// The step this shortcut is sent as.
    public Step AsStep(ActionSource source = ActionSource.Model) =>
        (IsKey ? new Step("key", Text: Key) : new Step("shortcut", Text: Name)) with { Source = source };

    /// The sentence a person approves, naming the keys and the app they go to.
    public string Review(string? app)
    {
        string where = string.IsNullOrEmpty(app) ? "" : " in " + app;
        if (Window.Length > 0) return string.IsNullOrEmpty(app) ? $"{Capital(Purpose)} this window" : $"{Capital(Purpose)} the {app} window";
        if (Wheel != 0) return $"Scroll {(Wheel < 0 ? "down" : "up")} {Math.Abs(Wheel) / 120} notches{where}";
        return Purpose.Length == 0 ? $"Press {Keys}{where}" : $"Press {Keys}{where} to {Purpose}";
    }

    /// What happened, once the input went out.
    public string Done(string app)
    {
        if (Window.Length > 0) return (Window == "minimize" ? "Minimized " : "Maximized ") + app;
        if (Wheel != 0) return $"Scrolled {(Wheel < 0 ? "down" : "up")} in {app}";
        return $"Pressed {Keys} in {app}";
    }

    static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // The exact phrasings that run without a model. Anything else goes to the model as before.
    static readonly Dictionary<string, string> phrases = Phrases();

    static Dictionary<string, string> Phrases()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string name, params string[] words) { foreach (string word in words) map[word] = name; }
        Add("close tab", "close this tab", "close the tab", "close tab", "close the current tab", "close current tab");
        Add("new tab", "open a new tab", "open new tab", "new tab", "open a tab");
        Add("new window", "open a new window", "open new window", "new window");
        Add("reopen tab", "reopen closed tab", "reopen the closed tab", "reopen the last tab", "reopen last tab", "reopen the tab",
            "reopen tab", "reopen the last closed tab");
        Add("next tab", "next tab", "go to the next tab", "switch to the next tab");
        Add("previous tab", "previous tab", "go to the previous tab", "switch to the previous tab");
        Add("back", "go back", "go back a page", "go to the previous page");
        Add("forward", "go forward", "go forward a page");
        Add("refresh", "refresh", "refresh the page", "refresh this page", "refresh page", "reload", "reload the page", "reload this page");
        Add("scroll down", "scroll down", "scroll down a bit");
        Add("scroll up", "scroll up", "scroll up a bit");
        Add("page down", "page down");
        Add("page up", "page up");
        Add("top", "scroll to the top", "scroll to top", "go to the top", "go to top");
        Add("bottom", "scroll to the bottom", "scroll to bottom", "go to the bottom", "go to bottom");
        Add("enter", "press enter", "hit enter", "press return", "hit return");
        Add("escape", "press escape", "press esc", "hit escape", "hit esc");
        Add("tab", "press tab", "hit tab");
        Add("backspace", "press backspace", "hit backspace");
        Add("close window", "close this window", "close the window", "close window", "close the current window");
        Add("minimize window", "minimize this window", "minimize the window", "minimize window", "minimise this window", "minimise the window");
        Add("maximize window", "maximize this window", "maximize the window", "maximize window", "maximise this window", "maximise the window");
        Add("copy", "copy", "copy that", "copy this", "copy it", "copy the selection");
        Add("paste", "paste", "paste that", "paste it", "paste here");
        Add("cut", "cut", "cut that", "cut this", "cut it");
        Add("select all", "select all", "select everything");
        Add("undo", "undo", "undo that");
        Add("redo", "redo", "redo that");
        Add("save", "save", "save this", "save it", "save the file", "save the document", "save file");
        Add("new line", "new line", "start a new line", "add a new line", "insert a new line");
        Add("delete word", "delete the last word", "delete last word", "delete the previous word", "delete previous word");
        return map;
    }

    /// The shortcut an exact spoken or typed command asks for, as a step chosen by the person's words, or nothing.
    public static Step? Parse(string prompt)
    {
        string words = Spaced(Regex.Replace(prompt, @"[.!?,;:“”""]+", " "));
        foreach (string prefix in new[] { "please ", "can you ", "could you ", "would you ", "now " })
            if (words.StartsWith(prefix, StringComparison.Ordinal)) words = words[prefix.Length..];
        if (words.EndsWith(" please", StringComparison.Ordinal)) words = words[..^7];
        return phrases.TryGetValue(words, out string? name) ? Find(name)!.AsStep(ActionSource.Words) : null;
    }

    /// True for the actions every model may return without a screenshot: a listed shortcut or key, typing into the
    /// focused field, a click on a control named by its visible label, and opening an app.
    public static bool Plain(Step step)
    {
        if (step.Control != null || step.X != null || step.Y != null) return false;
        return step.Action switch
        {
            "shortcut" => Find(step.Text) != null,
            "key" => Step.Keys.ContainsKey(step.Text),
            "type" => step.Text is { Length: > 0 and <= 240 } && !Step.HasControlCharacters(step.Text),
            "click" or "open" => step.Text is { Length: > 0 and <= 80 } && !Step.HasControlCharacters(step.Text),
            _ => false
        };
    }

    /// How much an action can change, for the review. Clicks depend on the control and are asked about.
    public static ActionRisk RiskOf(Step step) => step.Action switch
    {
        "shortcut" => Find(step.Text)?.Risk ?? ActionRisk.Ask,
        "key" => ForKey(step.Text)?.Risk ?? ActionRisk.Ask,
        "type" => ActionRisk.ChangesContent,
        "scroll" or "open" => ActionRisk.Harmless,
        _ => ActionRisk.Ask
    };

    static readonly Regex desktop = new(@"^(?:(?:please|can you|could you|would you|now)\s+)*(?:(?:double[- ]?|right[- ]?)?click|tap|press|hit|type|scroll|" +
        @"close (?:this|the|that|my|all|every|other)?\s*(?:\w+\s+)?(?:tab|tabs|window|windows)|(?:open|switch to) (?:a |the )?(?:new |next |previous |last )?(?:tab|window)|" +
        @"reopen|refresh|reload|minimi[sz]e|maximi[sz]e|restore the window|go (?:back|forward)|undo|redo|select (?:all|everything|the)|" +
        @"(?:copy|paste|cut)(?:\z|\s+(?:that|this|it|the|here|into|to)\b)|save (?:this|it|the|my)\b|save\z|drag|zoom (?:in|out)|" +
        @"move (?:the|my) (?:mouse|pointer|cursor)|fill (?:in|out)|check the box|uncheck|switch tabs?|" +
        // Opening, closing or switching to anything, and the media keys.
        @"(?:open|launch|close|quit|exit|switch to|bring up|delete|rename) (?!source\b)\w+|(?:un)?mute|play|pause|turn (?:the )?(?:volume|sound) (?:up|down)|" +
        @"turn (?:up|down) the (?:volume|sound))\b", RegexOptions.CultureInvariant);

    /// True when a request plainly asks for input on the desktop rather than for an answer.
    public static bool NeedsDesktop(string prompt) => desktop.IsMatch(Spaced(prompt));
}
