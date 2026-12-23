using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DoomsMagic;

/// A clock for the timings that moves only when a test moves it.
sealed class TimingClock
{
    public TimeSpan Now;
    public TimeSpan Read() => Now;
    public void Advance(double milliseconds) => Now += TimeSpan.FromMilliseconds(milliseconds);
}

/// An OpenAI-compatible model that reports token usage and takes a set time on the timing clock to answer.
sealed class UsageModel : HttpMessageHandler
{
    readonly TimingClock? clock;
    readonly double delay;
    public string? Usage;
    public string Reply = """{"action":"done","message":"model reply"}""";
    public readonly List<long> Sent = new();
    public readonly List<long> Received = new();

    public UsageModel(TimingClock? clock = null, double delay = 0, string? usage = null)
    {
        this.clock = clock;
        this.delay = delay;
        Usage = usage;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Sent.Add(request.Content?.Headers.ContentLength ?? 0);
        clock?.Advance(delay);
        var message = new JsonObject { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["content"] = Reply } };
        var body = new JsonObject { ["choices"] = new JsonArray(message) };
        if (Usage != null) body["usage"] = JsonNode.Parse(Usage);
        string json = body.ToJsonString();
        Received.Add(Encoding.UTF8.GetByteCount(json));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}

public class TimingsTests
{
    static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    static (Timings Timings, StringWriter Log, TimingClock Clock) Recorder(bool text = false)
    {
        var clock = new TimingClock();
        var log = new StringWriter();
        return (new Timings(log, clock.Read, Start, text), log, clock);
    }

    static string[] Lines(StringWriter log) =>
        log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();

    static List<string> Marks(string[] lines, int request) => lines.Where(line => line.Contains($" req={request} mark="))
        .Select(line => line.Split(' ').First(field => field.StartsWith("mark="))[5..]).ToList();

    static string Summary(string[] lines, int request) =>
        lines.Single(line => line.Contains($" req={request} ") && !line.Contains(" mark="))[25..];

    static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    static string Kb(long bytes) => (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";

    [Fact]
    public void EachProviderReportsTokensInItsOwnFields()
    {
        Assert.Equal(new ModelUsage(1532, 48, 1024, Thinking: 0), ModelUsage.Read(Profile.Chat, Bytes("""
            {"choices":[],"usage":{"prompt_tokens":1532,"completion_tokens":48,"total_tokens":1580,
             "prompt_tokens_details":{"cached_tokens":1024},"completion_tokens_details":{"reasoning_tokens":0}}}
            """)));
        Assert.Equal(new ModelUsage(210, 12), ModelUsage.Read(Profile.Tools, Bytes("""{"usage":{"prompt_tokens":210,"completion_tokens":12}}""")));
        Assert.Equal(new ModelUsage(12, 48, 1500, 0, CachedInInput: false), ModelUsage.Read(Profile.Anthropic, Bytes("""
            {"content":[],"stop_reason":"end_turn","usage":{"input_tokens":12,"output_tokens":48,
             "cache_read_input_tokens":1500,"cache_creation_input_tokens":0}}
            """)));
        Assert.Equal(new ModelUsage(1290, 31, 0, Thinking: 200, ThinkingInOutput: false), ModelUsage.Read(Profile.Gemini, Bytes("""
            {"candidates":[],"usageMetadata":{"promptTokenCount":1290,"candidatesTokenCount":31,"totalTokenCount":1521,
             "thoughtsTokenCount":200,"cachedContentTokenCount":0}}
            """)));
    }

    [Fact]
    public void CountsThatAreNotReportedAreNeverGuessed()
    {
        // A Custom JSON server may name a field usage, but nothing says what it counts.
        Assert.Null(ModelUsage.Read(Profile.Custom, Bytes("""{"results":[{"text":"x"}],"usage":{"prompt_tokens":5,"completion_tokens":1}}""")));
        Assert.Null(ModelUsage.Read(Profile.Chat, Bytes("""{"choices":[{"message":{"content":"{}"}}]}""")));
        Assert.Null(ModelUsage.Read(Profile.Chat, Bytes("""{"usage":null}""")));
        Assert.Null(ModelUsage.Read(Profile.Anthropic, Bytes("""{"usage":{"input_tokens":"12"}}""")));
        Assert.Null(ModelUsage.Read(Profile.Gemini, Bytes("not json")));
        Assert.Null(ModelUsage.Read(Profile.Chat, Bytes("[1,2]")));
        Assert.Null(ModelUsage.Read(Profile.Demo, Bytes("""{"usage":{"prompt_tokens":5,"completion_tokens":1}}""")));
    }

    [Fact]
    public void TheFlagTakesAnOptionalFile()
    {
        Assert.Null(Timings.Parse(new[] { "DoomsMagic.exe", "--local", "--whisper", "model.bin" }));
        Assert.Null(Timings.Open(new[] { "DoomsMagic.exe", "--local" }));
        Assert.Equal((true, false), Timings.Parse(new[] { "DoomsMagic.exe", "--timings" }) is { } plain ? (plain.File.EndsWith("timings.log"), plain.Text) : default);
        Assert.Equal((true, false), Timings.Parse(new[] { "DoomsMagic.exe", "--timings", "--local" }) is { } next ? (next.File.EndsWith("timings.log"), next.Text) : default);
        Assert.Equal(new Timings.Options(@"C:\Temp\run.log", false), Timings.Parse(new[] { "DoomsMagic.exe", "--timings", @"C:\Temp\run.log", "--local" }));
        Assert.Equal(new Timings.Options("run.log", true), Timings.Parse(new[] { "DoomsMagic.exe", "--timings-text", "--timings", "run.log" }));
        Assert.True(Timings.Parse(new[] { "DoomsMagic.exe", "--timings-text" }) is { Text: true } words && words.File.EndsWith("timings.log"));
    }

    [Fact]
    public void EachLaunchAppendsToTheFile()
    {
        string folder = Path.Combine(Path.GetTempPath(), "doomsmagic-timings-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(folder, "nested", "run.log");
        try
        {
            using (Timings.Open(new[] { "--timings", file })) { }
            using (var second = Timings.Open(new[] { "--timings", file, "--timings-text" })!) Assert.True(second.Text);
            byte[] bytes = File.ReadAllBytes(file);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
            Assert.Equal(-1, bytes.AsSpan(3).IndexOf(new byte[] { 0xEF, 0xBB, 0xBF }));
            var lines = File.ReadAllLines(file);
            Assert.Equal(2, lines.Length);
            Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z mark=session_start version=\S+ os=.+ cpus=\d+ text=o(n|ff) ms_since_process_start=\d+$", line));
            Assert.Contains("text=off", lines[0]);
            Assert.Contains("text=on", lines[1]);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task ASpokenModelRequestIsTimedFromTheEndOfSpeech()
    {
        var (timings, log, clock) = Recorder();
        var worker = Guid.NewGuid();
        var model = new UsageModel(clock, 538, """{"prompt_tokens":1532,"completion_tokens":48}""");
        var settings = new Profile { Kind = Profile.Chat, Endpoint = "https://api.example.com/v1/chat/completions", Model = "gpt-x" };
        // The pause detector decides the request is over, and Whisper's words arrive 412 ms later.
        var heard = Timings.Heard(timings, Timings.Recogniser(@"C:\DoomsMagic\runtime\ggml-base.en.bin"), TimeSpan.FromMilliseconds(800), words =>
        {
            using (timings.Submit(words, true)) timings.Begin(worker);
        });
        clock.Advance(412);
        heard("What is on my screen?");
        timings.Enter(worker);
        var step = await new Provider(settings, "sk-test-key", new HttpClient(model))
            .Next("What is on my screen?", new byte[175_000], Array.Empty<string>(), Array.Empty<Step>());
        Assert.Equal("done", step.Action);
        clock.Advance(60);
        timings.Review(worker);
        clock.Advance(2300);
        timings.Approved(worker);
        clock.Advance(40);
        timings.Action(worker, "click");
        clock.Advance(250);
        timings.End(worker, "reply", "Here it is.");
        long sent = model.Sent[0], received = model.Received[0];
        Assert.Equal(new[]
        {
            "2026-01-01T00:00:00.000Z req=1 mark=speech_end ms_since_speech_end=0 recogniser=whisper:base.en pause_ms=800",
            "2026-01-01T00:00:00.412Z req=1 mark=transcript ms_since_speech_end=412 recogniser=whisper:base.en chars=21",
            "2026-01-01T00:00:00.412Z req=1 mark=task ms_since_speech_end=412",
            $"2026-01-01T00:00:00.950Z req=1 mark=model_call ms_since_speech_end=950 call=1 provider=openai-compatible model=gpt-x status=200 http_ms=538 request_bytes={sent} response_bytes={received} jpeg_bytes=175000 in_tok=1532 out_tok=48",
            "2026-01-01T00:00:00.950Z req=1 mark=plan ms_since_speech_end=950 route=model provider=openai-compatible model=gpt-x http_ms=538",
            "2026-01-01T00:00:01.010Z req=1 mark=review ms_since_speech_end=1010 n=1",
            "2026-01-01T00:00:03.310Z req=1 mark=approved ms_since_speech_end=3310 n=1 wait_ms=2300",
            "2026-01-01T00:00:03.350Z req=1 mark=action ms_since_speech_end=3350 n=1 kind=click",
            "2026-01-01T00:00:03.600Z req=1 mark=reply ms_since_speech_end=3600 chars=11",
            "2026-01-01T00:00:03.600Z req=1 speech_end→transcript 412 ms, →plan 950 ms (openai-compatible gpt-x, 1 call, in 1532 tok, out 48 tok, " +
                $"http 538 ms, sent {Kb(sent)} incl. JPEG 170.9 KB, received {Kb(received)}), →first review 1010 ms, approval wait 2300 ms, " +
                "→first action 3350 ms (click), →reply 3600 ms"
        }, Lines(log)[1..]);
        Assert.True(sent > 175_000 * 4 / 3);
    }

    [Fact]
    public void ATypedOfflineRequestIsPlannedWhenItsTaskStarts()
    {
        var (timings, log, clock) = Recorder();
        var worker = Guid.NewGuid();
        clock.Advance(1000);
        using (timings.Submit("Open Notepad", false))
        {
            clock.Advance(3);
            timings.Begin(worker);
        }
        clock.Advance(2);
        timings.Action(worker, "open");
        clock.Advance(245);
        timings.End(worker, "reply", "Opened Notepad");
        // A reply edit, a session command or a request queued behind a busy assistant starts no task of its own.
        using (timings.Submit("make it red", false)) clock.Advance(1);
        Assert.Equal(new[]
        {
            "2026-01-01T00:00:01.000Z req=1 mark=sent ms_since_sent=0 chars=12",
            "2026-01-01T00:00:01.003Z req=1 mark=task ms_since_sent=3",
            "2026-01-01T00:00:01.003Z req=1 mark=plan ms_since_sent=3 route=offline",
            "2026-01-01T00:00:01.005Z req=1 mark=action ms_since_sent=5 n=1 kind=open",
            "2026-01-01T00:00:01.250Z req=1 mark=reply ms_since_sent=250 chars=14",
            "2026-01-01T00:00:01.250Z req=1 sent→plan 3 ms (offline), →first action 5 ms (open), →reply 250 ms",
            "2026-01-01T00:00:01.250Z req=2 mark=sent ms_since_sent=0 chars=11",
            "2026-01-01T00:00:01.251Z req=2 mark=end ms_since_sent=1 outcome=no_task",
            "2026-01-01T00:00:01.251Z req=2 sent→handled 1 ms, no task started"
        }, Lines(log)[1..]);
    }

    [Fact]
    public void SeveralModelCallsAreAddedUpAndSilentOnesSaidPlainly()
    {
        var (timings, log, clock) = Recorder();
        var worker = Guid.NewGuid();
        var anthropic = new Profile { Kind = Profile.Anthropic, Endpoint = "https://api.anthropic.com/v1/messages", Model = "claude-x" };
        // A rule or a queued request starts by itself.
        timings.Begin(worker);
        timings.Enter(worker);
        foreach (var (status, body) in new[]
                 {
                     (200, """{"content":[],"stop_reason":"end_turn","usage":{"input_tokens":12,"output_tokens":48,"cache_read_input_tokens":1500,"cache_creation_input_tokens":0}}"""),
                     (529, """{"type":"error","error":{"type":"overloaded_error"}}""")
                 })
        {
            var started = Timings.Started();
            clock.Advance(500);
            using var message = new HttpRequestMessage(HttpMethod.Post, anthropic.Endpoint) { Content = new ByteArrayContent(new byte[2048]) };
            Timings.Tag(message, 0);
            Timings.Exchange(anthropic, message, Bytes(body), status, started);
        }
        clock.Advance(200);
        timings.End(worker, "error", "The model is busy. Try again in a moment.");
        var lines = Lines(log);
        Assert.Equal(new[] { "start", "task", "model_call", "plan", "model_call", "end" }, Marks(lines, 1));
        Assert.Contains("call=2 provider=anthropic model=claude-x status=529 http_ms=500 request_bytes=2048 response_bytes=52 jpeg_bytes=0 tokens=not_reported", lines[5]);
        Assert.Contains("in_tok=12 out_tok=48 cached_tok=1500 cache_write_tok=0", lines[3]);
        Assert.Equal("req=1 start→plan 500 ms (anthropic claude-x, 2 calls, HTTP 529, in 12 tok, out 48 tok, cache read 1500 tok, " +
            "tokens reported by 1 of 2 calls, http 1000 ms, sent 4.0 KB, received 0.2 KB), →error 1200 ms", Summary(lines, 1));

        var custom = new Profile { Kind = Profile.Custom, Endpoint = "http://127.0.0.1:8080/step", Model = "" };
        var other = Guid.NewGuid();
        timings.Begin(other);
        timings.Enter(other);
        var from = Timings.Started();
        clock.Advance(80);
        using (var message = new HttpRequestMessage(HttpMethod.Post, custom.Endpoint) { Content = new ByteArrayContent(new byte[100]) })
            Timings.Exchange(custom, message, Bytes("""{"results":[{"text":"{}"}],"usage":{"prompt_tokens":5}}"""), 200, from);
        timings.End(other, "reply", "ok");
        lines = Lines(log);
        Assert.Contains("provider=custom-json model=\"\" status=200 http_ms=80 request_bytes=100", lines.Single(line => line.Contains("req=2 mark=model_call")));
        Assert.EndsWith("tokens=not_reported", lines.Single(line => line.Contains("req=2 mark=model_call")));
        Assert.Equal("req=2 start→plan 80 ms (custom-json, 1 call, tokens not reported, http 80 ms, sent 0.1 KB, received 0.1 KB), →reply 80 ms",
            Summary(lines, 2));
    }

    [Fact]
    public void AnAssistantThatMovesOnOrStopsClosesItsRequest()
    {
        var (timings, log, clock) = Recorder();
        var worker = Guid.NewGuid();
        timings.Begin(worker);
        clock.Advance(100);
        timings.Begin(worker);
        clock.Advance(100);
        timings.Stopped();
        // Nothing arrives for a request that has ended.
        timings.Action(worker, "click");
        timings.End(worker, "reply", "late");
        var lines = Lines(log);
        Assert.Equal("req=1 start→superseded 100 ms", Summary(lines, 1));
        Assert.Equal("req=2 start→stopped 100 ms", Summary(lines, 2));
        Assert.Equal(new[] { "start", "task", "end" }, Marks(lines, 2));
    }

    [Fact]
    public void WordsStayOutOfTheLogUnlessAskedFor() => MainActor.Run(async () =>
    {
        foreach (bool text in new[] { false, true })
        {
            var (session, _, _) = Sessions.Make(new Profile { Model = "text-x" });
            var model = new UsageModel(usage: """{"prompt_tokens":300,"completion_tokens":9}""") { Reply = """{"action":"done","message":"Thursday at nine."}""" };
            session.LoadProvider = (profile, token) => Task.FromResult(new Provider(profile, "sk-secret-0042", new HttpClient(model)));
            var log = new StringWriter();
            session.Timing = new Timings(log, text: text);
            session.Submit("When is my dentist appointment?");
            await session.Current.Finished();
            Assert.Equal("Thursday at nine.", session.Reply?.Text);
            string written = log.ToString();
            foreach (string never in new[] { "sk-secret-0042", "Bearer", "Authorization", "text assistant", "User request" })
                Assert.DoesNotContain(never, written);
            Assert.Equal(text, written.Contains("When is my dentist appointment?"));
            Assert.Equal(text, written.Contains("Thursday at nine."));
            Assert.Contains("mark=sent ms_since_sent=0 chars=31", written);
            Assert.Contains("mark=reply", written);
            Assert.Contains("in 300 tok, out 9 tok", written);
        }
    });

    [Fact]
    public void TheSessionMarksASpokenRequestAndAReviewedPressInOrder() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        var log = new StringWriter();
        session.Timing = new Timings(log, () => desktop.Clock.Now - DateTimeOffset.UnixEpoch, Start);
        desktop.Controls.Add(new FakeControl { Name = "File" });
        session.ToggleMic();
        speech.Hear!("Can you hear me?", true);
        desktop.Clock.Advance(900);
        await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        session.StopVoice();
        session.Submit("click File");
        for (int i = 0; i < 50 && session.Pending == null; i++) await Task.Delay(1);
        Assert.NotNull(session.Pending);
        desktop.Clock.Advance(2300);
        session.Approve();
        await session.Current.Settled(desktop.Clock);
        Assert.StartsWith("Pressed File", session.Reply?.Text);
        var lines = Lines(log);
        Assert.Contains("2026-01-01T00:00:00.000Z mark=mic_on recogniser=windows-speech", lines);
        Assert.Contains("2026-01-01T00:00:00.000Z mark=listening ms_since_mic_on=0 recogniser=windows-speech", lines);
        Assert.Equal(new[] { "speech_end", "transcript", "task", "plan", "reply" }, Marks(lines, 1));
        Assert.Contains("req=1 mark=speech_end ms_since_speech_end=0 recogniser=windows-speech pause_ms=800", lines.Single(line => line.Contains("req=1 mark=speech_end")));
        Assert.Contains("req=1 mark=transcript ms_since_speech_end=0 recogniser=windows-speech chars=16", lines.Single(line => line.Contains("req=1 mark=transcript")));
        Assert.Equal("req=1 speech_end→transcript 0 ms, →plan 0 ms (offline), →reply 0 ms", Summary(lines, 1));
        Assert.Equal(new[] { "sent", "task", "plan", "review", "approved", "action", "reply" }, Marks(lines, 2));
        // Allow once is read when the test's clock next moves, at most 100 ms after the 2.3 s wait.
        long wait = long.Parse(lines.Single(line => line.Contains("req=2 mark=approved")).Split("wait_ms=")[1]);
        Assert.InRange(wait, 2300, 2400);
        Assert.Matches($@"^req=2 sent→plan 0 ms \(offline\), →first review 0 ms, approval wait {wait} ms, →first action \d+ ms \(click\), →reply \d+ ms$", Summary(lines, 2));
        // Every mark of a request counts from its start and never goes back.
        foreach (int request in new[] { 1, 2 })
        {
            var times = lines.Where(line => line.Contains($" req={request} mark="))
                .Select(line => long.Parse(line.Split(' ').First(field => field.StartsWith("ms_since_")).Split('=')[1])).ToList();
            Assert.Equal(times.OrderBy(time => time), times);
        }
    });

    [Fact]
    public void WhisperIsTimedFromThePauseAndItsRawWordsKeptOnlyWithTheTextFlag() => VoiceTestThread.Run(async () =>
    {
        string wav = Path.Combine(Path.GetTempPath(), $"doomsmagic-voice-{Guid.NewGuid()}.wav");
        // Two utterances with a long pause between them.
        var samples = new float[16000 * 4];
        foreach (int from in new[] { 3200, 32000 })
            for (int index = from; index < from + 6400; index++) samples[index] = (float)Math.Sin(2 * Math.PI * 440 * index / 16000) * 0.35f;
        LocalSpeech.WriteAudio(wav, samples, 16000);
        try
        {
            foreach (bool text in new[] { false, true })
            {
                var clock = new TimingClock();
                var log = new StringWriter();
                var timings = new Timings(log, clock.Read, Start, text);
                // Whisper takes 412 ms and repeats itself; what runs is the cleaned sentence. Then it returns only dots.
                var outputs = new Queue<string>(new[] { "  Can you hear me? Can you hear me? ", "..." });
                var local = new LocalSpeech((_, _, _, _, _) =>
                {
                    clock.Advance(412);
                    return Task.FromResult(outputs.Dequeue());
                }, realtimeFilePlayback: false) { Timing = timings };
                var heard = new List<string>();
                await local.Start(@"C:\DoomsMagic\runtime\ggml-base.en.bin", wav, new SoundMonitor(), words =>
                {
                    using (timings.Submit(words, true)) heard.Add(words);
                }, _ => { }, _ => { }, () => { });
                Assert.Equal(new[] { "Can you hear me?" }, heard);
                Assert.Empty(outputs);
                var lines = Lines(log);
                Assert.Equal("2026-01-01T00:00:00.000Z req=1 mark=speech_end ms_since_speech_end=0 recogniser=whisper:base.en pause_ms=800", lines[1]);
                Assert.Equal("2026-01-01T00:00:00.412Z req=1 mark=transcript ms_since_speech_end=412 recogniser=whisper:base.en chars=16" +
                    (text ? " heard=\"  Can you hear me? Can you hear me? \" text=\"Can you hear me?\"" : ""), lines[2]);
                // Words cleaned away before they reach the session are still noted, so a mishearing can be read back.
                Assert.Equal("2026-01-01T00:00:00.824Z mark=heard_dropped recogniser=whisper:base.en chars=3" + (text ? " heard=\"...\"" : ""), lines[^1]);
                Assert.Equal(text, log.ToString().Contains("hear me"));
            }
        }
        finally { File.Delete(wav); }
    });

    [Fact]
    public void WordsThatStartNoRequestAreNotedToo()
    {
        foreach (bool text in new[] { false, true })
        {
            var (timings, log, clock) = Recorder(text);
            var stop = Timings.Heard(timings, Timings.Recogniser(null), TimeSpan.FromMilliseconds(800), _ => { });
            clock.Advance(5);
            stop("Stop.");
            Assert.Equal("2026-01-01T00:00:00.005Z mark=heard_not_run recogniser=windows-speech chars=5 ms_since_speech_end=5" +
                (text ? " heard=\"Stop.\"" : ""), Lines(log)[^1]);
        }
    }
}
