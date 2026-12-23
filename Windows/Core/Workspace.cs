namespace DoomsMagic;

/// One window on the desktop. The Mac calls this WindowState, a name WPF already uses.
/// The id is the window handle. Two states are the same window in the same place whatever
/// the title says, so a retitled window still matches.
sealed record AppWindowState(int Pid, nint Id, CGRect Bounds, string Title = "")
{
    public bool Equals(AppWindowState? other) =>
        other != null && Pid == other.Pid && Id == other.Id && Bounds == other.Bounds;

    public override int GetHashCode() => HashCode.Combine(Pid, Id, Bounds);
}

/// What is in front and which windows are visible, read once and compared later.
sealed partial class Workspace
{
    public int Front { get; }
    public string FrontName { get; }
    public string? FrontBundle { get; }
    public IReadOnlyList<AppWindowState> Windows { get; }
    public string Summary { get; }
    /// The window in front this was read for, or zero when not known. It gets the keyboard back after a review.
    public nint Window { get; init; }

    public Workspace(int front, string frontName, string? frontBundle, IReadOnlyList<AppWindowState> windows,
        string summary = "")
    {
        Front = front;
        FrontName = frontName;
        FrontBundle = frontBundle;
        Windows = windows;
        Summary = summary.Length == 0
            ? $"Front app: {frontName} ({AppIdentity.Label(frontBundle)}). Visible windows: {windows.Count}."
            : summary;
    }

    public IReadOnlyList<AppWindowState> VisibleWindows(int pid, double minimumSize = 40) =>
        Windows.Where(w => w.Pid == pid && w.Bounds.Width >= minimumSize && w.Bounds.Height >= minimumSize).ToList();

    public AppWindowState? PrimaryWindow(int pid, double minimumSize = 40) =>
        VisibleWindows(pid, minimumSize).FirstOrDefault() ?? Windows.FirstOrDefault(w => w.Pid == pid);

    public bool IsFrontmost(string bundle) =>
        FrontBundle != null && string.Equals(FrontBundle, bundle, StringComparison.OrdinalIgnoreCase);

    public bool Matches(Workspace other, Step step, CGRect bounds)
    {
        if (Front != other.Front || FrontBundle != other.FrontBundle || Front <= 0 || Front == Environment.ProcessId)
            return false;
        AppWindowState? Target(IReadOnlyList<AppWindowState> list)
        {
            if (step.Action is "type" or "key" || step.X == null)
                return list.FirstOrDefault(w => w.Pid == Front);
            var global = new CGPoint(Math.Min(bounds.Width - 1, (step.X ?? 0) * bounds.Width) + bounds.MinX,
                Math.Min(bounds.Height - 1, (step.Y ?? 0) * bounds.Height) + bounds.MinY);
            return list.FirstOrDefault(w => w.Bounds.Contains(global));
        }
        var window = Target(Windows);
        return window != null && window.Pid == Front && window == Target(other.Windows);
    }

    /// The text the model reads about the desktop. Fractions are of the display, from top left.
    public static string Describe(string frontName, string? frontBundle, IReadOnlyList<AppWindowState> windows,
        IReadOnlyDictionary<int, string> names, CGRect bounds)
    {
        var stack = new List<string>();
        foreach (var window in windows.Take(12))
        {
            if (!names.TryGetValue(window.Pid, out var name) || bounds.Width <= 0 || bounds.Height <= 0) continue;
            var rect = window.Bounds.Intersection(bounds);
            if (rect.IsNull) continue;
            string titleTag = "";
            if (window.Title.Length > 0)
            {
                string clean = window.Title.Replace("\"", "'");
                titleTag = $" \"{(clean.Length > 40 ? clean[..40] : clean)}\"";
            }
            stack.Add(name + titleTag + FormattableString.Invariant(
                $" [{(rect.MinX - bounds.MinX) / bounds.Width:F3},{(rect.MinY - bounds.MinY) / bounds.Height:F3},{rect.Width / bounds.Width:F3},{rect.Height / bounds.Height:F3}]"));
        }
        var running = names.Values.Distinct().OrderBy(name => name, StringComparer.Ordinal).Take(40);
        return $"Front app: {frontName} ({AppIdentity.Label(frontBundle)}). Visible windows front to back [x,y,w,h]: " +
            $"[{string.Join(", ", stack)}]. Running apps: [{string.Join(", ", running)}].";
    }
}

/// An app to bring to the front: its name, its identity and what to launch.
sealed partial record AppTarget(string Name, string Bundle, Uri? Url = null)
{
    public AppTarget(AppEntry entry) : this(entry.Name, entry.Bundle, entry.Url) { }

    public static AppTarget? Resolve(string prompt) => ResolveResult(prompt).Target;

    public static AppResolution ResolveResult(string prompt, AppCatalog? catalog = null) =>
        (catalog ?? AppCatalog.Live).Resolve(prompt);

    /// The app a prompt names, nothing when the prompt is not an app request, and a
    /// UserIssue when it names an app that is missing or not specific enough.
    public static AppTarget? ResolveOrFail(string prompt, AppCatalog? catalog = null)
    {
        var resolution = (catalog ?? AppCatalog.Live).Resolve(prompt);
        switch (resolution)
        {
            case AppResolution.Resolved resolved:
                return resolved.App;
            case AppResolution.Ambiguous or AppResolution.Missing:
                if (resolution.FailureIssue is { } issue) throw issue;
                return null;
            default:
                return null;
        }
    }

    public Task<AppLaunchOutcome> OpenWithOutcome(CGRect bounds, WorkspaceDriver driver, string? prompt = null,
        AppLaunchPolicy? policy = null, AppLaunchCoordinator? coordinator = null, CancellationToken token = default) =>
        (coordinator ?? new AppLaunchCoordinator()).Open(this, bounds, prompt, policy, driver, token);
}
