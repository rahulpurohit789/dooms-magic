namespace DoomsMagic;

/// An insertion is bound to the exact editable selection visible before review.
/// Never fall back to sending keystrokes when the selection is unavailable.
sealed partial record FocusedEdit(string Text)
{
    /// What the person reads when no field in front takes typed text.
    public const string NoField = "Place the caret in an editable document or text field, then try again.";

    /// The text a "type …" request asks for, or nothing when the request is something else.
    public static FocusedEdit? Parse(string prompt)
    {
        // A speech recognizer writes a comma where a typed lead-in has the colon. Without either,
        // "the following" stays part of the text, as in "type the following day works".
        var prefix = Regex.Match(prompt, @"^(?:(?:please|can you|could you) )?type (?:the following(?:: |\s*,\s*(?=\S)))?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!prefix.Success) return null;
        string value = prompt[prefix.Length..];
        if (value.Length == 0) return null;
        if (value.Length >= 2 && (value[0] == '“' && value[^1] == '”' || value[0] == '"' && value[^1] == '"'))
            return new FocusedEdit(value[1..^1]);
        return new FocusedEdit(value);
    }

    /// True when a selection of this location and length fits inside the value.
    public static bool Fits(string value, int location, int length) =>
        location >= 0 && length >= 0 && location <= value.Length && length <= value.Length - location;

    /// The value a field must hold once the selection has been replaced.
    public static string Replacing(string value, int location, int length, string text) =>
        Fits(value, location, length) ? value[..location] + text + value[(location + length)..]
            : throw new UserIssue("The selection changed. Check the document and try again.");

    /// The sentence a person approves before anything is typed.
    public string Review(int selectionLength, string app) =>
        $"{(selectionLength == 0 ? "Insert" : "Replace selection with")} “{Text}” in {app}";
}
