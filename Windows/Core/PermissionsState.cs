namespace DoomsMagic;

// Windows has no single consent dialog. Each kind below is one real gate between Doom's Magic
// and the desktop: it has a status, a fix and a recheck.
sealed class PermissionKind
{
    public static readonly PermissionKind ScreenRecording = new("screenRecording");
    public static readonly PermissionKind Accessibility = new("accessibility");
    public static readonly PermissionKind Microphone = new("microphone");
    public static readonly PermissionKind SpeechRecognition = new("speechRecognition");
    /// Windows only: whether Ctrl+Alt+G reaches Doom's Magic from other apps.
    public static readonly PermissionKind Shortcut = new("shortcut");

    public static readonly IReadOnlyList<PermissionKind> AllCases =
        new[] { ScreenRecording, Accessibility, Microphone, SpeechRecognition, Shortcut };

    public string RawValue { get; }
    PermissionKind(string rawValue) => RawValue = rawValue;

    public string Id => RawValue;
    public override string ToString() => RawValue;

    public string Title =>
        this == ScreenRecording ? "Screen Capture" :
        this == Accessibility ? "Desktop Control" :
        this == Microphone ? "Microphone" :
        this == SpeechRecognition ? "Speech Recognition" : "Global Shortcut";

    public string Detail =>
        this == ScreenRecording ? "See the active window and share screenshots with models using screen context." :
        this == Accessibility ? "Click controls, scroll and type inside other apps. Separate from screen visibility." :
        this == Microphone ? "Optional for voice commands. Skip to use typed prompts." :
        this == SpeechRecognition ? "Optional on-device Whisper transcription for spoken commands." :
        "Optional. Ctrl+Alt+G shows or folds Doom's Magic from any app. The tray icon works without it.";

    /// A Segoe MDL2 Assets glyph.
    public string Icon =>
        this == ScreenRecording ? "" :
        this == Accessibility ? "" :
        this == Microphone ? "" :
        this == SpeechRecognition ? "" : "";

    /// The page of Windows Settings nearest to this gate, or "runtime" for Doom's Magic's runtime folder.
    public string SettingsPane =>
        this == ScreenRecording ? "display" :
        this == Accessibility ? "easeofaccess" :
        this == Microphone ? "privacy-microphone" :
        this == SpeechRecognition ? "runtime" : "keyboard";

    public bool IsOptionalForTyping => this == Microphone || this == SpeechRecognition || this == Shortcut;

    /// On Windows the app is revealed to run it as administrator or to reach its runtime folder.
    public bool SupportsBundleDrag => this == ScreenRecording || this == Accessibility;
}

sealed class PermissionGrant
{
    public static readonly PermissionGrant Granted = new("Enabled");
    public static readonly PermissionGrant NotDetermined = new("Not enabled");
    public static readonly PermissionGrant NeedsSettings = new("Enable in Settings");
    public static readonly PermissionGrant Denied = new("Denied");
    public static readonly PermissionGrant Restricted = new("Restricted");

    public string Label { get; }
    PermissionGrant(string label) => Label = label;

    public bool IsGranted => this == Granted;
    public override string ToString() => Label;
}

sealed record PermissionItemStatus(
    PermissionKind Kind,
    PermissionGrant Grant,
    string? RecoveryHint,
    bool NeedsRelaunch,
    bool CanRevealApp)
{
    /// Windows only: running Doom's Magic as administrator would fix this item.
    public bool CanElevate { get; init; }
}

sealed record PermissionSnapshot(
    bool ScreenRecording,
    bool Accessibility,
    PermissionGrant Microphone,
    PermissionGrant SpeechRecognition,
    bool RequestedScreen,
    bool RequestedControl)
{
    // The Windows gates that have no Mac counterpart. Their defaults describe a desktop with nothing in the way.

    /// Whether a recording device is connected. Consent alone does not make voice work.
    public bool InputDevice { get; init; } = true;
    /// Whether Windows can keep Doom's Magic's own windows out of the captures it sends.
    public bool CaptureExclusion { get; init; } = true;
    /// Open apps that run as administrator and refuse input from a standard process.
    public string ElevatedApps { get; init; } = "";
    public PermissionGrant Shortcut { get; init; } = PermissionGrant.Granted;
    /// What Windows holds for the microphone, when it was read, and the build whose Settings words to use.
    public MicrophoneAccess.Readings? MicrophoneReadings { get; init; }
    public int Build { get; init; } = MicrophoneAccess.Windows11;

    /// Whether a switch in Settings keeps the microphone off, which a person can turn on themselves.
    public bool MicrophoneSwitchedOff => MicrophoneReadings is { } readings
        ? MicrophoneAccess.SwitchedOff(MicrophoneAccess.Evaluate(readings))
        : Microphone == PermissionGrant.Denied || Microphone == PermissionGrant.Restricted;

    public static readonly PermissionSnapshot Empty = new(
        ScreenRecording: false,
        Accessibility: false,
        Microphone: PermissionGrant.NotDetermined,
        SpeechRecognition: PermissionGrant.NotDetermined,
        RequestedScreen: false,
        RequestedControl: false);

    public bool CanTypeCommands => true;
    public bool CanCaptureScreen => ScreenRecording;
    public bool CanControlDesktop => Accessibility;
    public bool CanUseVoice => Microphone.IsGranted && SpeechRecognition.IsGranted;
    public bool VoicePartiallyGranted => Microphone.IsGranted != SpeechRecognition.IsGranted;
    public bool CanUseShortcut => Shortcut.IsGranted;

    public bool AllGranted =>
        ScreenRecording && Accessibility && Microphone.IsGranted && SpeechRecognition.IsGranted && Shortcut.IsGranted;

    public bool AnyGranted =>
        ScreenRecording || Accessibility || Microphone.IsGranted || SpeechRecognition.IsGranted;

    public bool HasPartialGrants => AnyGranted && !AllGranted;

    public bool NeedsRelaunchHint => RequestedScreen && !ScreenRecording;

    public List<string> DisabledCapabilities
    {
        get
        {
            var items = new List<string>();
            if (!CanCaptureScreen) items.Add("Screen visibility");
            if (!CanControlDesktop) items.Add("Desktop editing & clicks");
            if (!CanUseVoice) items.Add("Voice input");
            if (!CanUseShortcut) items.Add("Global shortcut");
            return items;
        }
    }

    public List<string> EnabledCapabilities
    {
        get
        {
            var items = new List<string> { "Typed prompts" };
            if (CanCaptureScreen) items.Add("Screen visibility");
            if (CanControlDesktop) items.Add("Desktop editing & clicks");
            if (CanUseVoice) items.Add("Voice input");
            if (CanUseShortcut) items.Add("Global shortcut");
            return items;
        }
    }

    public string ReadinessSummary
    {
        get
        {
            if (AllGranted) return "Ready for typed prompts, voice input, screen visibility and desktop control.";
            string enabled = string.Join(", ", EnabledCapabilities);
            string disabled = string.Join(", ", DisabledCapabilities);
            return $"Available now: {enabled}. Disabled until granted: {disabled}.";
        }
    }

    public PermissionGrant Grant(PermissionKind kind)
    {
        if (kind == PermissionKind.ScreenRecording)
            return ScreenRecording ? PermissionGrant.Granted :
                RequestedScreen ? PermissionGrant.NeedsSettings : PermissionGrant.NotDetermined;
        if (kind == PermissionKind.Accessibility)
            return Accessibility ? PermissionGrant.Granted :
                RequestedControl ? PermissionGrant.NeedsSettings : PermissionGrant.NotDetermined;
        if (kind == PermissionKind.Microphone) return Microphone;
        if (kind == PermissionKind.SpeechRecognition) return SpeechRecognition;
        return Shortcut;
    }

    public PermissionItemStatus Status(PermissionKind kind)
    {
        var grant = Grant(kind);
        string? hint = null;
        bool relaunch = false, elevate = false;
        if (kind == PermissionKind.ScreenRecording)
        {
            if (grant == PermissionGrant.NeedsSettings)
            {
                hint = "Windows did not return a screen image. Unlock the desktop or reconnect the display, then relaunch Doom's Magic. A locked session, a disconnected remote session or a sign-in screen cannot be captured.";
                relaunch = true;
            }
            else if (grant.IsGranted && !CaptureExclusion)
                hint = "This version of Windows cannot hide Doom's Magic from its own captures, so the bar may appear in screenshots sent to models.";
        }
        else if (kind == PermissionKind.Accessibility)
        {
            if (grant == PermissionGrant.NeedsSettings)
            {
                hint = "Windows refused UI Automation or input for the desktop. Apps that run as administrator only accept input from an administrator: reveal Doom's Magic and run it as administrator to control them.";
                elevate = true;
            }
            else if (grant.IsGranted && ElevatedApps.Length != 0)
            {
                hint = $"Running as administrator: {ElevatedApps}. Those windows refuse clicks and typing from Doom's Magic unless it also runs as administrator.";
                elevate = true;
            }
        }
        else if (kind == PermissionKind.Microphone)
        {
            // Read from Windows, every refusal names its exact switch. A microphone Windows allows but that did not open keeps its own hint.
            if (MicrophoneReadings is { } readings && MicrophoneAccess.Evaluate(readings) != MicrophoneAccess.State.On)
                hint = MicrophoneAccess.Message(readings, Build);
            else if (grant == PermissionGrant.Denied)
                hint = "Microphone access was denied. Open Settings to enable voice, or skip and use typed prompts.";
            else if (grant == PermissionGrant.Restricted)
                hint = "Microphone access is restricted on this PC. Typed prompts remain available.";
            else if (grant == PermissionGrant.NeedsSettings)
                hint = InputDevice
                    ? "Windows allows the microphone, but it could not be opened. Check the input device in Settings, or use typed prompts."
                    : "No microphone is connected. Connect one and click Refresh, or use typed prompts.";
        }
        else if (kind == PermissionKind.SpeechRecognition)
        {
            if (grant == PermissionGrant.Denied || grant == PermissionGrant.NeedsSettings)
                hint = "The Whisper speech files are not installed. Run Get-Media.ps1 -Whisper beside Doom's Magic, or put whisper-cli.exe and ggml-base.en.bin in its runtime folder, or use typed prompts.";
            else if (grant == PermissionGrant.Restricted)
                hint = "Speech Recognition is restricted on this PC. Typed prompts remain available.";
        }
        else if (grant != PermissionGrant.Granted)
        {
            hint = "Ctrl+Alt+G is in use by another app. Close that app and try again, or use the tray icon to show Doom's Magic.";
        }
        return new PermissionItemStatus(
            Kind: kind,
            Grant: grant,
            RecoveryHint: hint,
            NeedsRelaunch: relaunch,
            CanRevealApp: kind.SupportsBundleDrag && grant == PermissionGrant.NeedsSettings)
        { CanElevate = elevate };
    }
}

interface PermissionClient
{
    PermissionSnapshot Snapshot(bool requestedScreen, bool requestedControl);
    Task RequestMicrophone();
    Task RequestRecognition();
    bool RequestAccessibility();
    bool RequestScreenRecording();
    void OpenSettings(string pane);
    void RevealAppInExplorer();
    void RelaunchApp();
    /// Windows only: tries to take Ctrl+Alt+G again.
    bool RequestShortcut() => true;
    /// Windows only: starts Doom's Magic again as administrator, after the Windows consent prompt.
    void RelaunchElevated() { }
}

// The pure half of the Windows client. The half that reads the registry, the audio devices
// and the desktop lives beside the project.
sealed partial class LivePermissionClient
{
    /// Reads the three microphone consent values Windows keeps for desktop apps:
    /// the device-wide switch, this person's switch, and "Let desktop apps access your microphone",
    /// and the App Privacy policy that can force them off. A missing value means Windows has never been told to refuse.
    public static PermissionGrant MapConsent(string? machine, string? user, string? desktopApps, bool inputDevice, int? policy = null) =>
        MicrophoneAccess.Grant(MicrophoneAccess.Evaluate(new MicrophoneAccess.Readings(machine, user, desktopApps, policy, inputDevice)));

    /// Speech needs both the transcriber and its model. Before anyone asks, a missing file is simply not set up yet.
    public static PermissionGrant MapSpeech(bool transcriber, bool model, bool requested = false) =>
        transcriber && model ? PermissionGrant.Granted :
        requested ? PermissionGrant.NeedsSettings : PermissionGrant.NotDetermined;

    /// The names shown for apps that run as administrator: unique, in order, at most three and a count of the rest.
    public static string ElevatedSummary(IEnumerable<string> apps)
    {
        var names = apps.Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count <= 3) return string.Join(", ", names);
        return string.Join(", ", names.Take(3)) + $" and {names.Count - 3} more";
    }
}

sealed class PermissionsCoordinator
{
    public const string RequestedScreenKey = "requestedScreen";
    public const string RequestedControlKey = "requestedControl";
    public const string RequestedSpeechKey = "requestedSpeech";

    /// Supplies the real Windows client. The platform half registers it when the app loads.
    public static Func<PermissionClient>? LiveClient { get; set; }

    public event Action? Changed;

    public PermissionSnapshot Snapshot { get; private set; }
    bool setupAll, waitingForSettings;
    string statusMessage = "";
    public bool SetupAll { get => setupAll; set { setupAll = value; Changed?.Invoke(); } }
    public bool WaitingForSettings { get => waitingForSettings; set { waitingForSettings = value; Changed?.Invoke(); } }
    public string StatusMessage { get => statusMessage; private set { statusMessage = value; Changed?.Invoke(); } }

    readonly PermissionClient client;
    readonly UserDefaults defaults;
    readonly TimeSpan pollInterval;
    CancellationTokenSource? setupTask;

    public PermissionsCoordinator(PermissionClient? client = null, UserDefaults? defaults = null, TimeSpan? pollInterval = null)
    {
        this.client = client ?? LiveClient?.Invoke() ?? throw new InvalidOperationException("No permission client is available.");
        this.defaults = defaults ?? UserDefaults.Standard;
        this.pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(400);
        Snapshot = this.client.Snapshot(
            requestedScreen: this.defaults.Bool(RequestedScreenKey),
            requestedControl: this.defaults.Bool(RequestedControlKey));
    }

    public bool RequestedScreen
    {
        get => defaults.Bool(RequestedScreenKey);
        set => defaults.Set(value, RequestedScreenKey);
    }

    public bool RequestedControl
    {
        get => defaults.Bool(RequestedControlKey);
        set => defaults.Set(value, RequestedControlKey);
    }

    public void Refresh()
    {
        Snapshot = client.Snapshot(requestedScreen: RequestedScreen, requestedControl: RequestedControl);
        if (Snapshot.AllGranted) statusMessage = "All permissions enabled.";
        Changed?.Invoke();
    }

    public async Task Request(PermissionKind kind)
    {
        StatusMessage = "";
        if (kind == PermissionKind.Microphone) await client.RequestMicrophone();
        else if (kind == PermissionKind.SpeechRecognition) await client.RequestRecognition();
        else if (kind == PermissionKind.Accessibility)
        {
            RequestedControl = true;
            client.RequestAccessibility();
        }
        else if (kind == PermissionKind.ScreenRecording)
        {
            RequestedScreen = true;
            client.RequestScreenRecording();
        }
        else client.RequestShortcut();
        Refresh();
        if (!Snapshot.Grant(kind).IsGranted)
            StatusMessage = Snapshot.Status(kind).RecoveryHint ?? $"{kind.Title} is not enabled yet.";
    }

    public void OpenSettings(PermissionKind kind)
    {
        client.OpenSettings(kind.SettingsPane);
        StatusMessage = kind.SettingsPane == "runtime"
            ? $"Opened Doom's Magic's runtime folder for {kind.Title}. Return here or click Refresh after adding the files."
            : $"Opened Settings for {kind.Title}. Return here or click Refresh after enabling.";
    }

    public void RevealAppInExplorer()
    {
        client.RevealAppInExplorer();
        StatusMessage = "Revealed Doom's Magic in File Explorer. Right-click it and choose Run as administrator to control elevated windows.";
    }

    public void RelaunchApp() => client.RelaunchApp();

    /// Windows only. Nothing changes when the person declines the Windows consent prompt.
    public void RelaunchElevated() => client.RelaunchElevated();

    public void StartSetupAll()
    {
        if (setupAll) return;
        setupAll = true;
        statusMessage = "";
        setupTask?.Cancel();
        var run = setupTask = new CancellationTokenSource();
        Changed?.Invoke();
        _ = RunSetupAll(run.Token);
    }

    public void CancelSetupAll()
    {
        setupAll = false;
        waitingForSettings = false;
        setupTask?.Cancel();
        setupTask = null;
        StatusMessage = "Guided setup paused. You can enable individual permissions or continue with text.";
    }

    bool microphoneTried;

    public void AdvanceFromSettingsWait() => WaitingForSettings = false;

    // Screen capture comes last, as on the Mac, so every other answer is in before a relaunch is suggested.
    public async Task RunSetupAll(CancellationToken token = default)
    {
        Refresh();
        // Windows asks desktop apps nothing, so a microphone that consent allows is opened once to prove it works.
        if (Snapshot.Microphone == PermissionGrant.NotDetermined || (Snapshot.Microphone.IsGranted && !microphoneTried))
        {
            microphoneTried = true;
            await client.RequestMicrophone();
            Refresh();
        }
        if (!setupAll || token.IsCancellationRequested) { FinishSetupAll(token); return; }

        if (Snapshot.SpeechRecognition == PermissionGrant.NotDetermined)
        {
            await client.RequestRecognition();
            Refresh();
        }
        if (!setupAll || token.IsCancellationRequested) { FinishSetupAll(token); return; }

        if (!Snapshot.Accessibility)
        {
            WaitingForSettings = true;
            if (RequestedControl) client.OpenSettings(PermissionKind.Accessibility.SettingsPane);
            else
            {
                RequestedControl = true;
                client.RequestAccessibility();
            }
            Refresh();
            while (waitingForSettings && !Snapshot.Accessibility && setupAll && !token.IsCancellationRequested)
            {
                try { await Task.Delay(pollInterval, token); }
                catch (OperationCanceledException) { FinishSetupAll(token); return; }
                Refresh();
            }
            WaitingForSettings = false;
        }
        if (!setupAll || token.IsCancellationRequested) { FinishSetupAll(token); return; }

        if (!Snapshot.Shortcut.IsGranted)
        {
            client.RequestShortcut();
            Refresh();
        }

        if (!Snapshot.ScreenRecording)
        {
            if (RequestedScreen) client.OpenSettings(PermissionKind.ScreenRecording.SettingsPane);
            else
            {
                RequestedScreen = true;
                client.RequestScreenRecording();
            }
            Refresh();
        }
        FinishSetupAll(token);
    }

    void FinishSetupAll(CancellationToken token)
    {
        // A run that was cancelled and replaced must not end the run that replaced it.
        if (token.IsCancellationRequested && setupTask != null && setupTask.Token != token) return;
        setupAll = false;
        waitingForSettings = false;
        setupTask = null;
        Changed?.Invoke();
    }
}
