using System.Windows.Automation;

namespace DoomsMagic;

// A microphone Windows keeps off is said in the bar itself: the status says what happened, a note below it names
// the exact switch with a button to its page of Settings. No window opens for it, and it clears by itself.
sealed partial class Bar
{
    Border? microphone;
    readonly TextBlock microphoneWords = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 360,
        Margin = new(8,2,4,2), VerticalAlignment = VerticalAlignment.Center, Foreground = Ink("#171A20") };
    Button? microphoneDismiss, microphoneSettings;
    // What the status says while the microphone is off, the page its button opens, and the defaults a launch
    // reminder is turned off in.
    string? blocked;
    string microphonePane = MicrophoneAccess.SettingsPane;
    UserDefaults? reminders;
    bool opening, restart;

    /// Starts Doom's Magic again, as the note offers when Windows keeps refusing after a switch was turned on. Checks replace it.
    internal Action RestartApp = () => new LivePermissionClient().RelaunchApp();

    /// Opens a page of Settings. Checks replace it to see which page would open.
    internal Action<string> OpenSettingsPage = pane => new LivePermissionClient().OpenSettings(pane);

    /// The note, or nothing while the microphone works.
    internal string MicrophoneNote => microphone?.Visibility == Visibility.Visible ? microphoneWords.Text : "";

    Border MicrophoneHint()
    {
        AutomationProperties.SetName(microphoneWords,"Microphone note");
        var settings = microphoneSettings = Btn("Microphone settings",() =>
        {
            if (restart) RestartApp();
            else OpenSettingsPage(microphonePane);
        });
        settings.BorderThickness = new(1);
        settings.BorderBrush = Ink("#C9D1DB");
        settings.FontSize = 13;
        settings.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(settings,"Open microphone settings");
        microphoneDismiss = Glyph("\uE711",DismissMicrophone,"Dismiss microphone note");
        microphoneDismiss.VerticalAlignment = VerticalAlignment.Center;
        var note = Pill(Row(microphoneWords,settings,microphoneDismiss),"#F2FFF8EC",6);
        note.CornerRadius = new(14);
        note.Margin = new(0,4,0,0);
        note.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(note,"Microphone is off");
        // A refusal that only shows when listening starts still gets the note with its switch.
        if (primary == this)
        {
            Action refused = () => Dispatcher.BeginInvoke(async () =>
            {
                var readings = await Task.Run(() => MicrophoneAccess.Read(fresh: true));
                if (MicrophoneAccess.BlocksListening(MicrophoneAccess.Evaluate(readings))) ShowMicrophone(readings,null);
            });
            WindowsMicrophone.Refused += refused;
            Closed += (_,_) => WindowsMicrophone.Refused -= refused;
        }
        return note;
    }

    /// Windows decides whether desktop apps hear the microphone. While it says no, pressing the microphone button
    /// shows why and where to turn it on, instead of a Listening that would never hear anything. A switch never set
    /// is checked afresh by opening the microphone once, off the interface thread.
    async Task<bool> MicrophoneOff()
    {
        if (Program.Option("--voice-file") != null) return false;
        var readings = await Task.Run(() => MicrophoneAccess.Read(fresh: true));
        var access = MicrophoneAccess.Evaluate(readings);
        if (!MicrophoneAccess.BlocksListening(access))
        {
            // Refused earlier in this run and switched on since: Windows may not let this process in at once, so the
            // microphone is opened again, with one more try after a short wait, before listening is promised.
            if (MicrophoneAccess.AfterRefusal(readings) && !await Task.Run(MicrophoneAccess.OpensAgain))
            {
                session.Status = blocked = MicrophoneAccess.NotYet;
                ShowRestart();
                return true;
            }
            HideMicrophone();
            return false;
        }
        session.Status = blocked = MicrophoneAccess.Blocked(access,readings.Probe);
        ShowMicrophone(readings,null);
        return true;
    }

    /// The microphone button: listening starts only once Windows has said it may.
    async void ListenWhenAllowed()
    {
        if (opening) return;
        opening = true;
        try
        {
            if (!session.Listening && await MicrophoneOff()) return;
            session.Select(assistant);
            session.ToggleMic();
        }
        finally { opening = false; }
    }

    /// Shows the note. A note shown at launch can be turned off for later launches, one after a press only dismissed.
    void ShowMicrophone(MicrophoneAccess.Readings readings, UserDefaults? launch)
    {
        if (microphone == null || microphoneDismiss == null) return;
        reminders = launch;
        Describe(readings);
        string tip = launch != null ? "Don’t remind me at launch" : "Dismiss";
        microphoneDismiss.ToolTip = tip;
        AutomationProperties.SetName(microphoneDismiss,launch != null ? tip : "Dismiss microphone note");
        microphone.Visibility = Visibility.Visible;
    }

    // Windows still refuses although the switch is on: what fixes it now is starting Doom's Magic again.
    void ShowRestart()
    {
        if (microphone == null || microphoneSettings == null || microphoneDismiss == null) return;
        reminders = null;
        restart = true;
        microphoneWords.Text = MicrophoneAccess.NotYet;
        microphoneSettings.Content = "Restart Doom's Magic";
        AutomationProperties.SetName(microphoneSettings,"Restart Doom's Magic");
        microphoneDismiss.ToolTip = "Dismiss";
        AutomationProperties.SetName(microphoneDismiss,"Dismiss microphone note");
        microphone.Visibility = Visibility.Visible;
    }

    // The words and the button follow the state: the privacy page for a switch, the sound page for the device.
    void Describe(MicrophoneAccess.Readings readings)
    {
        restart = false;
        var access = MicrophoneAccess.Evaluate(readings);
        microphoneWords.Text = MicrophoneAccess.Message(readings,MicrophoneAccess.Build);
        microphonePane = MicrophoneAccess.Pane(access);
        if (microphoneSettings == null) return;
        microphoneSettings.Content = MicrophoneAccess.PaneButton(access);
        AutomationProperties.SetName(microphoneSettings,"Open "+MicrophoneAccess.PaneButton(access).ToLowerInvariant());
    }

    void HideMicrophone()
    {
        if (microphone != null) microphone.Visibility = Visibility.Collapsed;
        if (blocked != null && session.Status == blocked) session.Status = "";
        blocked = null;
        reminders = null;
    }

    void DismissMicrophone()
    {
        reminders?.Set(true,FirstRun.RemindersOffKey);
        HideMicrophone();
    }

    /// Looks again when Doom's Magic comes back to the front, which is when a person returns from Settings: what the
    /// last open said is forgotten, and a note in the bar is checked afresh.
    internal async Task RecheckMicrophone()
    {
        MicrophoneAccess.Forget();
        AccessSetup.Recheck();
        var showing = agents.Where(bar => bar.microphone?.Visibility == Visibility.Visible || bar.blocked != null).ToList();
        if (showing.Count == 0) return;
        var readings = await Task.Run(() => MicrophoneAccess.Read(fresh: true));
        foreach (var bar in showing)
        {
            if (!MicrophoneAccess.BlocksListening(MicrophoneAccess.Evaluate(readings))) bar.HideMicrophone();
            // Another switch may still be off: the note follows what Windows says now.
            else bar.Describe(readings);
        }
    }
}
