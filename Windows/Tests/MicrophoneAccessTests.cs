namespace DoomsMagic;

file sealed class FakeRegistry : MicrophoneAccess.Source
{
    public readonly Dictionary<(bool Machine, string Key, string Value), object> Values = new();
    public bool Device = true;
    public MicrophoneAccess.Capture Opens = MicrophoneAccess.Capture.Opened;
    public int Opened;
    public string? Text(bool machine, string key, string value) => Values.GetValueOrDefault((machine, key, value)) as string;
    public int? Number(bool machine, string key, string value) => Values.GetValueOrDefault((machine, key, value)) is int number ? number : null;
    public bool HasCaptureDevice() => Device;
    public MicrophoneAccess.Capture OpenOnce() { Opened++; return Opens; }
}

public class MicrophoneAccessTests
{
    const int Server2022 = 20348, Windows10 = 19045, Windows11 = 22631;

    static MicrophoneAccess.Readings Read(string? device = null, string? apps = null, string? desktop = null, int? policy = null, bool present = true) =>
        new(device, apps, desktop, policy, present);

    [Fact]
    public void ReadingsComeFromTheThreeSwitchesThePolicyAndTheDevices()
    {
        var registry = new FakeRegistry { Device = false };
        registry.Values[(true, MicrophoneAccess.ConsentStore, "Value")] = "Deny";
        registry.Values[(false, MicrophoneAccess.ConsentStore, "Value")] = "Allow";
        registry.Values[(false, MicrophoneAccess.ConsentStore + @"\NonPackaged", "Value")] = "Deny";
        registry.Values[(true, @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsAccessMicrophone")] = 2;
        Assert.Equal(Read("Deny", "Allow", "Deny", 2, false), MicrophoneAccess.Readings.From(registry));
        // Switches never set are not read as on: the microphone is opened once to find out.
        var blank = new FakeRegistry();
        Assert.Equal(Read() with { Probe = MicrophoneAccess.Capture.Opened }, MicrophoneAccess.Readings.From(blank));
        Assert.Equal(1, blank.Opened);
        Assert.Equal(Read(), MicrophoneAccess.Readings.From(blank, probe: false));
        Assert.Equal(1, blank.Opened);
        // A policy stored with the wrong type is not a policy.
        registry.Values[(true, MicrophoneAccess.PolicyKey, MicrophoneAccess.PolicyValue)] = "2";
        Assert.Null(MicrophoneAccess.Readings.From(registry).Policy);
        Assert.Equal("device Deny, apps Allow, desktop apps Deny, policy (unset), capture device no, client Windows, open NotTried",
            MicrophoneAccess.Readings.From(registry).ToString());
        registry.Values[(true, MicrophoneAccess.VersionKey, "InstallationType")] = "Server Core";
        Assert.True(MicrophoneAccess.Readings.From(registry).Server);
        registry.Values[(true, MicrophoneAccess.VersionKey, "InstallationType")] = "Client";
        Assert.False(MicrophoneAccess.Readings.From(registry).Server);
    }

    [Fact]
    public void EachReasonIsToldApart()
    {
        Assert.Equal(MicrophoneAccess.State.On, MicrophoneAccess.Evaluate(Read()));
        Assert.Equal(MicrophoneAccess.State.On, MicrophoneAccess.Evaluate(Read("Allow", "Allow", "Allow", 0)));
        Assert.Equal(MicrophoneAccess.State.On, MicrophoneAccess.Evaluate(Read(policy: 1)));
        Assert.Equal(MicrophoneAccess.State.DeviceOff, MicrophoneAccess.Evaluate(Read(device: "Deny")));
        Assert.Equal(MicrophoneAccess.State.AppsOff, MicrophoneAccess.Evaluate(Read(apps: " deny ")));
        Assert.Equal(MicrophoneAccess.State.DesktopAppsOff, MicrophoneAccess.Evaluate(Read(desktop: "Deny")));
        Assert.Equal(MicrophoneAccess.State.Policy, MicrophoneAccess.Evaluate(Read(policy: 2)));
        Assert.Equal(MicrophoneAccess.State.NoDevice, MicrophoneAccess.Evaluate(Read(present: false)));
        // A policy overrides every switch, the device-wide switch comes before the others, and a switch before a missing device.
        Assert.Equal(MicrophoneAccess.State.Policy, MicrophoneAccess.Evaluate(Read("Deny", "Deny", "Deny", 2, false)));
        Assert.Equal(MicrophoneAccess.State.DeviceOff, MicrophoneAccess.Evaluate(Read("Deny", "Deny", "Deny")));
        Assert.Equal(MicrophoneAccess.State.AppsOff, MicrophoneAccess.Evaluate(Read(apps: "Deny", desktop: "Deny")));
        Assert.Equal(MicrophoneAccess.State.DesktopAppsOff, MicrophoneAccess.Evaluate(Read(desktop: "Deny", present: false)));
        Assert.Equal(new[] { MicrophoneAccess.State.DeviceOff, MicrophoneAccess.State.DesktopAppsOff },
            MicrophoneAccess.Off(Read("Deny", "Allow", "Deny")));
    }

    [Fact]
    public void OnlyTheSwitchesAreForThePersonAndEveryRefusalStopsListening()
    {
        foreach (var state in Enum.GetValues<MicrophoneAccess.State>())
        {
            Assert.Equal(state is MicrophoneAccess.State.DeviceOff or MicrophoneAccess.State.AppsOff or MicrophoneAccess.State.DesktopAppsOff,
                MicrophoneAccess.SwitchedOff(state));
            Assert.Equal(state != MicrophoneAccess.State.On, MicrophoneAccess.BlocksListening(state));
            Assert.NotEqual("", MicrophoneAccess.Label(state));
            if (state != MicrophoneAccess.State.CannotOpen) Assert.EndsWith("Typing still works.", MicrophoneAccess.Blocked(state));
        }
        Assert.Equal(PermissionGrant.Granted, MicrophoneAccess.Grant(MicrophoneAccess.State.On));
        Assert.Equal(PermissionGrant.Restricted, MicrophoneAccess.Grant(MicrophoneAccess.State.DeviceOff));
        Assert.Equal(PermissionGrant.Restricted, MicrophoneAccess.Grant(MicrophoneAccess.State.Policy));
        Assert.Equal(PermissionGrant.Denied, MicrophoneAccess.Grant(MicrophoneAccess.State.AppsOff));
        Assert.Equal(PermissionGrant.Denied, MicrophoneAccess.Grant(MicrophoneAccess.State.DesktopAppsOff));
        Assert.Equal(PermissionGrant.NeedsSettings, MicrophoneAccess.Grant(MicrophoneAccess.State.NoDevice));
        Assert.Equal("Off for desktop apps", MicrophoneAccess.Label(MicrophoneAccess.State.DesktopAppsOff));
        Assert.Equal("Windows keeps the microphone off for Doom's Magic. Typing still works.", MicrophoneAccess.Blocked(MicrophoneAccess.State.AppsOff));
        Assert.Equal("Windows finds no microphone. Typing still works.", MicrophoneAccess.Blocked(MicrophoneAccess.State.NoDevice));
        Assert.Equal("A group policy keeps the microphone off. Typing still works.", MicrophoneAccess.Blocked(MicrophoneAccess.State.Policy));
        Assert.Equal("privacy-microphone", MicrophoneAccess.SettingsPane);
        Assert.Equal(MicrophoneAccess.SettingsPane, PermissionKind.Microphone.SettingsPane);
    }

    [Fact]
    public void WindowsTenAndServer2022NameTheirOwnSwitches()
    {
        foreach (int build in new[] { Windows10, Server2022 })
        {
            Assert.Equal("Microphone access is off for this device. In Settings → Privacy → Microphone, under “Allow access to the microphone on this device” " +
                "select Change and turn on “Microphone access for this device”.", MicrophoneAccess.Message(Read(device: "Deny"), build));
            Assert.Equal("Apps may not use the microphone. In Settings → Privacy → Microphone, turn on “Allow apps to access your microphone”.",
                MicrophoneAccess.Message(Read(apps: "Deny"), build));
            Assert.Equal("Desktop apps such as Doom's Magic may not use the microphone. In Settings → Privacy → Microphone, " +
                "turn on “Allow desktop apps to access your microphone”.", MicrophoneAccess.Message(Read(desktop: "Deny"), build));
        }
    }

    [Fact]
    public void WindowsElevenNamesItsOwnSwitches()
    {
        Assert.Equal("Microphone access is off for this device. In Settings → Privacy & security → Microphone, turn on “Microphone access”.",
            MicrophoneAccess.Message(Read(device: "Deny"), Windows11));
        Assert.Equal("Apps may not use the microphone. In Settings → Privacy & security → Microphone, turn on “Let apps access your microphone”.",
            MicrophoneAccess.Message(Read(apps: "Deny"), Windows11));
        Assert.Equal("Desktop apps such as Doom's Magic may not use the microphone. In Settings → Privacy & security → Microphone, " +
            "turn on “Let desktop apps access your microphone”.", MicrophoneAccess.Message(Read(desktop: "Deny"), MicrophoneAccess.Windows11));
    }

    [Fact]
    public void EverySwitchThatIsOffIsNamedInOrderAndAMissingDeviceIsSaidToo()
    {
        Assert.Equal("Microphone access is off for this device. In Settings → Privacy → Microphone, under “Allow access to the microphone on this device” " +
            "select Change and turn on “Microphone access for this device”, then turn on “Allow apps to access your microphone”, " +
            "then turn on “Allow desktop apps to access your microphone”.", MicrophoneAccess.Message(Read("Deny", "Deny", "Deny"), Server2022));
        Assert.Equal("Apps may not use the microphone. In Settings → Privacy & security → Microphone, turn on “Let apps access your microphone”. " +
            "Windows finds no microphone. Connect one. In a virtual machine or a Remote Desktop session, turn on audio recording for the connection, then reconnect.",
            MicrophoneAccess.Message(Read(apps: "Deny", present: false), Windows11));
    }

    [Fact]
    public void APolicyAMissingDeviceAndAWorkingMicrophoneReadTheSameOnEveryBuild()
    {
        foreach (int build in new[] { Windows10, Server2022, Windows11 })
        {
            Assert.Equal("A group policy on this PC turns the microphone off for apps (“Let Windows apps access the microphone” is set to Force Deny). " +
                "Ask whoever manages this PC to allow it.", MicrophoneAccess.Message(Read(apps: "Deny", policy: 2), build));
            Assert.Equal("Windows finds no microphone. Connect one. In a virtual machine or a Remote Desktop session, turn on audio recording " +
                "for the connection, then reconnect.", MicrophoneAccess.Message(Read(present: false), build));
            Assert.Equal("Windows lets Doom's Magic hear the microphone.", MicrophoneAccess.Message(Read(), build));
        }
    }

    [Fact]
    public void TheMicrophoneRowShowsTheExactSwitchFromTheSnapshot()
    {
        var off = PermissionSnapshot.Empty with
        {
            Microphone = PermissionGrant.Denied, MicrophoneReadings = Read(desktop: "Deny"), Build = Server2022
        };
        Assert.True(off.MicrophoneSwitchedOff);
        Assert.Contains("“Allow desktop apps to access your microphone”", off.Status(PermissionKind.Microphone).RecoveryHint);
        var policy = off with { Microphone = PermissionGrant.Restricted, MicrophoneReadings = Read(policy: 2) };
        Assert.False(policy.MicrophoneSwitchedOff);
        Assert.Contains("group policy", policy.Status(PermissionKind.Microphone).RecoveryHint);
        var none = off with { Microphone = PermissionGrant.NeedsSettings, MicrophoneReadings = Read(present: false), InputDevice = false };
        Assert.False(none.MicrophoneSwitchedOff);
        Assert.StartsWith("Windows finds no microphone.", none.Status(PermissionKind.Microphone).RecoveryHint);
        // Allowed by Windows but not opened keeps its own hint.
        var busy = off with { Microphone = PermissionGrant.NeedsSettings, MicrophoneReadings = Read() };
        Assert.Contains("could not be opened", busy.Status(PermissionKind.Microphone).RecoveryHint);
        Assert.Null((off with { Microphone = PermissionGrant.Granted, MicrophoneReadings = Read() }).Status(PermissionKind.Microphone).RecoveryHint);
        Assert.Equal(PermissionGrant.Restricted, LivePermissionClient.MapConsent(null, null, null, true, policy: 2));
    }
}
