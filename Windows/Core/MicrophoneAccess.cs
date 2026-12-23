namespace DoomsMagic;

// Whether Windows lets a desktop app hear the microphone, and where to turn it on when it does not. Windows keeps
// three switches, a policy can force them off, and with no capture device there is nothing to hear at all. A switch
// that was never set holds the system default, which is off on Windows Server: when the registry does not decide,
// the microphone is opened once to find out.
static partial class MicrophoneAccess
{
    public enum State { On, DeviceOff, AppsOff, DesktopAppsOff, Policy, NoDevice, CannotOpen }

    /// What opening the microphone once, briefly, the way the listener does, said.
    public enum Capture { NotTried, Opened, Denied, NoDevice, InUse, Format, Driver, ServiceStopped, NoAnswer, Failed }

    public const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    public const string DesktopAppsStore = ConsentStore + @"\NonPackaged";
    public const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy";
    public const string PolicyValue = "LetAppsAccessMicrophone";
    public const string VersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    /// The privacy page the switches are on, and the page for the input device itself.
    public const string SettingsPane = "privacy-microphone";
    public const string SoundPane = "sound";
    /// The first build with the Windows 11 Settings layout. Windows 10 and Windows Server 2022 use the older one.
    public const int Windows11 = 22000;

    /// Where the answer comes from: the registry, the capture devices and one brief open. Tests supply all three.
    public interface Source
    {
        string? Text(bool machine, string key, string value);
        int? Number(bool machine, string key, string value);
        bool HasCaptureDevice();
        Capture OpenOnce();
    }

    /// What Windows holds: the device-wide switch (HKLM), "let apps" (HKCU), "let desktop apps" (HKCU NonPackaged),
    /// the App Privacy policy (2 forces deny), whether a capture device exists, whether this is Windows Server, and
    /// what opening the microphone said when the registry alone could not tell.
    public sealed record Readings(string? Device, string? Apps, string? DesktopApps, int? Policy, bool HasDevice,
        bool Server = false, Capture Probe = Capture.NotTried)
    {
        public static Readings From(Source source, bool probe = true)
        {
            var readings = new Readings(
                source.Text(true, ConsentStore, "Value"),
                source.Text(false, ConsentStore, "Value"),
                source.Text(false, DesktopAppsStore, "Value"),
                source.Number(true, PolicyKey, PolicyValue),
                source.HasCaptureDevice(),
                source.Text(true, VersionKey, "InstallationType")?.Trim().StartsWith("Server", StringComparison.OrdinalIgnoreCase) == true);
            return probe && !readings.Settled ? readings with { Probe = source.OpenOnce() } : readings;
        }

        /// Whether the registry and the devices decide alone: a policy or a refusal, nothing to open, or every switch set to Allow.
        public bool Settled => Policy == 2 || Switches.Any(IsDeny) || !HasDevice || Switches.All(IsAllow);

        IEnumerable<string?> Switches => new[] { Device, Apps, DesktopApps };

        public override string ToString() =>
            $"device {Device ?? "(unset)"}, apps {Apps ?? "(unset)"}, desktop apps {DesktopApps ?? "(unset)"}, " +
            $"policy {Policy?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(unset)"}, capture device {(HasDevice ? "yes" : "no")}, " +
            $"{(Server ? "Windows Server" : "client Windows")}, open {Probe}";
    }

    static bool IsDeny(string? value) => string.Equals(value?.Trim(), "Deny", StringComparison.OrdinalIgnoreCase);
    static bool IsAllow(string? value) => string.Equals(value?.Trim(), "Allow", StringComparison.OrdinalIgnoreCase);

    static IEnumerable<(State Switch, string? Value)> Switches(Readings readings) => new[]
    {
        (State.DeviceOff, readings.Device), (State.AppsOff, readings.Apps), (State.DesktopAppsOff, readings.DesktopApps)
    };

    /// The switches never set, which hold the system default.
    public static IReadOnlyList<State> Unset(Readings readings) =>
        Switches(readings).Where(item => !IsDeny(item.Value) && !IsAllow(item.Value)).Select(item => item.Switch).ToList();

    /// The switches never set that are taken for off: "let apps" and "let desktop apps", which Windows Server starts
    /// with off. The device-wide switch counts only when it is the one never set.
    static IReadOnlyList<State> UnsetOff(Readings readings)
    {
        var unset = Unset(readings);
        var apps = unset.Where(item => item != State.DeviceOff).ToList();
        return apps.Count > 0 ? apps : unset;
    }

    /// The switches to turn on, in the order Settings shows them: every refusal, and the switches never set when
    /// that means off, on Windows Server or when Windows refused to open the microphone.
    public static IReadOnlyList<State> Off(Readings readings)
    {
        var unset = readings.Server || readings.Probe == Capture.Denied ? UnsetOff(readings) : Array.Empty<State>();
        return Switches(readings).Where(item => IsDeny(item.Value) || unset.Contains(item.Switch)).Select(item => item.Switch).ToList();
    }

    /// The one reason that matters first. A policy overrides every switch, the device-wide switch greys out the
    /// others, and a refusal in the registry comes before a missing device because Settings is where a person can
    /// change it. Then a switch never set is not taken for on: what opening the microphone said decides. When it
    /// was not opened, Windows Server's default is off and client Windows's is on.
    public static State Evaluate(Readings readings)
    {
        if (readings.Policy == 2) return State.Policy;
        foreach (var (state, value) in Switches(readings))
            if (IsDeny(value)) return state;
        if (!readings.HasDevice) return State.NoDevice;
        if (Unset(readings).Count == 0) return State.On;
        return readings.Probe switch
        {
            Capture.Opened => State.On,
            Capture.Denied => UnsetOff(readings)[0],
            Capture.NoDevice => State.NoDevice,
            Capture.NotTried => readings.Server ? UnsetOff(readings)[0] : State.On,
            _ => State.CannotOpen
        };
    }

    /// Whether a person can turn it on in Settings themselves.
    public static bool SwitchedOff(State state) => state is State.DeviceOff or State.AppsOff or State.DesktopAppsOff;

    /// Listening would hear nothing: say so instead of "Listening".
    public static bool BlocksListening(State state) => state != State.On;

    /// The page of Settings that fixes it: the privacy page for a switch or a policy, the sound page for the device.
    public static string Pane(State state) => state is State.NoDevice or State.CannotOpen ? SoundPane : SettingsPane;

    public static string PaneButton(State state) => Pane(state) == SoundPane ? "Sound settings" : "Microphone settings";

    public static PermissionGrant Grant(State state) => state switch
    {
        State.On => PermissionGrant.Granted,
        State.DeviceOff or State.Policy => PermissionGrant.Restricted,
        State.NoDevice or State.CannotOpen => PermissionGrant.NeedsSettings,
        _ => PermissionGrant.Denied
    };

    /// The few words shown beside the microphone.
    public static string Label(State state) => state switch
    {
        State.On => "On",
        State.DeviceOff => "Off for this device",
        State.AppsOff => "Off for apps",
        State.DesktopAppsOff => "Off for desktop apps",
        State.Policy => "Blocked by policy",
        State.CannotOpen => "Could not open",
        _ => "No microphone found"
    };

    /// What the status says when the microphone button is pressed and nothing could be heard.
    public static string Blocked(State state, Capture probe = Capture.NotTried) => state switch
    {
        State.Policy => "A group policy keeps the microphone off. Typing still works.",
        State.NoDevice => "Windows finds no microphone. Typing still works.",
        State.CannotOpen => Failure(probe),
        _ => "Windows keeps the microphone off for Doom's Magic. Typing still works."
    };

    /// A failed open in plain words, with what to do. The raw code stays out of sight.
    public static string Failure(Capture capture, int build = Windows11) => capture switch
    {
        Capture.Denied => $"Windows refused to open the microphone. Turn it on for apps and desktop apps in {Page(build)}.",
        Capture.NoDevice => "Windows finds no microphone. Connect one, then press the microphone again.",
        Capture.InUse => "Another app is using the microphone. Close it, then press the microphone again.",
        Capture.Format => "The microphone does not record in a format Doom's Magic can use. Choose another input in Settings → System → Sound.",
        Capture.Driver => "The microphone's driver did not respond. Check the input in Settings → System → Sound, then press the microphone again.",
        Capture.ServiceStopped => "The Windows Audio service is not running. Start it in Services, then press the microphone again.",
        Capture.NoAnswer => "The microphone did not answer in time. Check the input in Settings → System → Sound, then press the microphone again.",
        _ => "Doom's Magic could not open the microphone. Check the input in Settings → System → Sound, then press the microphone again."
    };

    /// After a refusal in this run, a switch turned on may not reach the running process at once.
    public const string NotYet = "Windows has not let Doom's Magic open the microphone yet. Press the microphone again, or restart Doom's Magic.";

    /// Whether a switch was turned on since this run saw the microphone refused: the switches or the policy changed,
    /// and now none of them refuses.
    public static bool SwitchTurnedOn(Readings refused, Readings now) =>
        (refused.Device, refused.Apps, refused.DesktopApps, refused.Policy) != (now.Device, now.Apps, now.DesktopApps, now.Policy) &&
        now.Policy != 2 && !Switches(now).Any(item => IsDeny(item.Value));

    /// What a waveIn error (MMSYSERR, WAVERR) means. An unspecified error while a capture device exists is how
    /// Windows refuses a desktop app the microphone, unless every switch is known to allow it.
    public static Capture FromWaveIn(int result, bool hasDevice, bool allowed = false) => result switch
    {
        0 => Capture.Opened,
        1 => !hasDevice ? Capture.NoDevice : allowed ? Capture.Failed : Capture.Denied,
        2 => Capture.NoDevice,
        3 or 20 => Capture.Driver,
        4 or 12 => Capture.InUse,
        6 => hasDevice ? Capture.Driver : Capture.NoDevice,
        8 or 32 => Capture.Format,
        _ => Capture.Failed
    };

    /// What a WASAPI or COM error means.
    public static Capture FromHResult(int result, bool hasDevice, bool allowed = false) => unchecked((uint)result) switch
    {
        0 => Capture.Opened,
        0x80070005 => Capture.Denied,                                          // E_ACCESSDENIED
        0x80004005 => !hasDevice ? Capture.NoDevice : allowed ? Capture.Failed : Capture.Denied, // E_FAIL
        0x8889000A => Capture.InUse,                                           // AUDCLNT_E_DEVICE_IN_USE
        0x88890008 => Capture.Format,                                          // AUDCLNT_E_UNSUPPORTED_FORMAT
        0x88890004 or 0x80070490 => Capture.NoDevice,                          // AUDCLNT_E_DEVICE_INVALIDATED, E_NOTFOUND
        0x88890010 => Capture.ServiceStopped,                                  // AUDCLNT_E_SERVICE_NOT_RUNNING
        0x8889000F or 0x88890001 => Capture.Driver,                            // AUDCLNT_E_ENDPOINT_CREATE_FAILED, AUDCLNT_E_NOT_INITIALIZED
        _ => Capture.Failed
    };

    static string Page(int build) => build >= Windows11 ? "Settings → Privacy & security → Microphone" : "Settings → Privacy → Microphone";

    /// The exact switch, in the words Windows uses on this build.
    public static string Step(State state, int build) => (state, build >= Windows11) switch
    {
        (State.DeviceOff, true) => "turn on “Microphone access”",
        (State.DeviceOff, false) => "under “Allow access to the microphone on this device” select Change and turn on “Microphone access for this device”",
        (State.AppsOff, true) => "turn on “Let apps access your microphone”",
        (State.AppsOff, false) => "turn on “Allow apps to access your microphone”",
        (State.DesktopAppsOff, true) => "turn on “Let desktop apps access your microphone”",
        (State.DesktopAppsOff, false) => "turn on “Allow desktop apps to access your microphone”",
        _ => ""
    };

    static string Steps(IReadOnlyList<State> off, int build) => "In " + Page(build) + ", " + string.Join(", then ", off.Select(item => Step(item, build))) + ".";

    const string NoDevice = "Windows finds no microphone. Connect one. In a virtual machine or a Remote Desktop session, " +
        "turn on audio recording for the connection, then reconnect.";

    /// The whole sentence for the first-run window and the bar: what is off and every switch to turn on, in order.
    public static string Message(Readings readings, int build)
    {
        var state = Evaluate(readings);
        var off = Off(readings);
        string message = state switch
        {
            State.On => "Windows lets Doom's Magic hear the microphone.",
            State.Policy => "A group policy on this PC turns the microphone off for apps (“Let Windows apps access the microphone” is set to Force Deny). " +
                "Ask whoever manages this PC to allow it.",
            // On Windows Server the switches start off as well: connecting a microphone is not enough.
            State.NoDevice => readings.Server && off.Count > 0 ? NoDevice + " Windows Server also starts with the microphone off for apps. " + Steps(off, build) : NoDevice,
            State.CannotOpen => Failure(readings.Probe, build),
            _ => Lead(state, readings) + " " + Steps(off.Count > 0 ? off : new[] { state }, build)
        };
        return SwitchedOff(state) && !readings.HasDevice ? message + " " + NoDevice : message;
    }

    static string Lead(State state, Readings readings)
    {
        if (Switches(readings).Any(item => IsDeny(item.Value)))
            return state switch
            {
                State.DeviceOff => "Microphone access is off for this device.",
                State.AppsOff => "Apps may not use the microphone.",
                _ => "Desktop apps such as Doom's Magic may not use the microphone."
            };
        // A switch never set: Windows Server's default, or a refusal when Doom's Magic opened the microphone.
        const string server = "Windows Server starts with the microphone off for apps.";
        if (readings.Probe != Capture.Denied) return server;
        return readings.Server ? server + " Opening it for Doom's Magic was refused." : "Windows refused to open the microphone for Doom's Magic.";
    }
}
