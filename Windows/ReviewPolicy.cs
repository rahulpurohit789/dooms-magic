using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;

namespace DoomsMagic;

static partial class ReviewPolicy
{
    /// Reviews a click on a control found by name.
    public static ReviewDecision Evaluate(NamedClick namedClick, string? resolvedControlName,
        ReviewContext context) =>
        Evaluate(namedClick.Label, namedClick.App, resolvedControlName, context);
}

/// The review the bar shows before anything consequential: what would happen, where,
/// and two choices. It resolves only on a click, a key or clear words, never on hover.
sealed class ReviewPanel : Border
{
    public ReviewGate Gate { get; }

    readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new(4, 6, 4, 0),
        Foreground = Ink("#9A3B00"), Visibility = Visibility.Collapsed };
    Func<TargetFingerprint?>? currentTarget;
    Guid? watching;
    Guid? shown;

    public ReviewPanel(ReviewGate? gate = null)
    {
        Gate = gate ?? new ReviewGate();
        Visibility = Visibility.Collapsed;
        CornerRadius = new(18);
        Padding = new(18);
        Background = Brushes.White;
        MaxWidth = 500;
        Margin = new(8);
        AutomationProperties.SetName(this, "Review");
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Assertive);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        Gate.Changed += Changed;
        PreviewKeyDown += (_, e) => HandleKey(e);
        PreviewKeyUp += (_, e) => keys.Released(Code(Pressed(e)));
        IsKeyboardFocusWithinChanged += (_, _) => Watch();
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } window || window == hooked) return;
            hooked = window;
            window.Activated += (_, _) => Watch();
            window.Deactivated += (_, _) => Watch();
        };
        watch.Tick += (_, _) => CheckTarget();
    }

    // Keys typed for the app that had the keyboard a moment ago allow nothing; see ReviewKeyGuard.
    readonly ReviewKeyGuard keys = new();
    readonly HashSet<Button> allowing = new();
    Window? hooked;

    /// True while the review has the keyboard, and once it has had it for the whole grace time. The checks read them.
    internal bool HasKeyboard => keys.HasKeyboard;
    internal bool KeyboardSettled => keys.Settled;

    // The review has the keyboard while one of its choices has the focus in the window Windows has in front. The grace
    // time starts when it gets it and again each time it gets it back.
    void Watch()
    {
        var window = Window.GetWindow(this);
        nint handle = window == null ? 0 : new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (Gate.ActiveRequest != null && IsKeyboardFocusWithin && handle != 0 && GetForegroundWindow() == handle) keys.Arrived(KeysDown());
        else keys.Left();
    }

    // The keys down right now, each Alt, Ctrl or Shift counted as one key. Mouse buttons are left out.
    static IEnumerable<int> KeysDown() =>
        Enumerable.Range(0x08, 0xF8).Where(code => code is not (>= 0xA0 and <= 0xA5) && (GetAsyncKeyState(code) & 0x8000) != 0).ToList();

    static Key Pressed(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;

    static int Code(Key key) => key switch
    {
        Key.LeftAlt or Key.RightAlt => 0x12,
        Key.LeftCtrl or Key.RightCtrl => 0x11,
        Key.LeftShift or Key.RightShift => 0x10,
        _ => KeyInterop.VirtualKeyFromKey(key)
    };

    /// The app and control a request is about, such as Mail · “Send”.
    public static string? TargetText(ReviewRequest request)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(request.AppName)) parts.Add(request.AppName);
        if (!string.IsNullOrEmpty(request.TargetFingerprint?.ControlName))
            parts.Add($"“{request.TargetFingerprint.ControlName}”");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// Identifies the window, its process and the control an approval is given for.
    public static TargetFingerprint Fingerprint(Desktop.Target target, Desktop.Landmark? control = null) => new(
        Pid: target.Process,
        AppBundle: AppName(target.Process),
        WindowID: target.Window,
        ControlName: control?.Name,
        ControlFrame: control == null ? null
            : new CGRect(control.Bounds.X, control.Bounds.Y, control.Bounds.Width, control.Bounds.Height));

    static PermissionsCoordinator? permissions;

    /// Describes the target of a step for the policy. A profile's Control setting allows desktop input.
    /// Desktop Control is read live, and so is the automatic approval switch unless the step requires review.
    public static ReviewContext Context(Desktop.Target target, Desktop.Landmark? control, string prompt,
        Profile? profile, bool required = false, bool draftOnly = false)
    {
        permissions ??= new PermissionsCoordinator();
        permissions.Refresh();
        string? app = AppName(target.Process);
        var title = new StringBuilder(256);
        GetWindowText(target.Window, title, title.Capacity);
        var type = new StringBuilder(256);
        GetClassName(target.Window, type, type.Capacity);
        return new ReviewContext(
            Prompt: prompt,
            Provider: profile == null || ReferenceEquals(profile, Profile.Offline) ? ReviewPolicy.Demo : profile.Kind,
            AppName: app,
            BundleIdentifier: app,
            WindowTitle: title.Length == 0 ? null : title.ToString(),
            TargetFingerprint: Fingerprint(target, control),
            AutomaticActionsEnabled: !required && AccessSetup.Automatic(),
            DraftOnly: draftOnly,
            HasAccessibility: permissions.Snapshot.CanControlDesktop,
            HasScreenRecording: permissions.Snapshot.CanCaptureScreen,
            AllowActionsSetting: profile?.Control == true,
            WindowClass: type.Length == 0 ? null : type.ToString()) { PasswordField = PasswordFocused(target.Window, target.Process) };
    }

    /// True when the keyboard focus in a window's app is in a password field: a classic edit control with the
    /// password style, or, while that app is in front, an element UI Automation reports as a password.
    public static bool PasswordFocused(nint window, int process)
    {
        if (window == 0 || process <= 0 || process == Environment.ProcessId) return false;
        uint thread = GetWindowThreadProcessId(window, out _);
        var gui = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (thread != 0 && GetGUIThreadInfo(thread, ref gui) && gui.Focus != 0)
        {
            var type = new StringBuilder(64);
            GetClassName(gui.Focus, type, type.Capacity);
            string kind = type.ToString();
            if ((kind.Equals("Edit", StringComparison.OrdinalIgnoreCase) || kind.Contains(".EDIT.", StringComparison.OrdinalIgnoreCase) ||
                kind.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase)) && (GetWindowLongPtr(gui.Focus, -16) & 0x0020) != 0)
                return true;
        }
        // Never asked of Doom's Magic's own windows, whose elements answer on this thread.
        GetWindowThreadProcessId(GetForegroundWindow(), out int front);
        if (front != process) return false;
        var read = Task.Run(() =>
        {
            try { return AutomationElement.FocusedElement is { } focused && focused.Current.ProcessId == process && focused.Current.IsPassword; }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
        });
        return read.Wait(500) && read.Result;
    }

    /// Shows a request and waits for the decision. While it waits, a target that no longer
    /// matches what currentTarget reads ends the review as invalidated.
    public async Task<ApprovalResolution> Review(ReviewRequest request, Guid? workerID = null,
        Func<TargetFingerprint?>? currentTarget = null, CancellationToken token = default)
    {
        var wait = Gate.RequestApproval(request, workerID, token);
        if (Gate.ActiveRequest?.Id == request.Id)
        {
            watching = request.Id;
            this.currentTarget = currentTarget;
            if (currentTarget != null && request.TargetFingerprint != null) watch.Start();
        }
        try { return await wait; }
        finally
        {
            if (watching == request.Id)
            {
                watch.Stop();
                watching = null;
                this.currentTarget = null;
            }
        }
    }

    /// Decides whether a step may run, asking when the policy says so. Returns when it may run
    /// and throws a UserIssue otherwise. An approval is spent here against the target as it is now.
    /// Apps allowed until Doom's Magic quits are read from, and added to, the approvals given.
    public async Task Confirm(Step step, string? controlName, ReviewContext context,
        Func<TargetFingerprint> fingerprint, Guid? workerID = null, CancellationToken token = default, ApprovalMemory? approvals = null)
    {
        token.ThrowIfCancellationRequested();
        ReviewRequest request;
        if (approvals != null) context = context with { Grants = approvals.Grants };
        if (step.Input)
        {
            if (context.TargetFingerprint == null) context = context with { TargetFingerprint = fingerprint() };
            switch (ReviewPolicy.Evaluate(step, controlName, context))
            {
                case ReviewDecision.Allow: return;
                case ReviewDecision.MissingConsent missing: throw new UserIssue(missing.Message);
                case ReviewDecision.Block block: throw new UserIssue(block.Message);
                case ReviewDecision.RequireReview review: request = review.Request; break;
                default: throw new UserIssue("Review dismissed.");
            }
        }
        else
        {
            if (context.AutomaticActionsEnabled) return;
            string label = ReviewPolicy.Label(step);
            request = new ReviewRequest(ConsequenceCategory.SystemOrExportEffect, "Review action", label, label,
                DataBoundaryNotice.ActionableReview(provider: context.Provider),
                AppName: context.AppName, TargetFingerprint: context.TargetFingerprint ?? fingerprint());
        }
        var resolution = await Review(request, workerID, () => fingerprint(), token);
        token.ThrowIfCancellationRequested();
        if (resolution is ApprovalResolution.Invalidated invalidated) throw new UserIssue(invalidated.Reason);
        if (resolution is not ApprovalResolution.Approved approved) throw new UserIssue("Review dismissed.");
        Gate.Consume(approved.Ticket, fingerprint());
        if (approved.Ticket.ForApp && request.Grant is { } grant) approvals?.Grant(grant);
    }

    public bool Approve(ApprovalSource source = ApprovalSource.ButtonClick) =>
        Gate.ActiveRequest is { } request && Gate.Resolve(request.Id, new ReviewResolutionInput.ExplicitApprove(source));

    /// Allows this step and the same kind of action in the same app until Doom's Magic quits, where the review offers it.
    public bool ApproveForApp(ApprovalSource source = ApprovalSource.ButtonClick) =>
        Gate.ActiveRequest is { } request && Gate.Resolve(request.Id, new ReviewResolutionInput.ExplicitApprove(source, ForApp: true));

    public bool Decline() =>
        Gate.ActiveRequest is { } request && Gate.Resolve(request.Id, new ReviewResolutionInput.Deny());

    public bool DenyReview() =>
        Gate.ActiveRequest is { } request && Gate.Resolve(request.Id, new ReviewResolutionInput.Cancel());

    /// Words heard while a review is open. Only clear approval, denial or cancellation resolves it.
    public bool Hear(string utterance) =>
        Gate.ActiveRequest is { } request && Gate.Resolve(request.Id, new ReviewResolutionInput.SpokenUtterance(utterance));

    /// Alt+A allows once, Alt+U allows the app until Doom's Magic quits, Alt+D declines and Esc cancels while a review is open.
    /// Enter or Space press the focused choice. Keys that would allow wait for the grace time and are dropped before it;
    /// declining and cancelling never wait.
    public bool HandleKey(KeyEventArgs e)
    {
        var key = Pressed(e);
        // A key reaching the review means it has the keyboard, even before Windows has said so.
        if (Gate.ActiveRequest != null && !keys.HasKeyboard) keys.Arrived(KeysDown());
        if (!e.IsRepeat) keys.Pressed(Code(key));
        bool handled = HandleKey(key, Keyboard.Modifiers, e.IsRepeat);
        if (!handled && key is Key.Enter or Key.Space && Gate.ActiveRequest != null && Keyboard.FocusedElement is Button focused &&
            allowing.Contains(focused) && !keys.MayAllow(ReviewInputKind.Key, e.IsRepeat, Code(key)))
            handled = true;
        if (handled) e.Handled = true;
        return handled;
    }

    internal bool HandleKey(Key key, ModifierKeys modifiers, bool repeat = false)
    {
        if (Gate.ActiveRequest == null) return false;
        if (key == Key.Escape && modifiers == ModifierKeys.None) return DenyReview();
        if (key == Key.D && modifiers == ModifierKeys.Alt) return Decline();
        if (key is Key.A or Key.U && modifiers == ModifierKeys.Alt)
        {
            // Dropped, and the review stays as it is.
            if (!keys.MayAllow(ReviewInputKind.Key, repeat, 0x12, Code(key))) return true;
            return key == Key.A ? Approve(ApprovalSource.KeyboardShortcut) : ApproveForApp(ApprovalSource.KeyboardShortcut);
        }
        return false;
    }

    void Changed()
    {
        if (Dispatcher.CheckAccess()) Render();
        else Dispatcher.BeginInvoke(Render);
    }

    void Render()
    {
        var request = Gate.ActiveRequest;
        if (request == null)
        {
            shown = null;
            Child = null;
            Visibility = Visibility.Collapsed;
            keys.Left();
            return;
        }
        note.Text = Gate.StatusNote ?? "";
        note.Visibility = Gate.StatusNote == null ? Visibility.Collapsed : Visibility.Visible;
        if (shown == request.Id) return;
        shown = request.Id;
        // A new review waits its own grace time, whatever the one before had.
        keys.Left();
        allowing.Clear();

        TextBlock Line(string text, double size, string color, FontWeight weight) => new()
            { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, Foreground = Ink(color),
              FontWeight = weight, Margin = new(4, 1, 4, 1) };

        var panel = new StackPanel();
        panel.Children.Add(Line(request.Title, 16, "#171A20", FontWeights.SemiBold));
        if (TargetText(request) is { } target) panel.Children.Add(Line(target, 14, "#171A20", FontWeights.Normal));
        panel.Children.Add(Line(request.Summary, 14, "#171A20", FontWeights.Normal));
        if (request.ActionLabel != request.Summary)
            panel.Children.Add(Line(request.ActionLabel, 14, "#171A20", FontWeights.Normal));
        if (request.Scope != null) panel.Children.Add(Line(request.Scope, 13, "#171A20", FontWeights.Normal));
        panel.Children.Add(Line(request.DataBoundary.LocalRetentionNote, 12, "#566678", FontWeights.Normal));
        if (request.ShortcutHint != null) panel.Children.Add(Line(request.ShortcutHint, 12, "#566678", FontWeights.Normal));
        if (note.Parent is Panel previous) previous.Children.Remove(note);
        panel.Children.Add(note);

        // Decline comes first so that it takes the keyboard focus.
        var buttons = new List<UIElement>();
        Button? decline = null;
        foreach (var option in request.Options.OrderBy(option => option is ReviewOption.AllowForApp ? 3 :
            option is ReviewOption.ApproveOnce ? 2 : option is ReviewOption.Dismiss ? 0 : 1))
        {
            Button button = option switch
            {
                ReviewOption.ApproveOnce => Choice("Allow once", 'A', () => Approve()),
                ReviewOption.AllowForApp => Choice("Allow for this app until I quit", 'U', () => ApproveForApp()),
                ReviewOption.Dismiss => decline = Choice("Decline", 'D', () => Decline()),
                ReviewOption.UseNarrowerScope narrower => Choice(narrower.Label, null, () => Gate.Resolve(request.Id,
                    new ReviewResolutionInput.SelectNarrowerOption(narrower.Label))),
                _ => Choice(option.Title, null, () => { })
            };
            buttons.Add(button);
            if (option is ReviewOption.ApproveOnce or ReviewOption.AllowForApp or ReviewOption.UseNarrowerScope) allowing.Add(button);
        }
        // The choices wrap onto a second line on a narrow bar rather than being cut off.
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 8, 0, 0) };
        foreach (var button in buttons) row.Children.Add(button);
        panel.Children.Add(row);

        AutomationProperties.SetHelpText(this, request.Title + ". " + request.Summary + (request.Scope == null ? "" : " " + request.Scope));
        Child = panel;
        Visibility = Visibility.Visible;
        BringIntoView();
        // A stray Enter must never allow anything, so the safe choice gets the focus.
        safe = decline;
        if (decline != null && Window.GetWindow(this)?.IsActive == true)
            Dispatcher.BeginInvoke(() => { if (shown == request.Id) decline.Focus(); Watch(); }, DispatcherPriority.Input);
    }
    Button? safe;

    /// Puts the keyboard on Decline once the review's window has it, so a key meant for another app allows nothing.
    internal void FocusSafeChoice()
    {
        if (Gate.ActiveRequest != null && shown == Gate.ActiveRequest.Id && !IsKeyboardFocusWithin) safe?.Focus();
        Watch();
    }

    Button Choice(string text, char? access, Action action)
    {
        var button = Btn(text, action);
        if (access is char key)
        {
            // WPF fires an access key on a bare letter while focus sits on a button, so a stray "a"
            // would approve. Allowing has no access key of its own: only HandleKey's Alt+A or Alt+U approves.
            if (key is not ('A' or 'U')) button.Content = new AccessText { Text = "_" + text };
            AutomationProperties.SetAccessKey(button, "Alt+" + key);
        }
        button.Focusable = true;
        button.IsTabStop = true;
        AutomationProperties.SetName(button, text);
        // The pointer passing over a choice is reported and never resolves anything.
        button.MouseEnter += (_, _) =>
        {
            if (Gate.ActiveRequest is { } request) Gate.Resolve(request.Id, new ReviewResolutionInput.PointerHover());
        };
        return button;
    }

    void CheckTarget()
    {
        if (Gate.ActiveRequest?.Id != watching || currentTarget == null) return;
        TargetFingerprint? now;
        try { now = currentTarget(); }
        catch (Exception) { now = new TargetFingerprint(-1); }
        if (now != null) Gate.InvalidateIfTargetChanged(now);
    }

    static string? AppName(int process)
    {
        try
        {
            using var found = Process.GetProcessById(process);
            return found.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder text, int count);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint window, int index);

    struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
}

#if DEBUG
static class ReviewChecks
{
    internal static async Task<ApprovalResolution?> Within(Task<ApprovalResolution> wait)
    {
        var done = await Task.WhenAny(wait, Task.Delay(5000));
        return done == wait ? await wait : null;
    }

    internal static string Words(DependencyObject root)
    {
        var words = new StringBuilder();
        void Visit(object node)
        {
            if (node is TextBlock text) words.Append(text.Text).Append('\n');
            if (node is AccessText access) words.Append(access.Text).Append('\n');
            if (node is DependencyObject parent)
                foreach (object child in LogicalTreeHelper.GetChildren(parent)) Visit(child);
        }
        Visit(root);
        return words.ToString();
    }

    internal static Button Choice(DependencyObject root, string name)
    {
        Button? found = null;
        void Visit(object node)
        {
            if (node is Button button && AutomationProperties.GetName(button) == name) found = button;
            if (node is DependencyObject parent)
                foreach (object child in LogicalTreeHelper.GetChildren(parent)) Visit(child);
        }
        Visit(root);
        return found ?? throw new Exception("The review has no " + name + " choice.");
    }

    // A refusal comes back at once. A review opened instead would wait for ever, so it is cancelled and reported.
    static async Task<string> Refusal(ReviewPanel panel, Task step)
    {
        if (await Task.WhenAny(step, Task.Delay(5000)) != step)
        {
            panel.Gate.CancelPending();
            throw new Exception("A review was opened instead of a refusal");
        }
        try { await step; }
        catch (UserIssue issue) { return issue.Message; }
        return "";
    }

    static string Rejected(Action action)
    {
        try { action(); }
        catch (UserIssue issue) { return issue.Message; }
        return "";
    }

    // Saves a picture of the panel beside the check report, at twice its size.
    internal static void Save(FrameworkElement view, string name)
    {
        view.UpdateLayout();
        int width = (int)Math.Ceiling(view.ActualWidth * 2), height = (int)Math.Ceiling(view.ActualHeight * 2);
        if (width <= 0 || height <= 0) throw new Exception("The review has no size to draw.");
        var picture = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
        // Drawn from the view's own corner, so its margin and alignment in the window do not cut it off.
        var drawn = new DrawingVisual();
        using (var context = drawn.RenderOpen())
            context.DrawRectangle(new VisualBrush(view) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, view.ActualWidth, view.ActualHeight));
        picture.Render(drawn);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));
        string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder, name));
        png.Save(file);
    }

    [Check]
    static async Task ApprovalIsForOneUseOnOneTarget()
    {
        var send = Btn("Send", () => { });
        var mail = new Window { Title = "Compose - Skydive", Content = send, Width = 320, Height = 160, Left = 80, Top = 80,
            ShowActivated = false };
        var other = new Window { Title = "Notes", Content = Btn("Send", () => { }), Width = 320, Height = 160, Left = 440,
            Top = 80, ShowActivated = false };
        var panel = new ReviewPanel();
        var host = new Window { Content = panel, Width = 560, Height = 360, Left = 80, Top = 280, ShowActivated = false };
        mail.Show();
        other.Show();
        host.Show();
        try
        {
            await Task.Delay(200);
            Desktop.Target Read(Window window)
            {
                nint handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                return Desktop.Target.Read(handle, Forms.Screen.FromHandle(handle).Bounds, 0);
            }
            var control = new Desktop.Landmark("Send", "Button", "", Environment.ProcessId,
                new Rect(send.PointToScreen(new Point(0, 0)), send.RenderSize));
            var target = Read(mail);
            Window live = mail;
            TargetFingerprint Now() => ReviewPanel.Fingerprint(Read(live), control);
            var profile = new Profile { Model = "vision", Control = true };
            var context = ReviewPanel.Context(target, control, "Press Send", profile) with
                { Recipient = "andrew@example.com", AutomaticActionsEnabled = true, HasAccessibility = true };
            var live0 = ReviewPanel.Context(target, control, "Press Send", profile);
            var required = ReviewPanel.Context(target, control, "Press Send", profile, required: true);
            Checks.Check(live0.AutomaticActionsEnabled == AccessSetup.Automatic() && !required.AutomaticActionsEnabled &&
                live0.HasAccessibility == new PermissionsCoordinator().Snapshot.CanControlDesktop,
                "A review context reads Desktop Control and the automatic switch as they are now");
            Checks.Check(context.WindowTitle == "Compose - Skydive" && context.TargetFingerprint == Now() &&
                context.TargetFingerprint!.WindowID == target.Window && context.TargetFingerprint.Pid == Environment.ProcessId,
                "A review context names the live window, process and control");

            var click = new Step("click", X: .4, Y: .5, Message: "Send");
            ReviewRequest Request() => ((ReviewDecision.RequireReview)ReviewPolicy.Evaluate(click, control.Name, context)).Request;
            var named = ReviewPolicy.Evaluate(NamedClick.Parse("Click Send in Mail")!, "Send", context);
            Checks.Check(named is ReviewDecision.RequireReview { Request.Category: var category } &&
                category == ConsequenceCategory.OutboundSend,
                "A named click on Send needs review even when actions run automatically");

            // Approve with the button.
            var request = Request();
            var wait = panel.Review(request, null, () => Now());
            await Task.Delay(100);
            string words = Words(panel);
            var allow = Choice(panel, "Allow once");
            var decline = Choice(panel, "Decline");
            Checks.Check(panel.IsVisible && words.Contains("Review send to andrew@example.com") &&
                words.Contains("Recipient: andrew@example.com") && words.Contains(context.AppName + " · “Send”"),
                "The review shows its title, summary, target app and control");
            Checks.Check(allow.Focusable && allow.IsTabStop && decline.Focusable && decline.IsTabStop &&
                AutomationProperties.GetAccessKey(allow) == "Alt+A" && AutomationProperties.GetAccessKey(decline) == "Alt+D",
                "Allow once and Decline are reachable from the keyboard");
            Save(panel, "review-panel-send.png");
            allow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            bool heard = panel.Hear("uh yeah maybe");
            Checks.Check(!heard && !wait.IsCompleted && panel.Gate.StatusNote != null && Words(panel).Contains("ambiguous"),
                "Hovering and vague spoken assent approve nothing");
            allow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var approved = await Within(wait) as ApprovalResolution.Approved;
            Checks.Check(approved?.Ticket.Source == ApprovalSource.ButtonClick && panel.Gate.ActiveRequest == null &&
                !panel.IsVisible, "Allow once resolves the review once and closes it");
            panel.Gate.Consume(approved!.Ticket, Now());
            Checks.Check(panel.Gate.IsConsumed(request.Id) &&
                Rejected(() => panel.Gate.Consume(approved.Ticket, Now())).Contains("already spent"),
                "A second use of the same approval fails");

            // Approve from the keyboard, then find the target changed.
            wait = panel.Review(Request(), null, () => Now());
            // WPF fires an access key on a bare letter while a button has focus, so Allow once must not have one.
            var allowNow = Choice(panel, "Allow once");
            var source = PresentationSource.FromVisual(panel);
            bool bare = allowNow.Content is AccessText || (source != null && AccessKeyManager.IsKeyRegistered(source, "A"));
            Checks.Check(!bare && Choice(panel, "Decline").Content is AccessText && AutomationProperties.GetAccessKey(allowNow) == "Alt+A",
                "Allow once has no access key a bare A could fire, and still names Alt+A for UI Automation");
            // The review takes the keyboard. Alt+A allows only once it has had it for the grace time; before, it is dropped.
            LiveDesktopDriver.Foreground(new System.Windows.Interop.WindowInteropHelper(host).Handle);
            Choice(panel, "Decline").Focus();
            await Checks.Until(() => panel.HasKeyboard);
            Checks.Check(panel.HasKeyboard && !panel.KeyboardSettled && panel.HandleKey(Key.A, ModifierKeys.Alt) && !wait.IsCompleted,
                "Alt+A right after the review gets the keyboard is dropped and allows nothing");
            await Checks.Until(() => panel.KeyboardSettled, 3000);
            Checks.Check(!panel.HandleKey(Key.A, ModifierKeys.None) && !wait.IsCompleted &&
                panel.HandleKey(Key.A, ModifierKeys.Alt), "Only the full shortcut approves");
            approved = await Within(wait) as ApprovalResolution.Approved;
            Checks.Check(approved?.Ticket.Source == ApprovalSource.KeyboardShortcut, "Alt+A approves once from the keyboard");
            live = other;
            Checks.Check(Rejected(() => panel.Gate.Consume(approved!.Ticket, Now())).Contains("changed after approval") &&
                Rejected(() => panel.Gate.Consume(approved!.Ticket, ReviewPanel.Fingerprint(target, control))).Contains("already spent"),
                "A changed target voids the approval for good");

            // The target changes while the review is still open.
            live = mail;
            wait = panel.Review(Request(), null, () => Now());
            await Task.Delay(100);
            live = other;
            Checks.Check(await Within(wait) is ApprovalResolution.Invalidated && !panel.IsVisible,
                "A target that changes during review ends the review");

            // An ordinary named click asks once when actions do not run automatically.
            live = mail;
            var save = control with { Name = "Save" };
            var manual = ReviewPanel.Context(target, save, "Click Save in Notepad", profile, required: true) with
                { HasAccessibility = true };
            var plain = ((ReviewDecision.RequireReview)ReviewPolicy.Evaluate(
                NamedClick.Parse("Click Save in Notepad")!, save.Name, manual)).Request;
            wait = panel.Review(plain, null, () => ReviewPanel.Fingerprint(Read(live), save));
            await Task.Delay(100);
            Checks.Check(panel.IsVisible && Words(panel).Contains("Approve action once") &&
                Words(panel).Contains("Click “Save” in " + manual.AppName) && !plain.RequiresExplicitAffirmation,
                "A named control click shows what would be clicked and where");
            Save(panel, "review-panel-click.png");
            Checks.Check(panel.Hear("okay") && await Within(wait) is ApprovalResolution.Approved { Ticket.Source: ApprovalSource.ExplicitSpeech },
                "Plain assent is enough for an ordinary click");

            // Decline, Esc and a cancelled task.
            live = mail;
            wait = panel.Review(Request(), null, () => Now());
            Choice(panel, "Decline").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Checks.Check(await Within(wait) is ApprovalResolution.Denied, "Decline denies the review");
            wait = panel.Review(Request(), null, () => Now());
            Checks.Check(panel.HandleKey(Key.Escape, ModifierKeys.None) && await Within(wait) is ApprovalResolution.Cancelled,
                "Esc cancels the review");
            using (var stop = new CancellationTokenSource())
            {
                wait = panel.Review(Request(), null, () => Now(), stop.Token);
                stop.Cancel();
                Checks.Check(await Within(wait) is ApprovalResolution.Cancelled && panel.Gate.ActiveRequest == null,
                    "Cancelling the task cancels its review");
            }

            // The whole decision for one step, as the desktop asks for it.
            var confirm = panel.Confirm(click, control.Name, context, Now);
            await Task.Delay(50);
            panel.Approve();
            await Task.WhenAny(confirm, Task.Delay(5000));
            Checks.Check(confirm.IsCompletedSuccessfully, "An approved step may run");
            string blocked = await Refusal(panel, panel.Confirm(click, control.Name, context with { DraftOnly = true }, Now));
            Checks.Check(blocked.Contains("draft-only") && panel.Gate.ActiveRequest == null,
                "A draft-only request blocks the send without asking");
            string missing = await Refusal(panel, panel.Confirm(click, control.Name, context with { AllowActionsSetting = false }, Now));
            Checks.Check(missing == ConsentRequirement.InAppActionsDisabled.Guidance,
                "Missing consent is reported as such, not as a review");
            confirm = panel.Confirm(click, control.Name, context, Now);
            await Task.Delay(50);
            live = other;
            await Task.WhenAny(confirm, Task.Delay(5000));
            Checks.Check(confirm.IsFaulted && confirm.Exception!.InnerException is UserIssue { Message: var reason } &&
                reason.Contains("changed"), "A step whose target changed does not run");
        }
        finally
        {
            panel.Gate.CancelPending();
            host.Close();
            other.Close();
            mail.Close();
        }
    }
}

/// Where the review line asks and where it does not, on a real desktop.
static class ReviewLineChecks
{
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool ShowWindow(nint window, int command);

    static Desktop.Target Read(nint handle) => Desktop.Target.Read(handle, Forms.Screen.FromHandle(handle).Bounds, 0);
    static nint Handle(Window window) => new System.Windows.Interop.WindowInteropHelper(window).Handle;

    // The buttons a screen reader reaches in the window that holds a view, by the names it reads, in order.
    static List<string> Spoken(FrameworkElement root)
    {
        var names = new List<string>();
        void Visit(System.Windows.Automation.Peers.AutomationPeer peer)
        {
            if (peer.GetAutomationControlType() == System.Windows.Automation.Peers.AutomationControlType.Button && peer.IsKeyboardFocusable())
                names.Add(peer.GetName());
            foreach (var child in peer.GetChildren() ?? new()) Visit(child);
        }
        Visit((Window.GetWindow(root) is { } window ? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(window) : null)
            ?? new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(root));
        return names;
    }

    // A step that opens a review instead of finishing is reported and its review cancelled.
    static async Task<bool> Finishes(ReviewPanel panel, Task step)
    {
        if (await Task.WhenAny(step, Task.Delay(3000)) == step) return step.IsCompletedSuccessfully;
        panel.Gate.CancelPending();
        return false;
    }

    // A window of another process that holds the focus in a password box, as a sign-in form does.
    static Process? PasswordFixture()
    {
        const string script = "Add-Type -AssemblyName System.Windows.Forms;" +
            "$f=New-Object Windows.Forms.Form;$f.Text='Doom's Magic Password Fixture';$f.Width=420;$f.Height=200;$f.TopMost=$true;" +
            "$f.StartPosition='Manual';$f.Left=60;$f.Top=60;" +
            "$t=New-Object Windows.Forms.TextBox;$t.UseSystemPasswordChar=$true;$t.Left=30;$t.Top=40;$t.Width=300;" +
            "$f.Controls.Add($t);$f.Add_Shown({$f.Activate();[void]$t.Focus()});[void]$f.ShowDialog()";
        try
        {
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var part in new[] { "-NoProfile", "-STA", "-Command", script }) info.ArgumentList.Add(part);
            return Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowExW(nint parent, nint after, string? type, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint window, StringBuilder text, int count);

    // The app's main window, or else a console window whose title contains the words given.
    static async Task<nint> WindowOf(Process? app, string? consoleTitle = null, int milliseconds = 15000)
    {
        nint window = 0;
        if (app == null) return 0;
        await Checks.Until(() =>
        {
            app.Refresh();
            window = app.HasExited ? 0 : app.MainWindowHandle;
            for (nint next = 0; window == 0 && consoleTitle != null && (next = FindWindowExW(0, next, "ConsoleWindowClass", null)) != 0;)
            {
                var title = new StringBuilder(256);
                GetWindowText(next, title, title.Capacity);
                if (title.ToString().Contains(consoleTitle, StringComparison.OrdinalIgnoreCase)) window = next;
            }
            return window != 0;
        }, milliseconds);
        return window;
    }

    [Check]
    static async Task AllowingAnAppUntilQuitCoversTheSameKindOnlyThere()
    {
        var details = Btn("Details", () => { });
        var app = new Window { Title = "Grant fixture", Content = details, Width = 320, Height = 160, Left = 80, Top = 80, ShowActivated = false };
        var panel = new ReviewPanel();
        var host = new Window { Content = panel, Width = 640, Height = 440, Left = 80, Top = 280, ShowActivated = false };
        var started = new List<Process>();
        app.Show();
        host.Show();
        try
        {
            await Task.Delay(200);
            var control = new Desktop.Landmark("Details", "Button", "", Environment.ProcessId,
                new Rect(details.PointToScreen(new Point(0, 0)), details.RenderSize));
            TargetFingerprint Now() => ReviewPanel.Fingerprint(Read(Handle(app)), control);
            var profile = new Profile { Model = "vision", Control = true, ScreenContext = true };
            // A step a model chose in the app the request named, with automatic actions off.
            var context = ReviewPanel.Context(Read(Handle(app)), control, "In Doom's Magic, open the details", profile, required: true) with
                { HasAccessibility = true, NamedApp = true, Chooser = Chooser.Model };
            var memory = new ApprovalMemory();
            var click = new Step("click", X: .3, Y: .3, Message: "Details");

            var first = panel.Confirm(click, control.Name, context, Now, approvals: memory);
            await Task.Delay(150);
            string words = ReviewChecks.Words(panel);
            var once = ReviewChecks.Choice(panel, "Allow once");
            var forApp = ReviewChecks.Choice(panel, "Allow for this app until I quit");
            var decline = ReviewChecks.Choice(panel, "Decline");
            Checks.Check(panel.IsVisible && words.Contains("Asks because a model chose this step.") && words.Contains(context.AppName + " · “Details”"),
                "A model's step in a named app asks once and says why");
            Checks.Check(new[] { decline, once, forApp }.All(button => button.Focusable && button.IsTabStop) &&
                AutomationProperties.GetAccessKey(forApp) == "Alt+U" && AutomationProperties.GetAccessKey(once) == "Alt+A" &&
                forApp.Content is not AccessText && !panel.HandleKey(Key.U, ModifierKeys.None) && !first.IsCompleted,
                "Allow once, Allow for this app until I quit and Decline are keyboard stops, and only Alt+U allows the app");
            var spoken = Spoken(panel);
            Checks.Check(spoken.SequenceEqual(new[] { "Decline", "Allow once", "Allow for this app until I quit" }),
                "A screen reader reaches the three choices in this order: " + string.Join(", ", spoken));
            ReviewChecks.Save(panel, "review-panel-allow-for-app.png");
            host.Width = 380;
            host.UpdateLayout();
            Checks.Check(new[] { decline, once, forApp }.All(button => button.ActualWidth > 0 &&
                button.TranslatePoint(new Point(button.ActualWidth, 0), panel).X <= panel.ActualWidth + .5),
                "On a narrow bar the three choices wrap instead of being cut off");
            host.Width = 640;
            forApp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Checks.Check(await Finishes(panel, first) && memory.Apps.Count == 1 && memory.Apps[0].Name == context.AppName && !panel.IsVisible,
                "Allow for this app until I quit allows the step and lists the app");

            var second = panel.Confirm(click, control.Name, context, Now, approvals: memory);
            Checks.Check(await Finishes(panel, second) && panel.Gate.ActiveRequest == null,
                "A second step of the same kind in the same app runs without a review");

            var risky = panel.Confirm(click with { Message = "Delete" }, "Delete", context, Now, approvals: memory);
            await Task.Delay(150);
            Checks.Check(panel.IsVisible && ReviewChecks.Words(panel).Contains("Asks every time: it can delete or discard something.") &&
                panel.Gate.ActiveRequest?.Options.Contains(new ReviewOption.AllowForApp()) == false,
                "A step that could delete still asks in the allowed app, with no choice to allow it for longer");
            ReviewChecks.Choice(panel, "Decline").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.WhenAny(risky, Task.Delay(3000));
            Checks.Check(risky.IsFaulted, "Declining stops that step");

            if (await ActionExecutionChecks.OpenNotepad(started) is var (_, window))
            {
                var notepad = ReviewPanel.Context(Read(window), null, "In Notepad, write the list", profile, required: true) with
                    { HasAccessibility = true, NamedApp = true, Chooser = Chooser.Model };
                var other = panel.Confirm(new Step("click", X: .5, Y: .5), null, notepad, () => ReviewPanel.Fingerprint(Read(window)), approvals: memory);
                await Task.Delay(150);
                Checks.Check(panel.Gate.ActiveRequest?.AppName == notepad.AppName &&
                    panel.Gate.ActiveRequest?.Options.Contains(new ReviewOption.AllowForApp()) == true,
                    "The same kind of step in another app asks again");
                panel.HandleKey(Key.Escape, ModifierKeys.None);
                await Task.WhenAny(other, Task.Delay(3000));
                Checks.Check(other.IsFaulted, "Cancelling the review in the other app sends nothing");
            }
            else Checks.Skip("No classic Notepad opened a window in front for the other app");
        }
        finally
        {
            panel.Gate.CancelPending();
            host.Close();
            app.Close();
            ActionExecutionChecks.CloseNotepads(started);
        }
    }

    [Check]
    static async Task ASpelledOutClickRunsWithoutAReviewAndStopsWhenTheWindowChanges()
    {
        var started = new List<Process>();
        var bar = new Bar(new());
        var pace = ActionPace.Current;
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, window))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.FromHandle(window).Bounds;
            bool asked = false;
            session.Changed += () => asked |= session.Pending != null;
            session.Submit("Click File in Notepad");
            await Checks.Until(() => !session.Running, 15000);
            if (session.Reply == null && session.Status.StartsWith("Couldn’t identify"))
            {
                Checks.Skip("No single File control was found in Notepad: " + session.Status);
                return;
            }
            Checks.Check(!asked && session.Reply?.Text.StartsWith("Pressed File") == true,
                "A click that names the control and the app runs without a review (" + (session.Reply?.Text ?? session.Status) + ")");

            // The slow pace waits after the decision and before the press; the window goes away in that wait.
            ActionPace.Current = ActionPace.Guided;
            SetForegroundWindow(window);
            await Task.Delay(400);
            session.Submit("Click File in Notepad");
            var worker = session.Current;
            await Checks.Until(() => worker.Flight != null || !session.Running, 15000);
            ShowWindow(window, 6);
            await Checks.Until(() => !session.Running, 15000);
            Checks.Check(!asked && worker.Error == "The target window changed. Try again.",
                "The same click stops with the usual message when the window changed before the press (" + (worker.Error ?? worker.Result?.Text) + ")");
        }
        finally
        {
            ActionPace.Current = pace;
            bar.Dispose();
            ActionExecutionChecks.CloseNotepads(started);
        }
    }

    [Check]
    static async Task APasswordBoxAndAConsoleAlwaysAsk()
    {
        var profile = new Profile { Model = "vision", Control = true, ScreenContext = true };
        // Spelled out, in the app named, in a request already allowed, in an app allowed until quit: still asks.
        ReviewContext Allowed(ReviewContext context) => context with
        {
            HasAccessibility = true, Chooser = Chooser.Person, NamedApp = true, RequestApproved = true,
            Grants = new[] { new AppGrant(context.BundleIdentifier ?? "", context.AppName ?? "", ActionEffect.ChangesContent) }
        };
        string? Scope(ReviewDecision decision) => (decision as ReviewDecision.RequireReview)?.Request is { } request &&
            !request.Options.Contains(new ReviewOption.AllowForApp()) ? request.Scope : null;

        using (var form = PasswordFixture())
        {
            try
            {
                nint window = await WindowOf(form);
                if (window == 0) Checks.Skip("No password fixture window from another process opened here");
                else
                {
                    SetForegroundWindow(window);
                    await Task.Delay(800);
                    var context = Allowed(ReviewPanel.Context(Read(window), null, "Type the code in the fixture", profile, required: true));
                    Checks.Check(context.PasswordField, "The password box of another app is seen as one");
                    string? scope = Scope(ReviewPolicy.Evaluate(new Step("type", Text: "hunter2"), context));
                    Checks.Check(scope == "Asks every time: it is a password field.", "Typing into a password box always asks (" + scope + ")");
                }
            }
            finally { try { if (form is { HasExited: false }) form.Kill(true); } catch (InvalidOperationException) { } }
        }

        var info = new ProcessStartInfo("cmd.exe", "/k title Doom's Magic Console Check") { UseShellExecute = false, CreateNoWindow = false };
        using var console = Process.Start(info);
        try
        {
            nint window = await WindowOf(console, "Doom's Magic Console Check");
            if (window == 0)
            {
                Checks.Skip("No console window opened here");
                return;
            }
            var context = Allowed(ReviewPanel.Context(Read(window), null, "Type dir in the console", profile, required: true));
            Checks.Check(ReviewLine.AppKindOf(context.AppName, context.BundleIdentifier, context.WindowClass, context.WindowTitle) == AppKind.Terminal,
                $"A console window is known as a terminal ({context.AppName}, {context.WindowClass})");
            foreach (var step in new[] { new Step("type", Text: "dir"), new Step("key", Text: "return"), new Step("click", X: .5, Y: .5) })
            {
                string? scope = Scope(ReviewPolicy.Evaluate(step, context));
                Checks.Check(scope == "Asks every time: it goes into a terminal.", $"A {step.Action} in a console always asks ({scope})");
            }
        }
        finally { try { if (console is { HasExited: false }) console.Kill(true); } catch (InvalidOperationException) { } }
    }
}
#endif
