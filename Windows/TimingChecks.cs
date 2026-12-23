#if DEBUG
namespace DoomsMagic;

static partial class ProviderChecks
{
    const string TimedKey = "timing-fixture-key";

    // A run timed the way a person times one: typed requests through a real bar, a model request over a real
    // socket with the display's JPEG, a reviewed request allowed after a pause, and a sentence Windows reads into
    // a recording, heard by the Windows recognizer and written with its words. The logs go to artifacts, where the CI
    // log prints them.
    [Check]
    static async Task ATimedRunWritesEachMarkInOrder()
    {
        string folder = Path.Combine(Environment.CurrentDirectory,"artifacts");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder,"timings-ci.txt");
        File.WriteAllText(file,"# CI-runner numbers: a GitHub windows-2022 VM, a loopback model fixture with fixed token counts, " +
            "and Windows speech hearing a recording Windows read aloud\n");
        string wordsFile = Path.Combine(folder,"timings-ci-words.txt");
        File.WriteAllText(wordsFile,"# CI-runner numbers with --timings-text: the words are a sentence Windows read aloud, as its recognizer heard it\n");
        const string answer = """
            {"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"A fixture reply.\"}"}}],
             "usage":{"prompt_tokens":1532,"completion_tokens":48,"prompt_tokens_details":{"cached_tokens":0}}}
            """;
        using var server = new Loopback((_,_) => (200,answer,null,0));
        var vision = new Profile { Kind=Profile.Chat, Endpoint=server.Origin+"/v1/chat/completions", Model="fixture-vision",
            ScreenContext=true, KeyScope=Guid.NewGuid() };
        var text = vision with { Model="fixture-text", ScreenContext=false };
        string[] typed = { "Can you hear me?", "Open Notepad", "What is on screen?", "Show my task history" };
        const string sentence = "Please describe the weather in Paris today.";
        var notepads = Process.GetProcessesByName("notepad").Select(app => app.Id).ToHashSet();
        var previous = Timings.Active;
        var timings = Timings.Open(new[] { "--timings",file })!;
        Timings.Active = timings;
        var bar = new Bar(new());
        string? recording = null;
        Timings? words = null;
        bool spoken = false, captured = false;
        try
        {
            Vault.Save(vision.Account,TimedKey);
            bar.Open(expand:false);
            var session = bar.Session;
            Checks.Check(session.Timing == timings,"A session made while Doom's Magic runs with --timings records into its file");
            async Task Run(string words)
            {
                session.Submit(words);
                await Checks.Until(() => session.Pending != null || !session.Running,30000);
            }
            await Run(typed[0]);
            await Run(typed[1]);
            session.LaunchSettings = vision;
            captured = session.Desktop.CanCapture;
            await Run(typed[2]);
            await Run(typed[3]);
            Checks.Check(session.Pending != null,"Showing the task history asks first");
            // The person reads the review before choosing Allow once.
            await Task.Delay(400);
            session.Approve();
            await Checks.Until(() => !session.Running,30000);

            if (!Speech.IsAvailable) Checks.Skip("No Windows speech recognizer is installed here, so no spoken request was timed");
            else if ((recording = VoiceChecks.Say(sentence)) == null) Checks.Skip("Windows has no voice to read a recording here, so no spoken request was timed");
            else
            {
                var sounds = new SoundMonitor();
                var listener = bar.Listener(new Speech(sounds,new WindowsSpeechBackend(recording)),sounds);
                listener.LaunchSettings = text;
                listener.Timing = words = Timings.Open(new[] { "--timings",wordsFile,"--timings-text" })!;
                listener.ToggleMic();
                spoken = await Checks.Until(() => listener.Workers.Any(worker => !worker.Running && (worker.Result != null || worker.Error != null)),40000);
                string unfinished = listener.Status + " " + listener.Draft;
                listener.Stop();
                if (!spoken) Checks.Skip("The Windows recognizer heard no complete request in the recording: " + unfinished);
            }
        }
        finally
        {
            Vault.Save(vision.Account,"");
            Timings.Active = previous;
            bar.Dispose();
            bar.Hide();
            timings.Dispose();
            words?.Dispose();
            foreach (var app in Process.GetProcessesByName("notepad"))
                if (!notepads.Contains(app.Id))
                    try { app.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (recording != null) File.Delete(recording);
        }

        var lines = File.ReadAllLines(file).Where(line => !line.StartsWith('#')).ToList();
        string all = string.Join("\n",lines);
        Checks.Check(!all.Contains(TimedKey) && !all.Contains("Bearer") && typed.Append(sentence).Append("A fixture reply").All(words => !all.Contains(words)),
            "Without --timings-text the file holds no key, no header and none of the words typed, heard or replied");
        var requests = lines.Select(line => System.Text.RegularExpressions.Regex.Match(line," req=(\\d+) ")).Where(match => match.Success)
            .Select(match => int.Parse(match.Groups[1].Value)).Distinct().ToList();
        List<string> Marks(int request, List<string>? log = null) => (log ?? lines).Where(line => line.Contains($" req={request} mark="))
            .Select(line => line.Split(' ').First(field => field.StartsWith("mark="))[5..]).ToList();
        string Summary(int request, List<string>? log = null) =>
            (log ?? lines).Last(line => line.Contains($" req={request} ") && !line.Contains(" mark="))[25..];
        string Field(int request, string mark, string name, List<string>? log = null) =>
            (log ?? lines).First(line => line.Contains($" req={request} mark={mark} ")).Split(' ').First(field => field.StartsWith(name+"="))[(name.Length+1)..];
        foreach (int request in requests)
        {
            var marks = Marks(request);
            var times = lines.Where(line => line.Contains($" req={request} mark="))
                .Select(line => long.Parse(line.Split(' ').First(field => field.StartsWith("ms_since_")).Split('=')[1])).ToList();
            Checks.Check(marks.Count > 0 && marks[0] is "sent" or "speech_end" or "start" && marks[^1] is "reply" or "end" &&
                times.SequenceEqual(times.Order()) && lines.Count(line => line.Contains($" req={request} ") && !line.Contains(" mark=")) == 1,
                $"Request {request} starts its clock, never goes back and ends with one summary · {Summary(request)}");
        }
        int Find(params string[] wanted) => requests.FirstOrDefault(request => wanted.All(Marks(request).Contains));
        int model = Find("model_call","plan","reply");
        Checks.Check(model != 0 && Field(model,"plan","route") == "model" && Field(model,"model_call","provider") == "openai-compatible" &&
            Field(model,"model_call","in_tok") == "1532" && Field(model,"model_call","out_tok") == "48" &&
            (!captured || long.Parse(Field(model,"model_call","jpeg_bytes")) > 1000),
            "A typed model request is timed from sent to reply, with its HTTP round trip, bytes, JPEG and reported tokens · CI runner: " +
            (model == 0 ? "none" : Summary(model)));
        int reviewed = Find("review","approved","action","reply");
        Checks.Check(reviewed != 0 && Marks(reviewed).SkipWhile(mark => mark != "review").Take(3).SequenceEqual(new[] { "review","approved","action" }) &&
            long.Parse(Field(reviewed,"approved","wait_ms")) >= 400,
            "A reviewed request marks the review, the person's wait and the action after Allow once · CI runner: " +
            (reviewed == 0 ? "none" : Summary(reviewed)));
        int opened = Find("action","reply");
        Checks.Check(requests.Any(request => Marks(request).SequenceEqual(new[] { "sent","task","plan","reply" }) && Field(request,"plan","route") == "offline") &&
            opened != 0,"Offline requests are planned at once and an opened app is an action · CI runner: " + (opened == 0 ? "none" : Summary(opened)));
        if (!spoken) return;
        var heard = File.ReadAllLines(wordsFile).Where(line => !line.StartsWith('#')).ToList();
        string transcript = heard.FirstOrDefault(line => line.Contains(" mark=transcript ")) ?? "";
        int voice = transcript.Length == 0 ? 0 : int.Parse(System.Text.RegularExpressions.Regex.Match(transcript," req=(\\d+) ").Groups[1].Value);
        Checks.Check(voice != 0 && Marks(voice,heard).Take(3).SequenceEqual(new[] { "speech_end","transcript","task" }) &&
            Field(voice,"speech_end","recogniser",heard) == "windows-speech" && heard.Any(line => line.Contains(" mark=listening ms_since_mic_on=")),
            "A spoken request is timed from the end of speech the pause detector decided on · CI runner: " + (voice == 0 ? "none" : Summary(voice,heard)));
        Checks.Check(transcript.Contains(" heard=\"") && heard.Any(line => line.Contains($" req={voice} mark=plan ") && line.Contains(" route=")) &&
            !heard.Any(line => line.Contains(TimedKey)),
            "With --timings-text the words are kept as the recognizer returned them, beside the route they took · CI runner: " +
            (transcript.Contains(" heard=") ? transcript[transcript.IndexOf(" heard=",StringComparison.Ordinal)..] : transcript));
    }
}

static partial class VoiceChecks
{
    /// A recording of Windows reading the lines aloud, or nothing when Windows has no voice here.
    internal static string? Say(params string[] lines)
    {
        try { return Spoken(lines); }
        catch (Exception) { return null; }
    }
}

partial class Bar
{
    /// A session of its own on this bar's desktop that hears the given recognizer, for checks that listen to a recording.
    internal Session Listener(Dictation speech, SoundMonitor sounds) =>
        new(new Host(this),speech,prefs,sounds: sounds,inputLane: Desktop.Lane,takeover: Desktop.Takeover) { SpeechModel = () => null };
}
#endif
