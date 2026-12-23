namespace DoomsMagic;

file sealed class ScriptedSource : MicrophoneAccess.Source
{
    public string? Device = "Allow", Apps, DesktopApps, Installation = "Server";
    public bool Present = true;
    public MicrophoneAccess.Capture Opens = MicrophoneAccess.Capture.Denied;
    public int Opened;
    public string? Text(bool machine, string key, string value) =>
        key == MicrophoneAccess.VersionKey ? Installation : machine ? Device : key.EndsWith("NonPackaged", StringComparison.Ordinal) ? DesktopApps : Apps;
    public int? Number(bool machine, string key, string value) => null;
    public bool HasCaptureDevice() => Present;
    public MicrophoneAccess.Capture OpenOnce() { Opened++; return Opens; }
}

// A switch never set holds the system default, which is off on Windows Server. The registry alone does not decide it:
// opening the microphone once does.
public class MicrophoneProbeTests
{
    const int Server2022 = 20348, Windows11 = 22631;
    const string Server = "Windows Server starts with the microphone off for apps.";
    const string Apps10 = "turn on “Allow apps to access your microphone”", Desktop10 = "turn on “Allow desktop apps to access your microphone”";
    const string NoDevice = "Windows finds no microphone. Connect one. In a virtual machine or a Remote Desktop session, turn on audio recording for the connection, then reconnect.";

    static MicrophoneAccess.Readings Read(string? device, string? apps, string? desktop, bool server, MicrophoneAccess.Capture probe, bool present = true) =>
        new(device, apps, desktop, null, present, server, probe);

    static readonly (string? Device, string? Apps, string? Desktop, bool Server, MicrophoneAccess.Capture Probe, bool Present, MicrophoneAccess.State State)[] Table =
    {
        // device, apps, desktop apps, Server, what opening said, a capture device, the state
        ("Allow", "Allow", "Allow", true, MicrophoneAccess.Capture.NotTried, true, MicrophoneAccess.State.On),
        ("Allow", "Allow", "Allow", false, MicrophoneAccess.Capture.Denied, true, MicrophoneAccess.State.On),
        ("Allow", "Allow", "Allow", true, MicrophoneAccess.Capture.NotTried, false, MicrophoneAccess.State.NoDevice),
        ("Allow", null, null, true, MicrophoneAccess.Capture.Opened, true, MicrophoneAccess.State.On),
        ("Allow", null, null, false, MicrophoneAccess.Capture.Opened, true, MicrophoneAccess.State.On),
        ("Allow", null, null, true, MicrophoneAccess.Capture.Denied, true, MicrophoneAccess.State.AppsOff),
        ("Allow", null, null, false, MicrophoneAccess.Capture.Denied, true, MicrophoneAccess.State.AppsOff),
        ("Allow", "Allow", null, true, MicrophoneAccess.Capture.Denied, true, MicrophoneAccess.State.DesktopAppsOff),
        (null, "Allow", "Allow", false, MicrophoneAccess.Capture.Denied, true, MicrophoneAccess.State.DeviceOff),
        (null, null, null, true, MicrophoneAccess.Capture.Denied, true, MicrophoneAccess.State.AppsOff),
        ("Allow", null, null, true, MicrophoneAccess.Capture.NoDevice, true, MicrophoneAccess.State.NoDevice),
        ("Allow", null, null, true, MicrophoneAccess.Capture.NotTried, false, MicrophoneAccess.State.NoDevice),
        ("Allow", null, null, false, MicrophoneAccess.Capture.NotTried, false, MicrophoneAccess.State.NoDevice),
        ("Allow", null, null, true, MicrophoneAccess.Capture.InUse, true, MicrophoneAccess.State.CannotOpen),
        ("Allow", null, null, true, MicrophoneAccess.Capture.Format, true, MicrophoneAccess.State.CannotOpen),
        ("Allow", null, null, true, MicrophoneAccess.Capture.Driver, true, MicrophoneAccess.State.CannotOpen),
        ("Allow", null, null, true, MicrophoneAccess.Capture.ServiceStopped, true, MicrophoneAccess.State.CannotOpen),
        ("Allow", null, null, true, MicrophoneAccess.Capture.NoAnswer, true, MicrophoneAccess.State.CannotOpen),
        ("Allow", null, null, true, MicrophoneAccess.Capture.Failed, true, MicrophoneAccess.State.CannotOpen),
        // Never opened: Windows Server's default is off, client Windows's is on.
        ("Allow", null, null, true, MicrophoneAccess.Capture.NotTried, true, MicrophoneAccess.State.AppsOff),
        ("Allow", null, null, false, MicrophoneAccess.Capture.NotTried, true, MicrophoneAccess.State.On),
        // A refusal in the registry decides before anything is opened.
        ("Allow", "Deny", null, true, MicrophoneAccess.Capture.Opened, true, MicrophoneAccess.State.AppsOff),
        ("Deny", null, null, false, MicrophoneAccess.Capture.Opened, true, MicrophoneAccess.State.DeviceOff),
        ("Allow", null, "Deny", false, MicrophoneAccess.Capture.Opened, false, MicrophoneAccess.State.DesktopAppsOff),
    };

    [Fact]
    public void EveryRowOfRegistryOpenAndWindowsKindHasOneState()
    {
        foreach (var row in Table)
        {
            var readings = Read(row.Device, row.Apps, row.Desktop, row.Server, row.Probe, row.Present);
            Assert.True(row.State == MicrophoneAccess.Evaluate(readings), $"{readings} → {MicrophoneAccess.Evaluate(readings)}, expected {row.State}");
            Assert.NotEqual("", MicrophoneAccess.Message(readings, Server2022));
            Assert.NotEqual("", MicrophoneAccess.Message(readings, Windows11));
        }
    }

    [Fact]
    public void TheMicrophoneIsOpenedOnlyWhenTheRegistryCannotTell()
    {
        var source = new ScriptedSource { Apps = "Allow", DesktopApps = "Allow" };
        Assert.Equal(MicrophoneAccess.State.On, MicrophoneAccess.Evaluate(MicrophoneAccess.Readings.From(source)));
        source.Apps = "Deny";
        Assert.Equal(MicrophoneAccess.State.AppsOff, MicrophoneAccess.Evaluate(MicrophoneAccess.Readings.From(source)));
        source.Apps = null;
        source.Present = false;
        Assert.Equal(MicrophoneAccess.State.NoDevice, MicrophoneAccess.Evaluate(MicrophoneAccess.Readings.From(source)));
        Assert.Equal(0, source.Opened);
        source.Present = true;
        Assert.Equal(MicrophoneAccess.State.AppsOff, MicrophoneAccess.Evaluate(MicrophoneAccess.Readings.From(source)));
        Assert.Equal(1, source.Opened);
        source.Opens = MicrophoneAccess.Capture.Opened;
        Assert.Equal(MicrophoneAccess.State.On, MicrophoneAccess.Evaluate(MicrophoneAccess.Readings.From(source)));
    }

    [Fact]
    public void AStockWindowsServerNamesBothAppSwitches()
    {
        var refused = Read("Allow", null, null, true, MicrophoneAccess.Capture.Denied);
        Assert.Equal(Server + " Opening it for Doom's Magic was refused. In Settings → Privacy → Microphone, " + Apps10 + ", then " + Desktop10 + ".",
            MicrophoneAccess.Message(refused, Server2022));
        Assert.Equal("Off for apps", MicrophoneAccess.Label(MicrophoneAccess.Evaluate(refused)));
        Assert.Equal(Server + " Opening it for Doom's Magic was refused. In Settings → Privacy & security → Microphone, turn on “Let apps access your microphone”, " +
            "then turn on “Let desktop apps access your microphone”.", MicrophoneAccess.Message(refused, Windows11));
        // "Let apps" already on: only the desktop apps switch is left.
        Assert.Equal(Server + " Opening it for Doom's Magic was refused. In Settings → Privacy → Microphone, " + Desktop10 + ".",
            MicrophoneAccess.Message(Read("Allow", "Allow", null, true, MicrophoneAccess.Capture.Denied), Server2022));
        // Never opened on a Server, for example with nothing to open yet.
        Assert.Equal(Server + " In Settings → Privacy → Microphone, " + Apps10 + ", then " + Desktop10 + ".",
            MicrophoneAccess.Message(Read("Allow", null, null, true, MicrophoneAccess.Capture.NotTried), Server2022));
        Assert.Equal(NoDevice + " Windows Server also starts with the microphone off for apps. In Settings → Privacy → Microphone, " + Apps10 + ", then " + Desktop10 + ".",
            MicrophoneAccess.Message(Read("Allow", null, null, true, MicrophoneAccess.Capture.NotTried, present: false), Server2022));
        // A refusal in the registry on a Server also names the switch never set after it.
        Assert.Equal("Apps may not use the microphone. In Settings → Privacy → Microphone, " + Apps10 + ", then " + Desktop10 + ".",
            MicrophoneAccess.Message(Read("Allow", "Deny", null, true, MicrophoneAccess.Capture.NotTried), Server2022));
    }

    [Fact]
    public void ClientWindowsRefusingAnOpenSaysSo()
    {
        Assert.Equal("Windows refused to open the microphone for Doom's Magic. In Settings → Privacy & security → Microphone, " +
            "turn on “Let apps access your microphone”, then turn on “Let desktop apps access your microphone”.",
            MicrophoneAccess.Message(Read("Allow", null, null, false, MicrophoneAccess.Capture.Denied), Windows11));
        Assert.Equal(NoDevice, MicrophoneAccess.Message(Read("Allow", null, null, false, MicrophoneAccess.Capture.NotTried, present: false), Windows11));
        Assert.Equal("Windows lets Doom's Magic hear the microphone.", MicrophoneAccess.Message(Read("Allow", null, null, false, MicrophoneAccess.Capture.Opened), Windows11));
    }

    [Fact]
    public void AFailedOpenIsSaidInPlainWordsWithWhatToDo()
    {
        var expected = new Dictionary<MicrophoneAccess.Capture, string>
        {
            [MicrophoneAccess.Capture.Denied] = "Windows refused to open the microphone. Turn it on for apps and desktop apps in Settings → Privacy → Microphone.",
            [MicrophoneAccess.Capture.NoDevice] = "Windows finds no microphone. Connect one, then press the microphone again.",
            [MicrophoneAccess.Capture.InUse] = "Another app is using the microphone. Close it, then press the microphone again.",
            [MicrophoneAccess.Capture.Format] = "The microphone does not record in a format Doom's Magic can use. Choose another input in Settings → System → Sound.",
            [MicrophoneAccess.Capture.Driver] = "The microphone's driver did not respond. Check the input in Settings → System → Sound, then press the microphone again.",
            [MicrophoneAccess.Capture.ServiceStopped] = "The Windows Audio service is not running. Start it in Services, then press the microphone again.",
            [MicrophoneAccess.Capture.NoAnswer] = "The microphone did not answer in time. Check the input in Settings → System → Sound, then press the microphone again.",
            [MicrophoneAccess.Capture.Failed] = "Doom's Magic could not open the microphone. Check the input in Settings → System → Sound, then press the microphone again."
        };
        foreach (var (capture, words) in expected)
        {
            Assert.Equal(words, MicrophoneAccess.Failure(capture, Server2022));
            var readings = Read("Allow", null, null, true, capture);
            if (MicrophoneAccess.Evaluate(readings) == MicrophoneAccess.State.CannotOpen)
            {
                Assert.Equal(words, MicrophoneAccess.Message(readings, Server2022));
                Assert.Equal(words, MicrophoneAccess.Blocked(MicrophoneAccess.State.CannotOpen, capture));
                Assert.Equal("Could not open", MicrophoneAccess.Label(MicrophoneAccess.State.CannotOpen));
            }
        }
        Assert.DoesNotContain(expected.Values, words => words.Contains("waveIn") || words.Contains("Error"));
    }

    [Fact]
    public void WaveInAndWasapiErrorsMapToCauses()
    {
        Assert.Equal(MicrophoneAccess.Capture.Denied, MicrophoneAccess.FromWaveIn(1, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Failed, MicrophoneAccess.FromWaveIn(1, hasDevice: true, allowed: true));
        Assert.Equal(MicrophoneAccess.Capture.NoDevice, MicrophoneAccess.FromWaveIn(1, hasDevice: false));
        Assert.Equal(MicrophoneAccess.Capture.NoDevice, MicrophoneAccess.FromWaveIn(2, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Driver, MicrophoneAccess.FromWaveIn(3, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.InUse, MicrophoneAccess.FromWaveIn(4, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.InUse, MicrophoneAccess.FromWaveIn(12, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Driver, MicrophoneAccess.FromWaveIn(6, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.NoDevice, MicrophoneAccess.FromWaveIn(6, hasDevice: false));
        Assert.Equal(MicrophoneAccess.Capture.Format, MicrophoneAccess.FromWaveIn(8, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Format, MicrophoneAccess.FromWaveIn(32, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Failed, MicrophoneAccess.FromWaveIn(7, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Opened, MicrophoneAccess.FromWaveIn(0, hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Denied, MicrophoneAccess.FromHResult(unchecked((int)0x80070005), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Denied, MicrophoneAccess.FromHResult(unchecked((int)0x80004005), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.InUse, MicrophoneAccess.FromHResult(unchecked((int)0x8889000A), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Format, MicrophoneAccess.FromHResult(unchecked((int)0x88890008), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.NoDevice, MicrophoneAccess.FromHResult(unchecked((int)0x88890004), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.NoDevice, MicrophoneAccess.FromHResult(unchecked((int)0x80070490), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.ServiceStopped, MicrophoneAccess.FromHResult(unchecked((int)0x88890010), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Driver, MicrophoneAccess.FromHResult(unchecked((int)0x8889000F), hasDevice: true));
        Assert.Equal(MicrophoneAccess.Capture.Failed, MicrophoneAccess.FromHResult(unchecked((int)0x80004005), hasDevice: true, allowed: true));
    }

    [Fact]
    public void TheNoteOpensThePageThatFixesIt()
    {
        foreach (var state in new[] { MicrophoneAccess.State.DeviceOff, MicrophoneAccess.State.AppsOff, MicrophoneAccess.State.DesktopAppsOff, MicrophoneAccess.State.Policy })
            Assert.Equal(("privacy-microphone", "Microphone settings"), (MicrophoneAccess.Pane(state), MicrophoneAccess.PaneButton(state)));
        foreach (var state in new[] { MicrophoneAccess.State.NoDevice, MicrophoneAccess.State.CannotOpen })
            Assert.Equal(("sound", "Sound settings"), (MicrophoneAccess.Pane(state), MicrophoneAccess.PaneButton(state)));
        Assert.Equal(PermissionGrant.NeedsSettings, MicrophoneAccess.Grant(MicrophoneAccess.State.CannotOpen));
        Assert.True(MicrophoneAccess.BlocksListening(MicrophoneAccess.State.CannotOpen));
        Assert.False(MicrophoneAccess.SwitchedOff(MicrophoneAccess.State.CannotOpen));
        // A Server whose switches were never set brings the reminder back at launch: a person can turn them on.
        Assert.True((PermissionSnapshot.Empty with { MicrophoneReadings = Read("Allow", null, null, true, MicrophoneAccess.Capture.Denied) }).MicrophoneSwitchedOff);
        Assert.Contains(Desktop10, (PermissionSnapshot.Empty with
        {
            Microphone = PermissionGrant.Denied, MicrophoneReadings = Read("Allow", null, null, true, MicrophoneAccess.Capture.Denied), Build = Server2022
        }).Status(PermissionKind.Microphone).RecoveryHint);
    }
}
