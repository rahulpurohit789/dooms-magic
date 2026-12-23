#if DEBUG
using System.ComponentModel;
using System.Windows.Automation;

namespace DoomsMagic;

// Desktop checks for first-run setup, the permission gates and the model page of Settings.
// They use scripted gates and an in-memory key store, so nothing on the machine is changed.
static class SetupChecks
{
    sealed class ScriptedPermissionClient : PermissionClient
    {
        public bool Screen, Control;
        public PermissionGrant Microphone = PermissionGrant.NotDetermined, Speech = PermissionGrant.NotDetermined,
            Shortcut = PermissionGrant.NeedsSettings;
        public bool Grants = true;
        public MicrophoneAccess.Readings? Readings;
        public readonly List<string> Calls = new();
        public PermissionSnapshot Snapshot(bool requestedScreen,bool requestedControl) =>
            new(Screen,Control,Microphone,Speech,requestedScreen,requestedControl)
                { Shortcut = Shortcut, MicrophoneReadings = Readings, Build = MicrophoneAccess.Build };
        public Task RequestMicrophone() { Calls.Add("mic"); Microphone = Grants ? PermissionGrant.Granted : PermissionGrant.Denied; return Task.CompletedTask; }
        public Task RequestRecognition() { Calls.Add("speech"); Speech = Grants ? PermissionGrant.Granted : PermissionGrant.NeedsSettings; return Task.CompletedTask; }
        public bool RequestAccessibility() { Calls.Add("control"); return Control = Grants; }
        public bool RequestScreenRecording() { Calls.Add("screen"); return Screen = Grants; }
        public bool RequestShortcut() { Calls.Add("shortcut"); if (Grants) Shortcut = PermissionGrant.Granted; return Grants; }
        public void OpenSettings(string pane) => Calls.Add("open "+pane);
        public void RevealAppInExplorer() => Calls.Add("reveal");
        public void RelaunchApp() => Calls.Add("relaunch");
        public void RelaunchElevated() => Calls.Add("elevate");
    }

    sealed class MemoryKeyStore : KeyStore
    {
        public readonly Dictionary<string,string> Entries = new();
        public string Read(string account) => Entries.TryGetValue(account,out var key) ? key : "";
        public void Write(string key,string account) { if (key == "") Entries.Remove(account); else Entries[account] = key; }
    }

    static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject node) continue;
            if (node is T match) yield return match;
            foreach (var deeper in All<T>(node)) yield return deeper;
        }
    }

    static bool Shown(UIElement element)
    {
        for (DependencyObject? node = element;node != null;node = LogicalTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    static Button? Named(DependencyObject root,string name) =>
        All<Button>(root).FirstOrDefault(button => AutomationProperties.GetName(button) == name && Shown(button));

    static bool Says(DependencyObject root,string text) =>
        All<TextBlock>(root).Any(block => block.Text.Contains(text) && Shown(block));

    static void Click(DependencyObject root,string name)
    {
        var button = Named(root,name) ?? throw new Exception("No button named "+name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    /// Whether every visible label, button and field has room and stays inside the window, with the first one that does not.
    static (bool fits,string detail) Layout(Window window)
    {
        if (window.Content is not FrameworkElement view) return (false,"no content");
        window.UpdateLayout();
        int count = 0;
        foreach (var element in All<FrameworkElement>(window))
        {
            if (element is not (TextBlock or Button or TextBox or PasswordBox or ComboBox or CheckBox) || !element.IsVisible) continue;
            if (element is TextBlock { Text: "" }) continue;
            count++;
            string what = element.GetType().Name+" “"+(element is TextBlock block ? block.Text : AutomationProperties.GetName(element))+"”";
            if (element.ActualWidth < 4 || element.ActualHeight < 4) return (false,what+" has no room");
            var corner = element.TransformToAncestor(view).Transform(new Point(0,0));
            if (corner.X < -1 || corner.X+element.ActualWidth > view.ActualWidth+1) return (false,what+" leaves the window");
        }
        return (count > 0,$"{count} parts within {view.ActualWidth:F0} wide");
    }

    static void CheckLayout(Window window,string what)
    {
        var (fits,detail) = Layout(window);
        Checks.Check(fits,fits ? $"{what} lays out with room for everything ({detail})" : $"{what}: {detail}");
    }

    /// Keeps a picture of a window with the check report, on runs that allow Doom's Magic in captures.
    internal static void Snap(Window window,string name)
    {
        if (!Environment.GetCommandLineArgs().Contains("--recordable") || window.Content is not FrameworkElement view) return;
        window.UpdateLayout();
        int width = (int)Math.Ceiling(view.ActualWidth), height = (int)Math.Ceiling(view.ActualHeight);
        if (width <= 0 || height <= 0) return;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White,null,new Rect(0,0,width,height));
            // The brush is pinned to the view's own bounds so padding and empty space stay in the picture.
            context.DrawRectangle(new VisualBrush(view) { Stretch = Stretch.None, ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0,0,width,height) },null,new Rect(0,0,width,height));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        string folder = Path.Combine(Environment.CurrentDirectory,"artifacts");
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder,name+".png"));
        encoder.Save(file);
    }

    static async Task<bool> Until(Func<bool> condition,int milliseconds = 4000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > milliseconds) return false;
            await Task.Delay(25);
        }
        return true;
    }

    [Check]
    static void LiveGatesAnswerFromWindows()
    {
        var defaults = new UserDefaults();
        var client = new LivePermissionClient(defaults) { Launch = _ => { }, Quit = () => { } };
        var clock = Stopwatch.StartNew();
        var snapshot = client.Snapshot(false,false);
        Checks.Check(clock.ElapsedMilliseconds < 6000,"Every permission gate answers without hanging");
        Checks.Check(snapshot.CanTypeCommands && snapshot == client.Snapshot(false,false),"Reading the gates twice gives the same answer");
        Checks.Check(snapshot.ScreenRecording && client.RequestScreenRecording() && snapshot.Grant(PermissionKind.ScreenRecording).IsGranted,
            "Screen capture is reported as available when a capture succeeds");
        Checks.Check(snapshot.CaptureExclusion == (Environment.OSVersion.Version.Build >= 19041),
            "Capture exclusion follows the Windows build");
        Checks.Check(snapshot.Accessibility && client.RequestAccessibility(),"UI Automation and the input desktop are reachable");
        bool? elevated = LivePermissionClient.IsElevated(Environment.ProcessId);
        Checks.Check(elevated != null && (elevated == false || snapshot.ElevatedApps == ""),
            "An administrator Doom's Magic lists no window as out of reach");

        bool device = LivePermissionClient.HasInputDevice();
        var consent = LivePermissionClient.MicrophoneConsent(device);
        Checks.Check(snapshot.InputDevice == device && snapshot.Microphone == consent,
            "Microphone status comes from the Windows consent store and the connected devices");
        if (!device)
        {
            Checks.Check(consent != PermissionGrant.Granted && snapshot.Status(PermissionKind.Microphone).RecoveryHint != null &&
                snapshot.CanTypeCommands,"A missing microphone is reported with a fix while typed prompts stay available");
            Checks.Skip("Opening a microphone: no input device on this machine");
        }

        bool files = LivePermissionClient.HasTranscriber() && LivePermissionClient.HasSpeechModel();
        Checks.Check(snapshot.SpeechRecognition == (files ? PermissionGrant.Granted : PermissionGrant.NotDetermined),
            files ? "Speech runtime files are installed" : "Missing speech files are reported as not set up");
        if (!files) Checks.Skip("Speech runtime present: the Whisper files are not installed on this machine");
        Checks.Check(snapshot.CanUseVoice == (consent.IsGranted && files),"Voice needs the microphone and the speech files together");

        var before = LivePermissionClient.ShortcutRegistered;
        try
        {
            LivePermissionClient.ShortcutRegistered = () => false;
            var taken = client.Snapshot(false,false);
            Checks.Check(!taken.CanUseShortcut && taken.Status(PermissionKind.Shortcut).RecoveryHint!.Contains("Ctrl+Alt+G") &&
                taken.DisabledCapabilities.Contains("Global shortcut"),"A shortcut held by another app is reported with a fix");
            LivePermissionClient.ShortcutRegistered = () => true;
            Checks.Check(client.Snapshot(false,false).CanUseShortcut,"A registered shortcut is reported as enabled");
        }
        finally { LivePermissionClient.ShortcutRegistered = before; }
        Checks.Check(client.Snapshot(false,false).Shortcut.IsGranted,"With the bar open, Ctrl+Alt+G counts as Doom's Magic's own");
    }

    [Check]
    static async Task FixesOpenTheRightPlaces()
    {
        var started = new List<ProcessStartInfo>();
        int quits = 0;
        var defaults = new UserDefaults();
        var client = new LivePermissionClient(defaults) { Launch = started.Add, Quit = () => quits++ };
        string app = Environment.ProcessPath!;
        bool hadRuntime = Directory.Exists(LivePermissionClient.RuntimeFolder);
        try
        {
            client.OpenSettings(PermissionKind.Microphone.SettingsPane);
            Checks.Check(started[^1].FileName == "ms-settings:privacy-microphone" && started[^1].UseShellExecute,
                "Microphone opens the Windows microphone privacy page");
            client.OpenSettings(PermissionKind.SpeechRecognition.SettingsPane);
            Checks.Check(started[^1].FileName == "explorer.exe" && started[^1].ArgumentList.Single() == LivePermissionClient.RuntimeFolder &&
                Directory.Exists(LivePermissionClient.RuntimeFolder),"Speech opens Doom's Magic's runtime folder");
            client.RevealAppInExplorer();
            Checks.Check(started[^1].FileName == "explorer.exe" && started[^1].Arguments == $"/select,\"{app}\"","Reveal selects Doom's Magic in File Explorer");

            client.RelaunchApp();
            Checks.Check(started[^1].FileName == app && !started[^1].UseShellExecute &&
                started[^1].ArgumentList.TakeLast(2).SequenceEqual(new[]{"--after",Environment.ProcessId.ToString()}) && quits == 1,
                "Relaunch starts Doom's Magic directly and tells it to wait for this instance to leave");
            Checks.Check(LivePermissionClient.RelaunchArguments(new[]{"--local","--after","12","C:\\Users\\O’Brien\\a b"},34)
                .SequenceEqual(new[]{"--local","C:\\Users\\O’Brien\\a b","--after","34"}),
                "Relaunch drops an earlier wait and keeps every other argument whole");
            var clock=Stopwatch.StartNew();
            Checks.Check(LivePermissionClient.SingleInstance(Array.Empty<string>()) == null &&
                LivePermissionClient.SingleInstance(new[]{"--after","999999"}) == null && clock.Elapsed < TimeSpan.FromSeconds(10),
                "While a Doom's Magic holds the lock another one does not start, and a relaunch gives up after a bounded wait");
            client.RelaunchElevated();
            Checks.Check(started[^1].FileName == app && started[^1].Verb == "runas" && started[^1].UseShellExecute &&
                started[^1].ArgumentList.TakeLast(2).SequenceEqual(new[]{"--after",Environment.ProcessId.ToString()}) && quits == 2,
                "Run as administrator goes through the Windows consent prompt");
            client.Launch = _ => throw new Win32Exception(1223);
            client.RelaunchElevated();
            client.RelaunchApp();
            client.OpenSettings("display");
            Checks.Check(quits == 2,"Declining the consent prompt leaves this Doom's Magic running");

            // The speech installer may never finish. Setup must move on and say what is missing.
            client.Launch = started.Add;
            started.Clear();
            client.Installer = token => Task.Delay(Timeout.Infinite,token);
            client.InstallTimeout = TimeSpan.FromMilliseconds(150);
            bool files = LivePermissionClient.HasTranscriber() && LivePermissionClient.HasSpeechModel();
            var request = client.RequestRecognition();
            Checks.Check(files || (ReferenceEquals(request,client.RequestRecognition()) && LivePermissionClient.Installing),
                "A second request joins the speech install already running instead of starting another");
            Checks.Check(await Task.WhenAny(request,Task.Delay(5000)) == request,"A stalled speech install does not hold setup up");
            var after = client.Snapshot(false,false);
            Checks.Check(defaults.Bool(PermissionsCoordinator.RequestedSpeechKey) && (files ? after.SpeechRecognition.IsGranted :
                after.SpeechRecognition == PermissionGrant.NeedsSettings && started.Count == 1 &&
                after.Status(PermissionKind.SpeechRecognition).RecoveryHint!.Contains("Get-Media.ps1 -Whisper")),
                "After a failed install the missing speech files are named with the way to add them");

            started.Clear();
            var microphone = client.RequestMicrophone();
            Checks.Check(await Task.WhenAny(microphone,Task.Delay(6000)) == microphone,"Asking for the microphone returns with or without a device");
        }
        finally
        {
            if (!hadRuntime && Directory.Exists(LivePermissionClient.RuntimeFolder) &&
                !Directory.EnumerateFileSystemEntries(LivePermissionClient.RuntimeFolder).Any())
                Directory.Delete(LivePermissionClient.RuntimeFolder);
        }
    }

    static IEnumerable<Window> Open() => Application.Current.Windows.Cast<Window>().Where(window => window.IsVisible);

    static StackPanel? Gate(DependencyObject root,string name) =>
        All<StackPanel>(root).FirstOrDefault(panel => AutomationProperties.GetName(panel) == name && Shown(panel));

    [Check]
    static async Task FirstRunIsOneCalmWindow()
    {
        var defaults = new UserDefaults();
        var client = new ScriptedPermissionClient { Screen = true, Control = true, Microphone = PermissionGrant.Denied,
            Speech = PermissionGrant.Granted, Shortcut = PermissionGrant.Granted, Readings = new(null,null,"Deny",null,true) };
        var coordinator = new PermissionsCoordinator(client,defaults,TimeSpan.FromMilliseconds(20));
        var before = Open().ToHashSet();
        var bar = new Bar(new());
        try
        {
            // A fresh profile: the launch opens one window and nothing else, not even the mark.
            bar.Launch(false,defaults,coordinator);
            await Task.Delay(150);
            var opened = Open().Where(window => !before.Contains(window)).ToList();
            var shown = opened.OfType<AccessSetup>().SingleOrDefault();
            Checks.Check(opened.Count == 1 && shown is { Title: FirstRun.Title } && !bar.IsVisible,
                $"A fresh profile opens exactly one window, “{FirstRun.Title}”, and the mark waits for it ({opened.Count} opened)");
            var welcome = shown!;
            Checks.Check(Says(welcome,FirstRun.Heading) && Says(welcome,FirstRun.Subheading) && Says(welcome,"Ctrl+Alt+G") &&
                FirstRun.Examples.All(example => Says(welcome,FirstRun.Line(example))),
                "It starts with what works now, with no model or key, and what to say or type");
            Checks.Check(Says(welcome,FirstRun.WindowsHeading) && Gate(welcome,"Microphone: Off for desktop apps") != null &&
                Says(welcome,MicrophoneAccess.Step(MicrophoneAccess.State.DesktopAppsOff,MicrophoneAccess.Build)) &&
                Gate(welcome,"Speech files: Installed") != null && Gate(welcome,"Screen capture: On") != null &&
                Gate(welcome,"Desktop control: On") != null && Gate(welcome,"Ctrl+Alt+G: On") != null &&
                Named(welcome,"Open microphone settings") != null,
                "Each gate Windows decides shows its state, the microphone its exact switch and its Settings button");
            Checks.Check(Says(welcome,FirstRun.ModelHeading) && Says(welcome,"Credential Manager") && Named(welcome,"Add a model") != null,
                "A model is offered as optional, with what it adds and where its key stays");
            var start = Named(welcome,"Start");
            Checks.Check(start is { IsDefault: true } && Says(welcome,FirstRun.Again) && Named(welcome,"Skip for now") == null &&
                Named(welcome,"Set up all") == null,"One default Start button closes it, and the tray opens it again");
            double Y(UIElement element) => element.TranslatePoint(new Point(0,0),welcome).Y;
            var first = All<TextBlock>(welcome).First(block => block.Text.Contains(FirstRun.Examples[0].Request));
            var order = All<Button>(welcome).Where(Shown).ToList();
            var mic = Named(welcome,"Open microphone settings")!; var model = Named(welcome,"Add a model")!;
            Checks.Check(Y(first) < Y(mic) && Y(mic) < Y(model) && Y(model) < Y(start!) &&
                order.IndexOf(mic) < order.IndexOf(model) && order.IndexOf(model) < order.IndexOf(start!) &&
                order.All(button => AutomationProperties.GetName(button).Length > 0 && button.Focusable && button.IsTabStop),
                "Examples, Windows, model and Start read top to bottom, Tab follows the same order and every button has a name");
            Snap(welcome,"first-run");
            CheckLayout(welcome,"The first-run window");

            Click(welcome,"Open microphone settings");
            Checks.Check(client.Calls.Last() == "open privacy-microphone","The microphone button opens the microphone privacy page");
            Click(welcome,"Add a model");
            Checks.Check(await Until(() => Open().OfType<Settings>().Any()) && Says(Open().OfType<Settings>().Single(),"Set up your first model") &&
                welcome.IsVisible,"Add a model opens the existing model page and the first-run window stays");
            foreach (var settings in Open().OfType<Settings>().ToList()) settings.Close();

            Checks.Check(AccessSetup.NeedsSetup(defaults),"First run is not done while its window is open");
            Click(welcome,"Start");
            Checks.Check(await Until(() => bar.IsVisible) && !welcome.IsVisible && !AccessSetup.NeedsSetup(defaults) &&
                !Open().OfType<Settings>().Any() && !Open().OfType<AccessSetup>().Any(),
                "Start closes it, shows Doom's Magic and opens no second setup window");

            // Later launches open no window: the mark alone, with a note in the bar while a switch keeps the microphone off.
            var scripted = new MicrophoneChecks.Scripted();
            MicrophoneAccess.Live = scripted;
            bar.Hide();
            bar.Launch(false,defaults,coordinator);
            await Task.Delay(300);
            Checks.Check(bar.IsVisible && bar.MicrophoneNote == "" && !Open().Any(window => !before.Contains(window) && window is not Bar),
                "A later launch with nothing off shows only the mark");
            bar.Hide();
            scripted.Present = false;
            bar.Launch(false,defaults,coordinator);
            await Task.Delay(300);
            Checks.Check(bar.IsVisible && bar.MicrophoneNote == "","A missing microphone is not brought up at every launch");
            bar.Hide();
            scripted.Present = true;
            scripted.DesktopApps = "Deny";
            bar.Launch(false,defaults,coordinator);
            await Until(() => bar.MicrophoneNote != "");
            string step = MicrophoneAccess.Step(MicrophoneAccess.State.DesktopAppsOff,MicrophoneAccess.Build);
            Checks.Check(bar.IsVisible && bar.MicrophoneNote.Contains(step) && bar.Session.Status == "" &&
                !Open().Any(window => !before.Contains(window) && window is not Bar) && Named(bar,"Don’t remind me at launch") != null &&
                Named(bar,"Open microphone settings") != null,
                "A later launch with a microphone switch off opens no window and names the switch in the bar");
            Snap(bar,"launch-microphone-note");
            scripted.DesktopApps = "Allow";
            await bar.RecheckMicrophone();
            Checks.Check(bar.MicrophoneNote == "","Coming back with the switch on clears the note by itself");
            bar.Hide();
            scripted.DesktopApps = "Deny";
            bar.Launch(false,defaults,coordinator);
            await Until(() => bar.MicrophoneNote != "");
            Click(bar,"Don’t remind me at launch");
            Checks.Check(bar.MicrophoneNote == "" && defaults.Bool(FirstRun.RemindersOffKey),"Don’t remind me is remembered");
            bar.Hide();
            bar.Launch(false,defaults,coordinator);
            await Task.Delay(300);
            Checks.Check(bar.MicrophoneNote == "","After Don’t remind me a launch shows no note");
        }
        finally
        {
            MicrophoneAccess.Live = MicrophoneAccess.Windows;
            foreach (var window in Open().Where(window => !before.Contains(window) && window is AccessSetup or Settings).ToList()) window.Close();
            bar.Dispose();
            bar.Hide();
        }

        // From the tray the same window opens once, with Close instead of Start.
        var store = new UserDefaults();
        store.Set(true,AccessSetup.CompletedKey);
        int configured = 0;
        var again = AccessSetup.Present(new Preferences(),() => configured++,store,
            new PermissionsCoordinator(new ScriptedPermissionClient(),store));
        try
        {
            Checks.Check(AccessSetup.Present(new Preferences(),() => configured++) == again,"The window opens once");
            await Task.Delay(100);
            Checks.Check(Named(again,"Close") != null && Named(again,"Start") == null,"Opened again later it closes with Close");
            Click(again,"Add a model");
            Checks.Check(configured == 1 && again.IsVisible,"Add a model asks for the model page only when chosen");
            var automatic = All<CheckBox>(again).Single();
            Checks.Check(automatic.IsChecked == false && !AccessSetup.Automatic(store),"Automatic desktop approval starts off");
            automatic.IsChecked = true;
            automatic.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Checks.Check(AccessSetup.Automatic(store),"Automatic approval changes only through its own switch");
            var refused = new ScriptedPermissionClient { Grants = false };
            var gates = new PermissionsCoordinator(refused,store,TimeSpan.FromMilliseconds(20));
            var fixes = new AccessSetup(() => { },gates,store);
            fixes.Show();
            try
            {
                await Task.Delay(100);
                Click(fixes,"Try Desktop control again");
                await Task.Delay(50);
                Checks.Check(Named(fixes,"Run Doom's Magic as administrator for Desktop control") != null &&
                    Says(fixes,"Windows refused UI Automation"),"Refused desktop control explains why and offers Run as administrator");
                Click(fixes,"Run Doom's Magic as administrator for Desktop control");
                Checks.Check(refused.Calls.Last() == "elevate","Run as administrator asks the client to relaunch elevated");
                Snap(fixes,"first-run-refused");
                CheckLayout(fixes,"The first-run window with refusals");
            }
            finally { fixes.Close(); }
        }
        finally { again.Close(); }
    }

    [Check]
    static async Task ModelPageDiscoversSavesAndTests()
    {
        string folder = Path.Combine(Path.GetTempPath(),"doomsmagic-setup-check-"+Guid.NewGuid().ToString("N"));
        string file = Path.Combine(folder,"profiles.json");
        const string secret = "sk-check-fixture-123456";
        var store = new MemoryKeyStore();
        var permissions = new PermissionsCoordinator(new ScriptedPermissionClient(),new UserDefaults());
        var caps = new ModelCapabilities(new(true,CapabilityProvenance.ApiMetadata),new(true,CapabilityProvenance.ApiMetadata),
            new(true,CapabilityProvenance.Inferred),new(true,CapabilityProvenance.ApiMetadata),new(true,CapabilityProvenance.Inferred),
            new(new[]{ModelPace.Standard},ModelPace.Standard,CapabilityProvenance.Inferred,null));
        var candidates = new[]{"fixture-large","fixture-mini"}.Select(id => new ModelCandidate(id,id.ToUpperInvariant(),Profile.Chat,
            ModelAvailability.Available,caps,CapabilityProvenance.ApiMetadata,128000,new[]{"Listed for this key."},90)).ToArray();
        var recommendation = new ModelRecommendation("fixture-large",Profile.Chat,true,true,"Supports vision and structured actions.",
            new[]{"Pace is inferred from the model family."},CapabilityProvenance.ApiMetadata);
        var catalog = new ModelCatalog(Guid.NewGuid(),Profile.Chat,Profile.Endpoints[Profile.Chat],"https://api.openai.com/v1/models",
            CatalogDiscoveryStatus.Listed,candidates,Array.Empty<DiscoveredTool>(),recommendation,null,"Found 2 compatible models.",
            Array.Empty<string>(),DateTimeOffset.UtcNow,false);
        var keys = new List<string>();
        ProfileSetupModel Model(Preferences library) => new(library,keyStore:store,file:file,
            discoverAction:(_,key,_) => { keys.Add(key); return Task.FromResult(catalog); },
            probeAction:(settings,key,_) => { keys.Add(key); return Task.FromResult(new ProbeResult(ProbeStatus.Verified,settings.Kind,
                settings.Endpoint,settings.Model,200,42,"Verified text and structured JSON action response.",true,CapabilityProvenance.VerifiedProbe)); });

        var prefs = new Preferences();
        Preferences? reported = null;
        int reports = 0;
        var window = new Settings(prefs,new Voice(),false,close:updated => { reported = updated; reports++; },
            model:Model(prefs),permissions:permissions,defaults:new UserDefaults());
        window.Show();
        try
        {
            await Task.Delay(150);
            Checks.Check(Settings.NeedsModelSetup(prefs) && Says(window,"Set up your first model") && Named(window,"Skip for now") != null &&
                Named(window,"Delete model") == null,"A fresh install opens on first model setup with a way to skip");
            Snap(window,"setup-model-fresh");
            CheckLayout(window,"The first model page");
            Checks.Check(Says(window,"Cloud providers need an API key. A model server on this PC needs none."),"The key field says who needs a key");
            Click(window,"Discover models");
            Checks.Check(Says(window,"This provider needs an API key to list its models. Enter one above, or type a model ID yourself.") &&
                keys.Count == 0,"Discover without a key at a cloud endpoint says a key is needed and sends nothing");

            // Typing a key is enough: discovery starts by itself and fills in the model.
            All<PasswordBox>(window).Single().Password = secret;
            Checks.Check(await Until(() => window.Model.Discovery is DiscoveryState.Loaded),"Entering a key starts discovery without a model ID or endpoint");
            var modelID = All<TextBox>(window).Single(box => AutomationProperties.GetName(box) == "Model ID");
            Checks.Check(modelID.Text == "fixture-large" && Says(window,"Recommended: fixture-large") && Says(window,"2 found") &&
                Says(window,"Pace is inferred from the model family."),"The recommendation is chosen and its gaps are explained");
            Checks.Check(!window.Model.Draft.UsesScreen && !window.Model.Draft.AllowActions && Named(window,"Use with screen and actions") != null,
                "Listing a model grants it neither the screen nor desktop actions");
            Click(window,"Use with screen and actions");
            Checks.Check(window.Model.Draft.UsesScreen && window.Model.Draft.AllowActions &&
                Says(window,"Screen Capture is off") && Says(window,"Desktop Control is off") &&
                All<CheckBox>(window).Any(box => box.Content as string == "Allow desktop actions with individual approval" && box.IsChecked == true),
                "Opting in shows the Windows gates that are still off and keeps approval per action");

            Click(window,"Test request");
            Checks.Check(await Until(() => window.Model.Probe is ProbeRunState.Succeeded) && Says(window,"(42 ms) · Verified probe"),
                "The test request reports a verified answer and its latency");
            Snap(window,"setup-model-discovered");
            CheckLayout(window,"The model page after discovery");
            Checks.Check(keys.Count == 2 && keys.All(key => key == secret),"Discovery and the test request use the typed key");

            Click(window,"Save and Use");
            Checks.Check(!window.IsVisible && window.ModelChanged && reports == 1 && reported == prefs,"Save and Use closes Settings with the saved library");
            var active = prefs.Active!;
            Checks.Check(active.Model == "fixture-large" && active.Discovery?.Provenance == CapabilityProvenance.VerifiedProbe &&
                !Settings.NeedsModelSetup(prefs),"The saved model is active with what discovery and the test learned");
            Checks.Check(store.Read(active.Account) == secret && !File.ReadAllText(file).Contains(secret),
                "The key goes to the key store and never to the profiles file");
        }
        finally { window.Close(); }

        // After a restart the profile opens for editing with its key in place.
        var reloaded = Preferences.Load(file);
        var edit = new Settings(reloaded,new Voice(),false,model:Model(reloaded),permissions:permissions,defaults:new UserDefaults());
        edit.ConfirmDelete = () => true;
        edit.Show();
        try
        {
            await Task.Delay(150);
            Checks.Check(Says(edit,"Edit model") && Says(edit,"blank keeps saved key") && Says(edit,"Using saved Credential Manager key.") &&
                Says(edit,"Saved metadata: Verified probe") && Named(edit,"Skip for now") == null && Named(edit,"Delete model") != null,
                "An existing profile opens for editing without asking for its key or model again");
            Snap(edit,"setup-model-edit");
            CheckLayout(edit,"The model page for a saved profile");
            Checks.Check(All<CheckBox>(edit).Any(box => box.Content as string == "Remove saved key" && Shown(box)),
                "A saved key can be removed");

            Click(edit,"+  Add Model");
            Checks.Check(Says(edit,"Add model") && edit.Model.Original == null && Named(edit,"Skip for now") == null,
                "Add Model starts a new profile beside the saved one");
            var kind = All<ComboBox>(edit).First(box => AutomationProperties.GetName(box) == "Provider");
            Checks.Check(kind.Items.Count == Profile.Kinds.Length-1 && !kind.Items.Contains(Profile.Demo),"Every provider but the offline preview can be chosen");
            kind.SelectedItem = Profile.Custom;
            var header = All<TextBox>(edit).Single(box => AutomationProperties.GetName(box) == "Authentication header");
            Checks.Check(edit.Model.Draft.Kind == Profile.Custom && Shown(header) && Says(edit,"Local endpoint — API key optional."),
                "Custom JSON keeps manual entry with its adapter fields and no key");
            Snap(edit,"setup-model-custom");
            CheckLayout(edit,"The model page for Custom JSON");
            kind.SelectedItem = Profile.Chat;
            Checks.Check(!Shown(header),"The adapter fields leave with the custom provider");
            Click(edit,"Save and Use");
            Checks.Check(edit.IsVisible && Says(edit,"Enter a model ID."),"Saving without a model says what is missing and keeps the window open");

            Click(edit,"✓ fixture-large");
            Checks.Check(Says(edit,"Edit model") && edit.Model.Draft.Model == "fixture-large","Switching back selects the saved profile");
            string account = reloaded.Active!.Account;
            Click(edit,"Delete model");
            Checks.Check(!edit.IsVisible && reloaded.Profiles.Count == 0 && store.Read(account) == "" &&
                Preferences.Load(file).Profiles.Count == 0,"Deleting removes the profile and its key");
        }
        finally
        {
            edit.Close();
            if (Directory.Exists(folder)) Directory.Delete(folder,true);
        }
    }
}
#endif
