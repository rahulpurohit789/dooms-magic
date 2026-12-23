namespace DoomsMagic;

/// Which apps have tabs, so the tab commands (close, new, reopen, next and previous tab) go only where they mean
/// something. Ctrl+W in an app without tabs closes its window, and Ctrl+T or Ctrl+Tab do something else again.
static class TabbedApps
{
    // Apps that always open pages or files in tabs, by executable, display name or package.
    static readonly HashSet<string> always = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "microsoftedge", "chrome", "googlechrome", "firefox", "mozillafirefox", "brave", "opera", "vivaldi", "arc",
        "windowsterminal", "wt", "code", "visualstudiocode", "notepad++", "devenv", "visualstudio"
    };

    static readonly string[] packages = { "windowsterminal" };

    static readonly HashSet<string> tabCommands = new(StringComparer.Ordinal)
        { "close tab", "new tab", "reopen tab", "next tab", "previous tab" };

    /// True for a shortcut that only works on tabs.
    public static bool Needs(Shortcut shortcut) => tabCommands.Contains(shortcut.Name);

    /// True for an app known to have tabs. File Explorer and Notepad have them only on some Windows builds, and other
    /// apps are not known, so for those a tab strip in the front window decides.
    public static bool Known(string? name, string? identity)
    {
        static string Key(string? value) => Regex.Replace((value ?? "").Trim(), @"(?i)\.exe$|\s+", "", RegexOptions.CultureInvariant);
        string stem = identity == null ? "" : AppIdentity.Stem(identity);
        return new[] { Key(stem), Key(identity), Key(name) }.Any(key => key.Length > 0 && always.Contains(key)) ||
            packages.Any(part => identity?.Contains(part, StringComparison.OrdinalIgnoreCase) == true);
    }

    /// What the bar says instead of pressing a tab command in an app without tabs.
    public static string NoTabs(string app, Shortcut shortcut) => shortcut.Name switch
    {
        "close tab" => $"{app} has no tabs. Say “close this window” to close it.",
        "new tab" => $"{app} has no tabs. Say “open a new window” to open another window.",
        _ => $"{app} has no tabs."
    };
}
