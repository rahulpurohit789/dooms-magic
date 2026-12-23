namespace DoomsMagic;

readonly struct DisplayRequest
{
    public string Prompt { get; }
    public bool Secondary { get; }
    public DisplayTargetPreference Preference { get; }
    public bool HandoffToPrimary { get; }

    static readonly char[] trim = { ' ', ',', '.', '!', '?', ':' };

    public DisplayRequest(string words)
    {
        const string primaryPattern = @"(?i)\b(?:back )?(?:on|onto|to|over on|over to) (?:the |my |this )?(?:primary|main) (?:screen|monitor|display)\b|\bback (?:on|to) this (?:screen|monitor|display)\b";
        var match = Regex.Match(words, primaryPattern, RegexOptions.CultureInvariant);
        if (match.Success)
        {
            Secondary = false;
            Preference = new DisplayTargetPreference.Primary();
            HandoffToPrimary = true;
            Prompt = Without(words, match);
            return;
        }

        const string directionalPattern = @"(?i)\b(?:on|onto|to|over on|over to) (?:the |my )?(left|right|top|upper|above|bottom|lower|below) (?:screen|monitor|display)\b";
        match = Regex.Match(words, directionalPattern, RegexOptions.CultureInvariant);
        if (match.Success)
        {
            string matchedText = match.Value.ToLowerInvariant();
            DisplayDirection direction;
            if (matchedText.Contains("left")) direction = DisplayDirection.Left;
            else if (matchedText.Contains("right")) direction = DisplayDirection.Right;
            else if (matchedText.Contains("top") || matchedText.Contains("upper") || matchedText.Contains("above")) direction = DisplayDirection.Above;
            else direction = DisplayDirection.Below;
            Secondary = true;
            Preference = new DisplayTargetPreference.Direction(direction);
            HandoffToPrimary = false;
            Prompt = Without(words, match);
            return;
        }

        const string secondaryPattern = @"(?i)\b(?:on|onto|to|over on|over to) (?:the |my |your |a )?(other|second|secondary|external|side|spare|extra|adjacent) (?:screen|monitor|display)\b";
        match = Regex.Match(words, secondaryPattern, RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            Prompt = words;
            Secondary = false;
            Preference = new DisplayTargetPreference.AnySecondary();
            HandoffToPrimary = false;
            return;
        }
        Secondary = true;
        Preference = match.Value.ToLowerInvariant().Contains("external")
            ? new DisplayTargetPreference.External() : new DisplayTargetPreference.AnySecondary();
        HandoffToPrimary = false;
        Prompt = Without(words, match);
    }

    static string Without(string words, Match match) =>
        string.Join(" ", new[] { words[..match.Index], words[(match.Index + match.Length)..] }
            .Select(part => part.Trim(trim)).Where(part => part.Length > 0));

    public static DesktopDisplay Other(DesktopDisplay than) =>
        ResolveSecondary(than, null, new DisplayTargetPreference.AnySecondary(), false).Display;

    public static DisplayResolution ResolveSecondary(
        DesktopDisplay than,
        DisplayTopology? topology = null,
        DisplayTargetPreference? preference = null,
        bool allowSingleDisplayFallback = false)
    {
        var activeTopology = topology ?? DisplayTopology.Current();
        return activeTopology.ResolveSecondary(than, preference, allowSingleDisplayFallback);
    }

    static readonly HashSet<string> transferCommands = new()
    {
        "open that", "open it", "open this",
        "show that", "show it", "show this",
        "move that", "move it", "move this",
        "put that", "put it", "put this",
        "send that", "send it", "send this",
        "bring that", "bring it", "bring this"
    };

    public static bool IsTransferCommand(string prompt) =>
        transferCommands.Contains(prompt.ToLowerInvariant().Trim(' ', '.', '!', '?', ','));

    public static Step? Note(string prompt, Step? previous)
    {
        var result = Regex.Match(prompt, @"(?i)^(?:please )?(write|type|append|add)(?: a note(?: saying| that says)?)?[: ]+(.+)\z", RegexOptions.CultureInvariant);
        if (!result.Success) return null;
        string verb = result.Groups[1].Value.ToLowerInvariant();
        string text = result.Groups[2].Value;
        if (verb is "append" or "add")
        {
            if (previous?.Action != "document" || previous.Text == null)
                throw new UserIssue("Write a note on the other screen first.");
            text = previous.Text + "\n" + text;
        }
        return new Step("document", Title: "Notes", Text: text);
    }
}

// A worker draws into its own surface. No input events, activation, clipboard or key window.
sealed partial class SideDesk
{
    public Guid Id { get; } = Guid.NewGuid();
    public DesktopDisplay Display { get; private set; }
    public bool IsOpen { get; private set; }
    public bool DisplayDisconnected { get; private set; }
    public Step? LastContent { get; private set; }
    /// The picture that goes with the content, if any. The Windows half draws it.
    public object? LastImage { get; private set; }
    public DisplayTopologyValidation? LastValidation { get; private set; }
    public PrimaryFocusCheck? LastFocusCheck { get; private set; }

    readonly DisplayTopologyProviding topologyProvider;
    readonly PrimaryFocusProbing focusProbe;
    readonly bool renderPanel;
    CGPoint? destination;
    Action? screenObserver;

    public SideDesk(
        DesktopDisplay display,
        DisplayTopologyProviding? topologyProvider = null,
        PrimaryFocusProbing? focusProbe = null,
        bool renderPanel = true)
    {
        Display = display;
        this.topologyProvider = topologyProvider ?? new SystemDisplayTopologyProvider();
        this.focusProbe = focusProbe ?? new SystemPrimaryFocusProbe();
        this.renderPanel = renderPanel;
    }

    // The window itself belongs to the Windows half. Without it these calls do nothing.
    partial void ScreenMatches(DisplayDescriptor descriptor, ref bool matches);
    partial void Present(Step content, object? image, DisplayDescriptor descriptor);
    partial void OrderOut();

    public void Close()
    {
        StopObservingDisplayChanges();
        OrderOut();
        IsOpen = false;
    }

    public DisplayTopologyValidation ValidateTopology(DesktopDisplay? against = null)
    {
        var validation = topologyProvider.CurrentTopology().ValidateSecondary(Display, against);
        LastValidation = validation;
        if (validation is DisplayTopologyValidation.Disconnected) DisplayDisconnected = true;
        else if (validation.IsValid) DisplayDisconnected = false;
        return validation;
    }

    public void Show(
        Step content,
        object? image = null,
        DesktopDisplay? host = null,
        HumanControlCoordinator? control = null,
        Guid? workerID = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        if (control != null)
        {
            var decision = control.CanAssistantAct(workerID ?? Id, Display.Id, usesSharedInput: false);
            if (decision.Issue is { } issue) throw issue;
        }

        var validation = ValidateTopology(host);
        if (validation is not DisplayTopologyValidation.Valid valid)
            throw validation.Issue ?? new UserIssue("The second display changed. Try again.");
        var descriptor = valid.Descriptor;

        var beforeFocus = focusProbe.FrontmostApp();

        if (renderPanel)
        {
            bool matches = false;
            ScreenMatches(descriptor, ref matches);
            if (!matches) throw new UserIssue("The second display changed. Try again.");
            Present(content, image, descriptor);
        }
        destination = Target(PanelSize(descriptor));

        LastContent = content;
        LastImage = image;
        IsOpen = true;
        DisplayDisconnected = false;

        var afterFocus = focusProbe.FrontmostApp();
        LastFocusCheck = new PrimaryFocusCheck(beforeFocus, afterFocus, Environment.ProcessId);
        control?.RegisterSideDeskWorker(workerID ?? Id, Display.Id);
    }

    public SideDeskTopologyEvent HandleTopologyChange(DisplayTopology topology, DesktopDisplay host)
    {
        var validation = topology.ValidateSecondary(Display, host);
        LastValidation = validation;

        switch (validation)
        {
            case DisplayTopologyValidation.Valid valid:
                DisplayDisconnected = false;
                return new SideDeskTopologyEvent.Unchanged(valid.Descriptor);

            case DisplayTopologyValidation.GeometryChanged:
                if (topology.Descriptor(Display.Id) is { IsMirrored: false } updated &&
                    topology.Descriptor(host.Id) is { } primary &&
                    !updated.Frame.Intersects(primary.Frame))
                {
                    Display = updated.Desktop;
                    DisplayDisconnected = false;
                    if (IsOpen && LastContent is { } content && renderPanel)
                    {
                        bool matches = false;
                        ScreenMatches(updated, ref matches);
                        if (matches) Present(content, LastImage, updated);
                    }
                    return new SideDeskTopologyEvent.Repositioned(updated);
                }
                ClosePanelPreservingContent();
                return new SideDeskTopologyEvent.Invalid(validation, LastContent != null);

            case DisplayTopologyValidation.Disconnected disconnected:
                DisplayDisconnected = true;
                ClosePanelPreservingContent();
                DesktopDisplay? fallback = topology.Classify(host) is DisplayTopologyState.Extended extended
                    ? extended.Secondaries.FirstOrDefault()?.Desktop : null;
                return new SideDeskTopologyEvent.Disconnected(disconnected.ExpectedID, fallback, LastContent != null);

            case DisplayTopologyValidation.Mirrored mirrored:
                ClosePanelPreservingContent();
                return new SideDeskTopologyEvent.BecameMirrored(mirrored.DisplayID, LastContent != null);

            default:
                ClosePanelPreservingContent();
                return new SideDeskTopologyEvent.Invalid(validation, LastContent != null);
        }
    }

    public DisplayHandoffResult Handoff(
        DesktopDisplay to,
        DisplayTopology? topology = null,
        DesktopDisplay? host = null,
        HumanControlCoordinator? control = null,
        Guid? workerID = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        var activeTopology = topology ?? topologyProvider.CurrentTopology();
        var validation = activeTopology.ValidateSecondary(to, host);
        LastValidation = validation;
        if (!validation.IsValid) throw validation.Issue ?? new UserIssue("The destination display is unavailable.");

        uint fromID = Display.Id;
        var beforeFocus = focusProbe.FrontmostApp();
        var preservedContent = LastContent;
        var preservedImage = LastImage;

        ClosePanelPreservingContent();
        Display = to;
        destination = null;
        DisplayDisconnected = false;

        if (preservedContent != null) Show(preservedContent, preservedImage, host, control, workerID, token);

        var afterFocus = focusProbe.FrontmostApp();
        var focusCheck = new PrimaryFocusCheck(beforeFocus, afterFocus, Environment.ProcessId);
        LastFocusCheck = focusCheck;
        return new DisplayHandoffResult(fromID, to.Id, preservedContent?.Title, focusCheck.Preserved, DateTimeOffset.Now);
    }

    public (Step Content, object? Image)? HandoffToPrimary()
    {
        (Step, object?)? payload = LastContent is { } content ? (content, LastImage) : null;
        Close();
        return payload;
    }

    public void ObserveDisplayChanges(DesktopDisplay host, Action<SideDeskTopologyEvent> onChange)
    {
        StopObservingDisplayChanges();
        var weak = new WeakReference<SideDesk>(this);
        Action? observer = null;
        observer = () =>
        {
            if (!weak.TryGetTarget(out var side)) { DisplayTopology.ScreenParametersChanged -= observer; return; }
            onChange(side.HandleTopologyChange(side.topologyProvider.CurrentTopology(), host));
        };
        screenObserver = observer;
        DisplayTopology.ScreenParametersChanged += observer;
    }

    public void StopObservingDisplayChanges()
    {
        if (screenObserver == null) return;
        DisplayTopology.ScreenParametersChanged -= screenObserver;
        screenObserver = null;
    }

    void ClosePanelPreservingContent()
    {
        OrderOut();
        IsOpen = false;
    }

    /// The panel's size in pixels of its display: the same limits at every scale factor.
    static CGSize PanelSize(DisplayDescriptor descriptor)
    {
        var area = descriptor.VisibleFrame;
        return new CGSize(Math.Min(960 * descriptor.Scale, area.Width * 0.82), Math.Min(680 * descriptor.Scale, area.Height * 0.8));
    }

    /// Where the panel sits: centered in the part of the display that is free of the taskbar.
    internal static CGRect PanelFrame(DisplayDescriptor descriptor)
    {
        var area = descriptor.VisibleFrame;
        var size = PanelSize(descriptor);
        return new CGRect(area.MidX - size.Width / 2, area.MidY - size.Height / 2, size.Width, size.Height);
    }

    static CGPoint Target(CGSize size) => new(size.Width - 65, size.Height - 65);
}
