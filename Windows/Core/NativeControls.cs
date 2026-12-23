namespace DoomsMagic;

/// A request to click one named control, optionally in a named app.
sealed record NamedClick(string Label, string? App)
{
    /// A click on one label. A label with “and” in it reads as two requests, as in “click Save and close the window”.
    public static NamedClick? Parse(string prompt) => Parse(prompt, joined: false);

    /// The same words with “and” allowed in the label, as in “click Find and Replace”. They are a click
    /// only when one control has that label.
    public static NamedClick? Literal(string prompt) => Parse(prompt, joined: true);

    static NamedClick? Parse(string prompt, bool joined)
    {
        var match = Regex.Match(prompt,
            @"^(?:(?:please|can you|could you) )?click (?:on )?(?:the )?(.+?)(?: button)?(?: in (.+?))?[.!?]*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        string raw = match.Groups[1].Value;
        if (new System.Globalization.StringInfo(raw).LengthInTextElements > 80 ||
            !joined && raw.ToLowerInvariant().Contains(" and ")) return null;
        string label = raw.Trim('"', '“', '”', ' ');
        if (label.Length == 0) return null;
        return new(label, match.Groups[2].Success ? match.Groups[2].Value : null);
    }

    static readonly Regex heardIn = new(
        @"^(?<head>(?:(?:please|can you|could you) )?(?:click|press|tap|point to|where is|find|locate|show me|highlight)\b.*[^\s,]),? (?:and the|and|an|inn|on) (?<app>[^,]+?)[.!?]*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// Speech recognition often hears “in Calculator” as “and Calculator”, “an”, “inn”, “on” or “and the”.
    /// The request as it reads with “in” and the words after the last of them, which are the app only
    /// when they name one. A request that already says “in” is left as it is.
    public static (string Request, string App)? HeardIn(string prompt)
    {
        if (heardIn.Match(prompt.Trim()) is not { Success: true } match ||
            match.Groups["head"].Value.Contains(" in ", StringComparison.OrdinalIgnoreCase)) return null;
        string app = match.Groups["app"].Value.Trim();
        return app.Length == 0 ? null : (match.Groups["head"].Value + " in " + app, app);
    }
}

// The platform-neutral half. The Windows half holds the UI Automation element.
sealed partial class NativeControl
{
    // Calculator names its digit keys in English even when a label is numeric.
    public static string? Digit(string label)
    {
        string[] names = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine" };
        int index = Array.IndexOf(names, label.ToLowerInvariant());
        if (index >= 0) return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (label.Length != 1 || !char.IsDigit(label[0])) return null;
        int digit = (int)char.GetNumericValue(label[0]);
        return digit < 0 ? null : digit.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// One top-level window, front to back, as seen while Doom's Magic has the keyboard. Only an
    /// ordinary window can be the app a request is about: not a tool window, an owned window, or
    /// one that cannot be seen or clicked.
    internal readonly record struct WindowCandidate(nint Window, int Pid, bool Ordinary, bool Topmost);

    /// The app most recently in front, or else the first ordinary window behind Doom's Magic's own.
    /// A window that stays on top of everything, such as picture-in-picture or meeting controls,
    /// counts only when nothing else is there.
    internal static (nint Window, int Pid) PickFront(WindowCandidate? recent, IEnumerable<WindowCandidate> zOrder)
    {
        if (recent is { Ordinary: true } last) return (last.Window, last.Pid);
        WindowCandidate? onTop = null;
        foreach (var candidate in zOrder)
        {
            if (!candidate.Ordinary) continue;
            if (!candidate.Topmost) return (candidate.Window, candidate.Pid);
            onTop ??= candidate;
        }
        return onTop is { } chosen ? (chosen.Window, chosen.Pid) : (0, -1);
    }

    public static string? ControlName(string? title, string? description, string? attributed, string? calculatorID)
    {
        if (calculatorID != null && Digit(calculatorID) is string number) return number;
        return new[] { title, description, attributed }
            .Where(value => value != null).Select(value => value!.Trim())
            .FirstOrDefault(value => value.Length > 0);
    }
}
