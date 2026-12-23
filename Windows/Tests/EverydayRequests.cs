using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DoomsMagic;

/// A screen whose front app takes every input and changes after it. Keys are recorded with their modifiers.
sealed class RecordingDriver : DesktopDriver
{
    public readonly List<string> Sent = new();
    public int FrontPid = 42;
    int frame;

    static readonly Dictionary<ushort, string> names = Names();

    static Dictionary<ushort, string> Names()
    {
        var map = new Dictionary<ushort, string>();
        foreach (string name in new[] { "return", "tab", "space", "backspace", "forwarddelete", "escape", "left", "right", "down", "up",
                     "home", "end", "pageup", "pagedown", "equal", "minus" }
                     .Concat(Enumerable.Range(1, 12).Select(i => "f" + i))
                     .Concat(Enumerable.Range('a', 26).Select(c => ((char)c).ToString()))
                     .Concat(Enumerable.Range('0', 10).Select(c => ((char)c).ToString())))
            map.TryAdd(DesktopKeyCode.Code(name)!.Value, name);
        return map;
    }

    public static string Chord(ushort code, KeyModifiers modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(KeyModifiers.Ctrl)) parts.Add("ctrl");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("alt");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("shift");
        if (modifiers.HasFlag(KeyModifiers.Win)) parts.Add("win");
        parts.Add(names.GetValueOrDefault(code, "#" + code));
        return string.Join("+", parts);
    }

    public bool IsAccessibilityTrusted() => true;
    public bool IsScreenCaptureAuthorized() => true;
    public CGRect DisplayBounds(uint id) => new(0, 0, 1000, 800);
    public int? FrontmostPID() => FrontPid;
    public CGPoint? CurrentPointerLocation() => new(10, 10);
    public bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds) => pid == FrontPid;
    public void VerifyHit(CGPoint point, int pid) { }
    public Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token) =>
        Task.FromResult((new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, Enumerable.Repeat((byte)(40 + frame * 60 % 200), 128 * 80).ToArray()));
    void Changed(string what) { Sent.Add(what); frame++; }
    public void PostMouseMove(CGPoint point) { }
    public void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers) =>
        Changed($"click {point.X:F0},{point.Y:F0}");
    public void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers) { }
    public void PostMouseDrag(CGPoint point, PointerButton button) { }
    public void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers) { }
    public void PostScroll(CGPoint point, int deltaY, int deltaX) => Changed("scroll " + deltaY);
    public void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units) =>
        Changed(units.Length > 0 ? "text " + new string(units) : "keys " + Chord(code, modifiers));
    public void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units) { }
    public bool InsertAXText(string text, int pid) { Changed("text " + text); return true; }
}

/// The desktop as a request sees it: one app in front with a Save and a File control, a field that
/// takes text, and the apps Doom's Magic may open. Everything that would change the desktop is recorded.
sealed class MatrixDesktop : ISessionDesktop
{
    public readonly FakeClock Clock = new();
    public readonly List<string> Effects = new();
    public readonly RecordingDriver Driver = new();
    public string Front = "Notepad";
    public string WindowTitle = "Untitled - Notepad";
    public readonly List<FakeControl> Controls = new() { new FakeControl { Name = "Save" }, new FakeControl { Name = "File" } };
    public readonly FakeSelection Field = new();
    public CGSize Size => new(1000, 800);
    public string? ActiveApp => Front;
    public bool MovieMode => false;
    public string? MovieFile => null;
    public bool CanControl { get; set; } = true;
    public bool CanCapture { get; set; } = true;
    public readonly Desktop Screen;
    public MatrixDesktop() => Screen = new Desktop(1, new CGRect(0, 0, 1000, 800), driver: Driver);
    public Desktop Display(Worker worker) => Screen;
    public Workspace Read(Desktop display) => new(42, Front, Front,
        new[] { new AppWindowState(42, 7, new CGRect(0, 0, 1000, 800), WindowTitle) });
    public bool Unchanged(Desktop display) => true;
    public void ReleaseBar(Worker worker) { }
    public void SetBarVisible(Worker worker, bool visible) { }
    public bool InFront(AppTarget target, Desktop display) => false;
    public Task<Result> Open(AppTarget target, Desktop display, CancellationToken token)
    {
        Effects.Add("open " + target.Name);
        return Task.FromResult(new Result("Opened " + target.Name));
    }
    public Task<IReadOnlyList<ISessionControl>> Scan(int pid, Desktop display, string? label, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ISessionControl>>(Controls
            .Where(control => label == null || control.Name.Equals(label, StringComparison.OrdinalIgnoreCase)).ToList());
    public Task<ISessionControl?> Locate(string prompt, Desktop display, int pid, CancellationToken token) =>
        Task.FromResult<ISessionControl?>(Controls.FirstOrDefault(control => prompt.Contains(control.Name)));
    public string Context(IReadOnlyList<ISessionControl> controls, CGRect display) =>
        string.Concat(controls.Select((control, index) => $"\n{index + 1} {control.Role} {control.Name}"));
    public ISessionControl? Target(Step step, IReadOnlyList<ISessionControl> controls, CGRect display) =>
        step.Control is int id && id <= controls.Count ? controls[id - 1] : null;
    public Task<object> Observe(ISessionControl control, Workspace workspace, CancellationToken token) =>
        Task.FromResult<object>(((FakeControl)control).Presses);
    /// Set when no field in front takes typed text.
    public bool NoField;
    public ISessionSelection Selection(int pid, Desktop display) => NoField ? throw new UserIssue(FocusedEdit.NoField) : Field;
    public Task<Result> Perform(Step command, Worker worker, Desktop display, CancellationToken token)
    {
        if (command.Action == "answer") return Task.FromResult(new Result(command.Text));
        Effects.Add(("tool " + command.Action + " " + command.Text).Trim());
        return Task.FromResult(new Result(command.Action == "calculate" ? "Calculated " + command.Text : "Ran " + command.Action));
    }
    public DesktopDisplay Placement(Desktop display) => new(display.Id, display.Bounds, display.Frame);
    public Task<string> SelectedText(Desktop display, CancellationToken token) => Task.FromResult("");
    public void Reveal(string path) { }
    public Task<TranslationResult> Translate(string text, string language, Profile? config, CancellationToken token) =>
        Task.FromResult(new TranslationResult(text, "English", text, null, null));
    public SessionWork OnSide(string prompt, Reply? last, Profile? profile, DesktopDisplay display) =>
        (worker, token) => Task.FromResult(new Result("side"));
    public bool SetFullScreen(bool enabled) => false;
    public Task ShowWindow(int pid, Desktop display, string command, CancellationToken token)
    {
        Effects.Add("window " + command);
        return Task.CompletedTask;
    }
    public TargetFingerprint Fingerprint(string? controlName = null, CGRect? controlFrame = null) =>
        new(42, Front, 7, controlName, controlFrame);
    public ReviewContext ReviewContext(string prompt, Profile? profile, TargetFingerprint target, bool automatic) =>
        new(prompt, profile?.Kind ?? ReviewPolicy.Demo, Front, Front, WindowTitle, TargetFingerprint: target, AutomaticActionsEnabled: automatic);

    /// Everything that changed: input that reached the app, presses, typed edits, apps and tools.
    public IEnumerable<string> Changes =>
        Driver.Sent.Concat(Controls.Where(control => control.Presses > 0).Select(control => "press " + control.Name))
            .Concat(Field.Inserted.Select(text => "text " + text)).Concat(Effects);
}

/// A model endpoint that answers with fixture text in the wire format of one provider type.
sealed class WireModel : HttpMessageHandler
{
    readonly string kind;
    public readonly List<string> Asked = new();
    public readonly Queue<string> Replies = new();
    public string Rest = """{"action":"done","message":"Done"}""";
    public WireModel(string kind) => this.kind = kind;

    public static string Wrap(string kind, string text) => kind switch
    {
        Profile.Anthropic => new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["stop_reason"] = "end_turn"
        }.ToJsonString(),
        Profile.Gemini => new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) }, ["finishReason"] = "STOP"
            })
        }.ToJsonString(),
        Profile.Custom => new JsonObject { ["output"] = text }.ToJsonString(),
        _ => new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
                { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["content"] = text } })
        }.ToJsonString()
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Asked.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(token));
        string text = Replies.Count > 0 ? Replies.Dequeue() : Rest;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Wrap(kind, text)) };
    }
}

/// The matrix runs hundreds of requests, so it runs alone and never slows the tests that measure time.
[CollectionDefinition("Everyday requests", DisableParallelization = true)]
public class EverydayRequestsAlone { }

/// Thirty-two everyday requests run through the real request pipeline for every provider type, each with
/// fixture model replies written by hand in that provider's response format. The fixtures are not
/// recordings of live models. With DOOMSMAGIC_MATRIX_OUT set, the outcomes are written there as tables.
[Collection("Everyday requests")]
public class EverydayRequests
{
    /// What a request should change when it works.
    internal sealed record Request(string Words, string Front, string Effect, string Vision, string Text, string Tools,
        string Prose, string? Small = null, string? TextProse = null);

    static string Shortcut(string name) => $$"""{"action":"shortcut","text":"{{name}}"}""";
    static string Answer(string text) => $$"""{"action":"answer","text":"{{text}}"}""";

    static Request Keys(string words, string front, string chord, string name, string prose) =>
        new(words, front, "keys " + chord, Shortcut(name), Shortcut(name), Shortcut(name), prose,
            Answer("Y" + prose.Replace("I can’t do that on your computer, but y", "").Replace("I can’t control your browser, but y", "")));

    internal static readonly Request[] Requests =
    {
        Keys("close this tab", "Google Chrome", "ctrl+w", "close tab", "I can’t control your browser, but you can press Ctrl+W to close the current tab."),
        Keys("open a new tab", "Google Chrome", "ctrl+t", "new tab", "I can’t control your browser, but you can press Ctrl+T to open a new tab."),
        Keys("open a new window", "Google Chrome", "ctrl+n", "new window", "I can’t control your browser, but you can press Ctrl+N to open a new window."),
        Keys("reopen closed tab", "Google Chrome", "ctrl+shift+t", "reopen tab", "I can’t control your browser, but you can press Ctrl+Shift+T to reopen it."),
        Keys("next tab", "Google Chrome", "ctrl+tab", "next tab", "I can’t control your browser, but you can press Ctrl+Tab to go to the next tab."),
        Keys("go back", "Google Chrome", "alt+left", "back", "I can’t control your browser, but you can press Alt+Left to go back."),
        Keys("refresh the page", "Google Chrome", "f5", "refresh", "I can’t control your browser, but you can press F5 to refresh."),
        new("scroll down", "Google Chrome", "scroll -360", """{"action":"scroll","x":0.5,"y":0.5,"pixels":-360}""",
            Shortcut("scroll down"), Shortcut("scroll down"), "I can’t scroll for you, but you can use the mouse wheel or Page Down.",
            Answer("Use the mouse wheel or press Page Down.")),
        new("scroll up", "Google Chrome", "scroll 360", """{"action":"scroll","x":0.5,"y":0.5,"pixels":360}""",
            Shortcut("scroll up"), Shortcut("scroll up"), "I can’t scroll for you, but you can use the mouse wheel or Page Up.",
            Answer("Use the mouse wheel or press Page Up.")),
        Keys("scroll to the top", "Google Chrome", "ctrl+home", "top", "I can’t do that on your computer, but you can press Ctrl+Home to go to the top."),
        new("type hello world", "Notepad", "text hello world", """{"action":"type","text":"hello world"}""",
            """{"action":"type","text":"hello world"}""", """{"action":"type","text":"hello world"}""",
            "I can’t type on your computer, but you can type hello world yourself.", Answer("Type hello world into the document.")),
        new("press enter", "Notepad", "keys return", """{"action":"key","text":"return"}""", Shortcut("enter"), Shortcut("enter"),
            "I can’t press keys for you. Press Enter on your keyboard.", Answer("Press the Enter key.")),
        new("press escape", "Google Chrome", "keys escape", """{"action":"key","text":"escape"}""", Shortcut("escape"), Shortcut("escape"),
            "I can’t press keys for you. Press Esc on your keyboard.", Answer("Press the Esc key.")),
        new("click Save", "Notepad", "press Save", """{"action":"click","control":1}""", """{"action":"click","text":"Save"}""",
            """{"action":"click","text":"Save"}""", "I can’t click for you, but the Save button is in the toolbar.", Answer("Click the Save button.")),
        new("click File in Notepad", "Notepad", "press File", """{"action":"click","control":2}""", """{"action":"click","text":"File"}""",
            """{"action":"click","text":"File"}""", "I can’t click for you, but File is at the top left of Notepad.", Answer("Click File at the top left.")),
        new("switch to Notepad", "Google Chrome", "open Notepad", """{"action":"open","text":"Notepad"}""", """{"action":"open","text":"Notepad"}""",
            """{"action":"open","text":"Notepad"}""", "I can’t switch apps for you. Click Notepad on the taskbar.", Answer("Click Notepad on the taskbar.")),
        new("open Calculator", "Google Chrome", "open Calculator", """{"action":"open","text":"Calculator"}""", """{"action":"open","text":"Calculator"}""",
            """{"action":"open","text":"Calculator"}""", "I can’t open apps for you. Search for Calculator in the Start menu.", Answer("Open Calculator from the Start menu.")),
        new("Open Calculator and add 2 and 2", "Google Chrome", "tool calculate 2+2", """{"action":"calculate","text":"2+2"}""",
            """{"action":"calculate","text":"2+2"}""", """{"action":"calculate","text":"2+2"}""", "2 + 2 is 4. Open Calculator to check it.",
            Answer("2 plus 2 is 4.")),
        Keys("close this window", "Notepad", "alt+f4", "close window", "I can’t do that on your computer, but you can press Alt+F4 to close the window."),
        new("minimize this window", "Notepad", "window minimize", Shortcut("minimize window"), Shortcut("minimize window"), Shortcut("minimize window"),
            "I can’t do that on your computer, but you can click the minimize button at the top right.", Answer("Click the minimize button at the top right.")),
        new("maximize this window", "Notepad", "window maximize", Shortcut("maximize window"), Shortcut("maximize window"), Shortcut("maximize window"),
            "I can’t do that on your computer, but you can double-click the title bar.", Answer("Double-click the title bar.")),
        Keys("copy that", "Notepad", "ctrl+c", "copy", "I can’t do that on your computer, but you can press Ctrl+C to copy."),
        Keys("paste", "Notepad", "ctrl+v", "paste", "I can’t do that on your computer, but you can press Ctrl+V to paste."),
        Keys("cut", "Notepad", "ctrl+x", "cut", "I can’t do that on your computer, but you can press Ctrl+X to cut."),
        Keys("select all", "Notepad", "ctrl+a", "select all", "I can’t do that on your computer, but you can press Ctrl+A to select everything."),
        Keys("undo", "Notepad", "ctrl+z", "undo", "I can’t do that on your computer, but you can press Ctrl+Z to undo."),
        Keys("redo", "Notepad", "ctrl+y", "redo", "I can’t do that on your computer, but you can press Ctrl+Y to redo."),
        Keys("save", "Notepad", "ctrl+s", "save", "I can’t do that on your computer, but you can press Ctrl+S to save."),
        Keys("find hello", "Google Chrome", "ctrl+f", "find", "I can’t control your browser, but you can press Ctrl+F and type hello."),
        Keys("zoom in", "Google Chrome", "ctrl+equal", "zoom in", "I can’t control your browser, but you can press Ctrl and Plus to zoom in."),
        new("what is on my screen", "Notepad", "answer", """{"action":"done","message":"Notepad is open with a short note."}""",
            """{"action":"screen"}""", Answer("I can’t see your screen."),
            "Notepad is open with a short note.", Answer("I can’t see your screen."), "I can’t see your screen."),
        Keys("delete the last word", "Notepad", "ctrl+backspace", "delete word", "I can’t do that on your computer, but you can press Ctrl+Backspace."),
    };

    /// A provider type as the person set it up, and which reply family its contract asks for.
    internal sealed record ProviderType(string Title, Profile? Profile, string Family);

    internal static readonly ProviderType[] Types =
    {
        new("No model (offline)", null, "none"),
        new("OpenAI compatible, screen context and desktop actions on",
            new Profile { Kind = Profile.Chat, Model = "gpt-4o", ScreenContext = true, Control = true }, "vision"),
        new("OpenAI compatible, new profile defaults (screen context off, desktop actions off)",
            new Profile { Kind = Profile.Chat, Model = "gpt-4o" }, "text"),
        new("Anthropic Messages, screen context and desktop actions on",
            new Profile { Kind = Profile.Anthropic, Endpoint = Profile.Endpoints[Profile.Anthropic], Model = "claude-sonnet-4", ScreenContext = true, Control = true }, "vision"),
        new("Gemini, screen context and desktop actions on",
            new Profile { Kind = Profile.Gemini, Endpoint = Profile.Endpoints[Profile.Gemini], Model = "gemini-2.5-pro", ScreenContext = true, Control = true }, "vision"),
        new("Custom JSON, screen context and desktop actions on",
            new Profile { Kind = Profile.Custom, Endpoint = Profile.Endpoints[Profile.Custom], Path = "output", ScreenContext = true, Control = true }, "vision"),
        new("Windows tools", new Profile { Kind = Profile.Tools, Endpoint = Profile.Endpoints[Profile.Tools], Model = "qwen2.5-7b-instruct" }, "tools"),
        new("--local loopback profile", Profile.Local, "tools"),
    };

    internal static readonly string[] Shapes = { "action", "prose", "wrapped", "small" };

    internal sealed record Outcome(string Kind, string Review, string Shown, int Asked)
    {
        public string Cell
        {
            get
            {
                string where = Asked == 0 ? "local" : Asked == 1 ? "model" : $"model ×{Asked}";
                string review = Review.Length == 0 ? "" : $" · review “{Review}”";
                return $"{Kind} ({where}){review} → “{Shown.Replace("\n", " ").Replace("|", "/")}”";
            }
        }
    }

    static string Fixture(Request request, string family, string shape)
    {
        string action = family switch { "vision" => request.Vision, "text" => request.Text, _ => request.Tools };
        return shape switch
        {
            "action" => action,
            "prose" => family is "text" or "tools" ? request.TextProse ?? request.Prose : request.Prose,
            "wrapped" => "Sure! Here is the action:\n```json\n" + action + "\n```\nLet me know if you need anything else.",
            _ => request.Small ?? Answer(request.Prose)
        };
    }

    /// A session on the matrix desktop that asks the given profile, answered by a fixture model in its wire format.
    internal static (Session Session, MatrixDesktop Desktop, WireModel Model) Make(Profile? profile, string front = "Notepad")
    {
        var desktop = new MatrixDesktop { Front = front, WindowTitle = front == "Notepad" ? "Untitled - Notepad" : "New Tab - " + front };
        var narration = new SpeechOutput(new SpeechSettings(), new UserDefaults(), () => Task.FromResult<SpeechSynthesizing>(new FakeVoice()),
            new FakeVoice(), cooldown: TimeSpan.Zero);
        var session = new Session(desktop, new FakeSpeech(), new Preferences(), new UserDefaults(), narration: narration)
        {
            LaunchSettings = profile,
            Sleep = desktop.Clock.Sleep,
            Now = () => desktop.Clock.Now,
            Display = new DesktopDisplay(1, new CGRect(0, 0, 1000, 800), new CGRect(0, 0, 1000, 800)),
            Topology = Sessions.Displays(false),
            Apps = () => AppCatalog.Merged(Array.Empty<AppEntry>(), Array.Empty<AppEntry>(), AppCatalog.BuiltInKnown)
        };
        var model = new WireModel(profile?.Kind ?? Profile.Chat);
        session.LoadProvider = (settings, token) => Task.FromResult(new Provider(settings, "fixture", new HttpClient(model)));
        return (session, desktop, model);
    }

    /// Submits a request and lets it finish, allowing every review, or declining it. Returns the review texts in order.
    internal static async Task<List<string>> Drive(Session session, MatrixDesktop desktop, string words, bool allow = true,
        Action<int>? beforeAllowing = null)
    {
        session.Submit(words);
        var worker = session.Current;
        var reviews = new List<string>();
        for (int i = 0; i < 600 && (worker.Running || session.Pending != null); i++)
        {
            if (session.Pending is { } pending)
            {
                reviews.Add(pending.Message);
                beforeAllowing?.Invoke(reviews.Count);
                if (allow) session.Approve();
                else session.DenyReview();
            }
            desktop.Clock.Advance(100);
            await Task.Delay(1);
        }
        return reviews;
    }

    internal static Outcome Run(ProviderType type, Request request, string shape)
    {
        Outcome? outcome = null;
        MainActor.Run(async () =>
        {
            var (session, desktop, model) = Make(type.Profile, request.Front);
            string fixture = Fixture(request, type.Family, shape);
            // A model that keeps to one shape answers the same way when asked again.
            model.Replies.Enqueue(fixture);
            if (shape is "prose" or "small") model.Rest = fixture;
            var reviews = await Drive(session, desktop, request.Words);
            var worker = session.Current;
            string review = reviews.FirstOrDefault() ?? "";
            var changes = desktop.Changes.ToList();
            string shown = worker.Error ?? session.Reply?.Text ?? session.Status;
            string kind;
            if (request.Effect == "answer")
                kind = changes.Count > 0 ? "wrong" : shown.Contains("Notepad is open") ? "works" : "refuses";
            else if (changes.Count == 0) kind = "refuses";
            else kind = changes[0] == request.Effect ? "works" : "wrong";
            outcome = new Outcome(kind, review, shown.Length == 0 ? "(nothing)" : shown, model.Asked.Count);
            session.Stop();
        });
        return outcome!;
    }

    internal static Dictionary<(string Type, string Words, string Shape), Outcome> RunAll()
    {
        var results = new Dictionary<(string, string, string), Outcome>();
        foreach (var type in Types)
            foreach (var request in Requests)
                foreach (string shape in ShapesFor(type))
                    results[(type.Title, request.Words, shape)] = Run(type, request, shape);
        return results;
    }

    internal static string[] ShapesFor(ProviderType type) => type.Family switch
    {
        "none" => new[] { "action" },
        "tools" => Shapes,
        _ => Shapes[..3]
    };

    internal static string Markdown(Dictionary<(string Type, string Words, string Shape), Outcome> results)
    {
        var text = new StringBuilder();
        text.AppendLine("Model replies in these tables are fixtures written by hand in each provider's response format. They are not recordings of live models.");
        text.AppendLine();
        foreach (var type in Types)
        {
            var shapes = ShapesFor(type);
            text.AppendLine($"### {type.Title}");
            text.AppendLine();
            string Header(string shape) => shape switch
            {
                "action" => type.Family == "none" ? "Outcome (no model is asked)" : "Fixture: well-formed action",
                "prose" => "Fixture: prose reply",
                "wrapped" => "Fixture: action in a ```json fence with a sentence around it",
                _ => "Fixture: small local text model (explains in an answer)"
            };
            text.AppendLine("| Request | " + string.Join(" | ", shapes.Select(Header)) + " |");
            text.AppendLine("|---|" + string.Concat(shapes.Select(_ => "---|")));
            foreach (var request in Requests)
                text.AppendLine($"| {request.Words} | " + string.Join(" | ", shapes.Select(shape => results[(type.Title, request.Words, shape)].Cell)) + " |");
            var counts = shapes.SelectMany(shape => Requests.Select(request => results[(type.Title, request.Words, shape)].Kind))
                .GroupBy(kind => kind).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}");
            text.AppendLine();
            text.AppendLine("Totals: " + string.Join(", ", counts));
            text.AppendLine();
        }
        return text.ToString();
    }

    // The outcome of every request in order, one letter each: W works, R refuses with a message, X does something else.
    // The requests that refuse are the ones no fixture can make work: two steps with no model, a question about the
    // screen without screen context, words that answer instead of acting, and "zoom in", which local profiles keep for the movie editor.
    static readonly Dictionary<(string Type, string Shape), string> expected = new()
    {
        [("No model (offline)", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRRW",
        [("OpenAI compatible, screen context and desktop actions on", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("OpenAI compatible, screen context and desktop actions on", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRWW",
        [("OpenAI compatible, screen context and desktop actions on", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("OpenAI compatible, new profile defaults (screen context off, desktop actions off)", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWRW",
        [("OpenAI compatible, new profile defaults (screen context off, desktop actions off)", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRRW",
        [("OpenAI compatible, new profile defaults (screen context off, desktop actions off)", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWRW",
        [("Anthropic Messages, screen context and desktop actions on", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("Anthropic Messages, screen context and desktop actions on", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRWW",
        [("Anthropic Messages, screen context and desktop actions on", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("Gemini, screen context and desktop actions on", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("Gemini, screen context and desktop actions on", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRWW",
        [("Gemini, screen context and desktop actions on", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("Custom JSON, screen context and desktop actions on", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("Custom JSON, screen context and desktop actions on", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRWW",
        [("Custom JSON, screen context and desktop actions on", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW",
        [("Windows tools", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWRRW",
        [("Windows tools", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRRW",
        [("Windows tools", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWRRW",
        [("Windows tools", "small")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRRW",
        [("--local loopback profile", "action")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWRRW",
        [("--local loopback profile", "prose")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRRW",
        [("--local loopback profile", "wrapped")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWRRW",
        [("--local loopback profile", "small")] = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWRRRW",
    };

    static string Codes(Dictionary<(string Type, string Words, string Shape), Outcome> results, string type, string shape) =>
        string.Concat(Requests.Select(request => results[(type, request.Words, shape)].Kind switch { "works" => 'W', "refuses" => 'R', _ => 'X' }));

    [Fact]
    public void EveryRequestOnEveryProviderTypeHasTheExpectedOutcome()
    {
        var results = RunAll();
        if (Environment.GetEnvironmentVariable("DOOMSMAGIC_MATRIX_OUT") is { Length: > 0 } file)
            File.WriteAllText(file, Markdown(results));
        Assert.All(results.Values, outcome => Assert.NotEqual("", outcome.Shown));
        var actual = Types.SelectMany(type => ShapesFor(type).Select(shape => (type.Title, shape, Codes(results, type.Title, shape)))).ToList();
        Assert.True(actual.All(item => expected.GetValueOrDefault((item.Title, item.shape)) == item.Item3),
            string.Join("\n", actual.Select(item => $"[(\"{item.Title}\", \"{item.shape}\")] = \"{item.Item3}\",")));
    }
}
