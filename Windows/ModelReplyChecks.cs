#if DEBUG
namespace DoomsMagic;

// A real bar asking a model fixture over a real socket: a model that refuses the screenshot, one slower than its
// limit, and a server that refuses a body field. The replies and error bodies are fixtures, not recordings of live servers.
static partial class ProviderChecks
{
    const string Words = """{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"A fixture reply.\"}"}}]}""";

    static async Task OnBar(Func<Bar,Session,Task> run)
    {
        var bar = new Bar(new());
        try
        {
            bar.Open(expand:false);
            await run(bar,bar.Session);
        }
        finally
        {
            bar.Session.Stop();
            bar.Dispose();
            bar.Hide();
        }
    }

    static async Task Ask(Session session,string words)
    {
        session.Submit(words);
        await Checks.Until(() => !session.Running,30000);
    }

    [Check]
    static async Task AModelThatTakesNoPicturesIsAskedAgainWithoutTheScreen()
    {
        const string refusal = """{"error":{"message":"Multimodal data provided, but model does not support multimodal requests.","type":"invalid_request_error"}}""";
        Loopback? server = null;
        server = new Loopback((_,_) =>
        {
            lock (server!.Targets) return server.Bodies[^1].Contains("image_url") ? (400,refusal,null,0) : (200,Words,null,0);
        });
        try
        {
            await OnBar(async (bar,session) =>
            {
                if (!session.Desktop.CanCapture)
                {
                    Checks.Skip("Screen capture is not available here, so no screenshot was sent");
                    return;
                }
                var log = new StringWriter();
                session.Timing = new Timings(log);
                session.LaunchSettings = new Profile { Kind=Profile.Chat, Endpoint=server.Origin+"/v1/chat/completions",
                    Model="text-only-"+Guid.NewGuid().ToString("N"), ScreenContext=true, KeyScope=Guid.NewGuid() };
                await Ask(session,"What is on screen?");
                string shown = session.Reply?.Text ?? session.Current.Error ?? "";
                Checks.Check(server.Bodies.Count == 2 && server.Bodies[0].Contains("image_url") && !server.Bodies[1].Contains("image_url") &&
                    shown == "A fixture reply.\n"+Session.NoPictures,
                    "A model that refuses the screenshot is asked once more without it, and the reply says so once · shown: "+shown.Replace("\n"," / "));
                Checks.Check(log.ToString().Split('\n').Count(line => line.Contains("mark=model_call")) == 2 && log.ToString().Contains("status=400"),
                    "Both calls are timed, the refused one with its status");
                await Ask(session,"What time is it?");
                Checks.Check(server.Bodies.Count == 3 && !server.Bodies[2].Contains("image_url") && session.Reply?.Text == "A fixture reply.",
                    "The next request goes without a screenshot and without the notice");
                Checks.Check(!shown.Contains("Multimodal data provided"),"The provider's raw error never becomes the message");
            });
        }
        finally { server.Dispose(); }
    }

    [Check]
    static async Task ASlowLocalModelCountsTheSecondsAndCanBeStopped()
    {
        using var server = new Loopback((_,_) => (200,Words,null,6000));
        await OnBar(async (bar,session) =>
        {
            var log = new StringWriter();
            session.Timing = new Timings(log);
            var limit = TimeSpan.FromSeconds(2);
            session.LoadProvider = async (profile,token) =>
            {
                var client = await Provider.Load(profile,token);
                client.Limit = limit;
                return client;
            };
            session.LaunchSettings = new Profile { Kind=Profile.Chat, Endpoint=server.Origin+"/v1/chat/completions",
                Model="slow-"+Guid.NewGuid().ToString("N"), KeyScope=Guid.NewGuid() };
            var seen = new HashSet<string>();
            session.Submit("What time is it?");
            var clock = Stopwatch.StartNew();
            while (session.Running && clock.ElapsedMilliseconds < 15000)
            {
                seen.Add(session.Current.Progress);
                await Task.Delay(50);
            }
            Checks.Check(seen.Contains("Local model is working · 1 s"),"The bar counts the seconds while a local model works · seen: "+string.Join(" | ",seen));
            Checks.Check(session.Current.Error == "The local model took longer than 2 s. A smaller model answers faster on this PC.",
                "A local model past its limit is named as slow, not as a broken connection · shown: "+session.Current.Error);
            Checks.Check(log.ToString().Contains("status=timeout") && log.ToString().Contains("timeout, tokens not reported"),
                "The timed-out call is logged as one");

            limit = TimeSpan.FromSeconds(60);
            session.Submit("What day is it?");
            var worker = session.Current;
            await Checks.Until(() => worker.Progress.StartsWith("Local model is working",StringComparison.Ordinal),5000);
            var pending = worker.Task?.Value ?? Task.CompletedTask;
            clock.Restart();
            session.Stop();
            bool stopped = await Task.WhenAny(pending,Task.Delay(3000)) == pending;
            Checks.Check(stopped && clock.ElapsedMilliseconds < 3000 && worker.Error == null,
                $"Stop ends the wait at once · {clock.ElapsedMilliseconds} ms");
        });
    }

    [Check]
    static async Task ARefusedBodyFieldIsSentAgainWithoutIt()
    {
        const string refused = """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.","type":"invalid_request_error","param":"max_tokens","code":"unsupported_parameter"}}""";
        const string answer = """{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"answer\",\"text\":\"A fixture reply.\"}"}}]}""";
        Loopback? server = null;
        server = new Loopback((_,_) =>
        {
            lock (server!.Targets) return server.Bodies[^1].Contains("\"max_tokens\"") ? (400,refused,null,0) : (200,answer,null,0);
        });
        try
        {
            await OnBar(async (bar,session) =>
            {
                var log = new StringWriter();
                session.Timing = new Timings(log);
                session.LaunchSettings = new Profile { Kind=Profile.Tools, Endpoint=server.Origin+"/v1/chat/completions",
                    Model="reasoning-"+Guid.NewGuid().ToString("N"), KeyScope=Guid.NewGuid() };
                await Ask(session,"What time is it?");
                var calls = log.ToString().Split('\n').Where(line => line.Contains("mark=model_call")).ToList();
                Checks.Check(server.Bodies.Count == 2 && server.Bodies[1].Contains("\"max_completion_tokens\":4096") &&
                    !server.Bodies[1].Contains("\"max_tokens\"") && session.Reply?.Text == "A fixture reply.",
                    "A server that refuses max_tokens gets the request again with max_completion_tokens, and the turn succeeds · shown: " +
                    (session.Reply?.Text ?? session.Current.Error));
                Checks.Check(calls.Count == 2 && calls[0].Contains("status=400") && calls[1].Contains("status=200"),"The --timings log counts both calls");
                await Ask(session,"What day is it?");
                Checks.Check(server.Bodies.Count == 3 && server.Bodies[2].Contains("\"max_completion_tokens\""),
                    "The next request starts with the field the server takes");
            });
        }
        finally { server.Dispose(); }
    }
}
#endif
