namespace DoomsMagic;

/// A microphone that plays a script: partial transcripts and input levels, in real time.
sealed class ScriptedMic : Dictation
{
    public int Turns;
    Action<string, bool>? text;
    Action<double>? level;

    public Task Start(Action<string, bool> onText, Action<double> onLevel, Action<string> onError,
                      CancellationToken token = default)
    {
        Turns++;
        text = onText;
        level = onLevel;
        return Task.CompletedTask;
    }

    public void Stop()
    {
        text = null;
        level = null;
    }

    public void Partial(string words) => text?.Invoke(words, false);

    /// Feeds the input level every 20 ms of voice time, as the audio tap does.
    public async Task Sound(double value, TimeSpan duration)
    {
        for (var played = TimeSpan.Zero; played < duration; played += TimeSpan.FromMilliseconds(20))
        {
            level?.Invoke(value);
            await VoiceTestThread.Advance(20);
        }
    }

    public Task Sound(double value, int milliseconds) => Sound(value, TimeSpan.FromMilliseconds(milliseconds));
}

public class ListeningTests
{
    static async Task<(VoiceLoop Session, ScriptedMic Mic, List<string> Commands)> Listen()
    {
        var mic = new ScriptedMic();
        var commands = new List<string>();
        var session = new VoiceLoop(mic, new LocalSpeech(), new SoundMonitor()) { OnCommand = commands.Add };
        session.ToggleMic();
        await VoiceTestThread.Until(() => mic.Turns > 0);
        Assert.Equal(1, mic.Turns);
        return (session, mic, commands);
    }

    [Fact]
    public void TestQuietMicrophoneHearsTheWholeSentence() => VoiceTestThread.Run(async () =>
    {
        var (session, mic, commands) = await Listen();
        // The level never reaches 0.08: a quiet microphone or low input gain.
        await mic.Sound(0.004, 300);
        foreach (string words in new[] { "Can", "Can you", "Can you hear", "Can you hear me?" })
        {
            mic.Partial(words);
            await mic.Sound(0.03, 300);
        }
        await mic.Sound(0.004, 2000);

        Assert.Equal(new[] { "Can you hear me?" }, commands);
        // One sentence is one command and one new turn.
        Assert.Equal(2, mic.Turns);
        Assert.True(session.Listening);
        session.StopVoice();
    });

    [Fact]
    public void TestShortPauseDoesNotSplitTheSentence() => VoiceTestThread.Run(async () =>
    {
        var (session, mic, commands) = await Listen();
        await mic.Sound(0.01, 200);
        mic.Partial("Can you");
        await mic.Sound(0.4, 300);
        // A breath in the middle of the sentence.
        await mic.Sound(0.01, 500);
        mic.Partial("Can you hear me?");
        await mic.Sound(0.4, 300);
        await mic.Sound(0.01, 2000);

        Assert.Equal(new[] { "Can you hear me?" }, commands);
        Assert.Equal(2, mic.Turns);
        session.StopVoice();
    });

    [Fact]
    public void TestLongPauseSeparatesTwoCommands() => VoiceTestThread.Run(async () =>
    {
        var (session, mic, commands) = await Listen();
        await mic.Sound(0.01, 200);
        mic.Partial("Can you hear");
        await mic.Sound(0.4, 300);
        mic.Partial("Can you hear me?");
        await mic.Sound(0.4, 200);
        await mic.Sound(0.01, 1800);
        mic.Partial("Meanwhile, can you");
        await mic.Sound(0.4, 300);
        mic.Partial("Meanwhile, can you hear me?");
        await mic.Sound(0.4, 200);
        await mic.Sound(0.01, 2000);

        // Two sentences are two commands.
        Assert.Equal(new[] { "Can you hear me?", "Meanwhile, can you hear me?" }, commands);
        Assert.Equal(3, mic.Turns);
        session.StopVoice();
    });

    [Fact]
    public void TestTypedCorrectionWinsOverPendingSentence() => VoiceTestThread.Run(async () =>
    {
        var (session, mic, commands) = await Listen();
        mic.Partial("While you're doing that, can you");
        await mic.Sound(0.4, 100);
        session.TypedInput("Can you hear me?");
        await mic.Sound(0.01, 2000);

        Assert.Empty(commands);
        Assert.Equal("", session.Partial);
        Assert.True(session.Listening);
        session.StopVoice();
    });

    [Fact]
    public void TestStopListeningActsAtOnce() => VoiceTestThread.Run(async () =>
    {
        var (session, mic, commands) = await Listen();
        mic.Partial("open the notes app and");
        await mic.Sound(0.4, 100);
        mic.Partial("Stop listening.");
        Assert.False(session.Listening);
        Assert.Empty(commands);
    });

    [Fact]
    public void TestUnfinishedWordsBecomeADraft() => VoiceTestThread.Run(async () =>
    {
        var (session, mic, commands) = await Listen();
        var drafts = new List<string>();
        var statuses = new List<string>();
        session.OnDraft = drafts.Add;
        session.OnStatus = statuses.Add;
        session.Timing = new VoiceEndpoint.Timing { Hold = TimeSpan.FromSeconds(1) };
        mic.Partial("open the notes app and");
        await mic.Sound(0.4, 200);
        await mic.Sound(0.004, 2500);
        Assert.Empty(commands);
        Assert.Equal(new[] { "open the notes app and" }, drafts);
        Assert.Equal("Finish the request by voice or typing", statuses.Last());
        Assert.True(session.Listening);

        // The next speech continues the draft.
        mic.Partial("open the notes app and write hello");
        await mic.Sound(0.4, 200);
        await mic.Sound(0.004, 1500);
        Assert.Equal(new[] { "open the notes app and write hello" }, commands);
        session.StopVoice();
    });
}

/// Plays levels and transcripts on a simulated clock, 20 ms at a time, and acts on each decision.
file sealed class Timeline
{
    public readonly VoiceEndpoint Endpoint = new()
    {
        // Stands in for the session, which recognizes an app to open and an edit to the reply.
        Recognizes = words => words.Trim('.', '!').ToLowerInvariant() is "open notes" or "make it bigger"
    };
    public readonly List<string> Commands = new();
    public readonly List<TimeSpan> SubmittedAt = new();
    public readonly List<string> Drafts = new();
    public int Drops;
    public double Loudest;
    public TimeSpan Now = TimeSpan.FromHours(1);

    public void Partial(string words) => Endpoint.Heard(words, false, Now);

    public void Final(string words) => Endpoint.Heard(words, true, Now);

    public void Sound(double level, int milliseconds)
    {
        Loudest = Math.Max(Loudest, level);
        for (int step = 0; step < milliseconds / 20; step++)
        {
            Now += TimeSpan.FromMilliseconds(20);
            Endpoint.HeardLevel(level, Now);
            if (Endpoint.Deadline is not { } due || Now < due) continue;
            switch (Endpoint.Evaluate(Now))
            {
                case VoiceEndpoint.Decision.Submit submit:
                    Commands.Add(submit.Text);
                    SubmittedAt.Add(Now);
                    break;
                case VoiceEndpoint.Decision.Hold hold: Drafts.Add(hold.Draft); break;
                case VoiceEndpoint.Decision.Drop: Drops++; break;
            }
        }
    }
}

public class VoiceEndpointTests
{
    static readonly string[] Sentence = { "open", "open the", "open the notes app", "open the notes app and write hello" };

    [Fact]
    public void TestQuietMicrophoneGivesOneWholeCommand()
    {
        var line = new Timeline();
        line.Sound(0.004, 300);
        foreach (string words in Sentence)
        {
            line.Partial(words);
            line.Sound(0.03, 300);
        }
        line.Sound(0.004, 2000);
        Assert.True(line.Loudest < 0.08);
        Assert.Equal(new[] { "open the notes app and write hello" }, line.Commands);
    }

    [Fact]
    public void TestQuietMicrophoneWaitsForASlowRecognizer()
    {
        var line = new Timeline();
        line.Sound(0.004, 300);
        foreach (string words in Sentence)
        {
            line.Partial(words);
            // The speaker keeps talking while the next partial is 1.2 seconds away.
            line.Sound(0.03, 1200);
        }
        line.Sound(0.004, 2000);
        Assert.True(line.Loudest < 0.08);
        Assert.Equal(new[] { "open the notes app and write hello" }, line.Commands);
    }

    [Fact]
    public void TestShortPauseKeepsOneCommand()
    {
        var line = new Timeline();
        line.Sound(0.01, 200);
        line.Partial("open the notes app");
        line.Sound(0.4, 300);
        line.Sound(0.01, 500);
        line.Partial("open the notes app and write hello");
        line.Sound(0.4, 300);
        line.Sound(0.01, 2000);
        Assert.Equal(new[] { "open the notes app and write hello" }, line.Commands);
    }

    [Fact]
    public void TestLongPauseGivesTwoCommands()
    {
        var line = new Timeline();
        line.Sound(0.01, 200);
        line.Partial("open the notes app");
        line.Sound(0.4, 400);
        line.Sound(0.01, 1500);
        line.Partial("write hello there");
        line.Sound(0.4, 400);
        line.Sound(0.01, 2000);
        Assert.Equal(new[] { "open the notes app", "write hello there" }, line.Commands);
    }

    [Fact]
    public void TestPauseBeforeTheRestOfTheRequestKeepsListening()
    {
        var line = new Timeline();
        line.Sound(0.004, 200);
        line.Partial("can you");
        line.Sound(0.03, 300);
        line.Sound(0.004, 3000);
        Assert.Empty(line.Commands);
        // The recognizer carries on with the same transcript.
        line.Partial("can you open notes");
        line.Sound(0.03, 300);
        line.Sound(0.004, 2000);
        Assert.Equal(new[] { "can you open notes" }, line.Commands);

        var fresh = new Timeline();
        fresh.Partial("open notes and");
        fresh.Sound(0.03, 300);
        fresh.Sound(0.004, 2000);
        Assert.Empty(fresh.Commands);
        // A recognizer that starts a new transcript adds to the words kept.
        fresh.Partial("write hello");
        fresh.Sound(0.03, 300);
        fresh.Sound(0.004, 2000);
        Assert.Equal(new[] { "open notes and write hello" }, fresh.Commands);
    }

    [Fact]
    public void TestFillerAloneIsDropped()
    {
        var line = new Timeline();
        line.Partial("um");
        line.Sound(0.03, 300);
        line.Sound(0.004, 10000);
        Assert.Empty(line.Commands);
        Assert.Empty(line.Drafts);
        Assert.Equal(1, line.Drops);
        Assert.False(line.Endpoint.IsOpen);
    }

    [Fact]
    public void TestUnfinishedRequestIsHeldAsADraft()
    {
        var line = new Timeline();
        line.Partial("open the");
        line.Sound(0.03, 300);
        line.Sound(0.004, 7000);
        Assert.Empty(line.Drafts);
        line.Sound(0.004, 2000);
        Assert.Empty(line.Commands);
        Assert.Equal(new[] { "open the" }, line.Drafts);
        Assert.False(line.Endpoint.IsOpen);

        // The next speech continues the draft.
        line.Partial("open the notes app");
        line.Sound(0.03, 300);
        line.Sound(0.004, 2000);
        Assert.Equal(new[] { "open the notes app" }, line.Commands);
        Assert.Equal("", line.Endpoint.Draft);
    }

    [Fact]
    public void TestRecognizerFinalDoesNotEndTheRequest()
    {
        var line = new Timeline();
        line.Partial("open");
        line.Sound(0.03, 200);
        line.Final("open the");
        Assert.True(line.Endpoint.IsOpen);
        line.Sound(0.004, 2000);
        Assert.Empty(line.Commands);
        line.Partial("notes app");
        line.Sound(0.03, 300);
        line.Final("notes app");
        line.Sound(0.004, 2000);
        Assert.Equal(new[] { "open the notes app" }, line.Commands);
    }

    [Fact]
    public void TestRecognizedCommandRunsAfterThePause()
    {
        foreach (string words in new[] { "open notes", "make it bigger" })
        {
            var line = new Timeline();
            line.Partial(words);
            var spoken = line.Now;
            line.Sound(0.004, 2000);
            Assert.Equal(new[] { words }, line.Commands);
            Assert.Equal(spoken + new VoiceEndpoint.Timing().Pause, line.SubmittedAt.Single());
        }
    }

    [Fact]
    public void TestPauseIsMeasuredFromTheLastWordAndTheLastSound()
    {
        var timing = new VoiceEndpoint.Timing();
        var start = TimeSpan.FromHours(1);
        var ms = TimeSpan.FromMilliseconds;
        var endpoint = new VoiceEndpoint();
        Assert.Null(endpoint.Deadline);
        endpoint.HeardLevel(0.004, start);
        endpoint.Heard("open", false, start);
        Assert.Equal(start + timing.Pause, endpoint.Deadline);
        Assert.True(endpoint.HeardLevel(0.4, start + ms(500)));
        Assert.Equal(start + ms(500) + timing.Pause, endpoint.Deadline);
        endpoint.Heard("open the", false, start + ms(900));
        Assert.Equal(start + ms(900) + timing.Pause, endpoint.Deadline);
        // The same words again do not hold the request open.
        Assert.False(endpoint.Heard("open the", false, start + ms(1500)));
        Assert.Equal(start + ms(900) + timing.Pause, endpoint.Deadline);
        // Unfinished words wait for the hold, then become a draft.
        Assert.IsType<VoiceEndpoint.Decision.KeepListening>(endpoint.Evaluate(start + ms(1700)));
        Assert.Equal(start + ms(900) + timing.Hold, endpoint.Deadline);
        Assert.Equal(new VoiceEndpoint.Decision.Hold("open the"), endpoint.Evaluate(start + ms(900) + timing.Hold));
        Assert.False(endpoint.IsOpen);
        Assert.Null(endpoint.Deadline);
    }

    [Fact]
    public void TestLoudRoomStillEndsTheCommand()
    {
        var line = new Timeline();
        line.Partial("play some music");
        line.Sound(0.5, 1900);
        Assert.Empty(line.Commands);
        line.Sound(0.5, 200);
        Assert.Equal(new[] { "play some music" }, line.Commands);
    }

    [Fact]
    public void TestVeryLongSpeechIsCutAtTheCeiling()
    {
        var line = new Timeline();
        string words = "word";
        for (int index = 0; index < 199; index++)
        {
            line.Partial(words);
            line.Sound(0.4, 300);
            words += " word";
        }
        Assert.Empty(line.Commands);
        for (int index = 0; index < 4; index++)
        {
            line.Partial(words);
            line.Sound(0.4, 300);
            words += " word";
        }
        Assert.Single(line.Commands);
    }

    [Fact]
    public void TestTranscriptThatStartsOverKeepsEarlierWords()
    {
        var start = TimeSpan.FromHours(1);
        var endpoint = new VoiceEndpoint();
        endpoint.Heard("open the nodes", false, start);
        endpoint.Heard("open the notes app", false, start);
        Assert.Equal("open the notes app", endpoint.Text);
        endpoint.Heard("and", false, start);
        endpoint.Heard("and write hello", false, start);
        Assert.Equal("open the notes app and write hello", endpoint.Text);
        Assert.Equal(new VoiceEndpoint.Decision.Submit("open the notes app and write hello"),
            endpoint.Evaluate(start + TimeSpan.FromSeconds(1)));

        Assert.False(VoiceEndpoint.StartsOver("I scream for", "ice cream"));
        Assert.False(VoiceEndpoint.StartsOver("open the notes app", "open"));
        Assert.False(VoiceEndpoint.StartsOver("open the", "and"));
    }

    [Fact]
    public void TestTaskCompletenessJudgesTheWords()
    {
        static TaskCompleteness.Verdict Judge(string text) => TaskCompleteness.Judge(text, TaskCompleteness.IsStopPhrase);
        Assert.Equal(TaskCompleteness.Verdict.Complete, Judge("Open the notes app."));
        Assert.Equal(TaskCompleteness.Verdict.Complete, Judge("Stop."));
        Assert.Equal(TaskCompleteness.Verdict.Complete, Judge("回车就可以了"));
        Assert.Equal(TaskCompleteness.Verdict.Incomplete, Judge("Open the notes app and"));
        Assert.Equal(TaskCompleteness.Verdict.Incomplete, Judge("Could you please"));
        Assert.Equal(TaskCompleteness.Verdict.Incomplete, Judge("I’d like to"));
        Assert.Equal(TaskCompleteness.Verdict.Incomplete, Judge("go ahead and"));
        Assert.Equal(TaskCompleteness.Verdict.Incomplete, Judge("open notes"));
        Assert.Equal(TaskCompleteness.Verdict.Filler, Judge("Um, okay."));
        Assert.Equal(TaskCompleteness.Verdict.Filler, Judge("Hey Doom's Magic"));
        Assert.Equal(TaskCompleteness.Verdict.Filler, Judge(""));
        Assert.Equal(TaskCompleteness.Verdict.Complete, TaskCompleteness.Judge("open notes", words => words == "open notes"));
        Assert.True(TaskCompleteness.IsStopListening("Stop listening!"));
        Assert.False(TaskCompleteness.IsStopListening("stop"));
    }

    [Fact]
    public void TestNoiseFloorFollowsTheRoom()
    {
        var quiet = new SoundFloor();
        for (int index = 0; index < 50; index++) Assert.False(quiet.Hears(0.004, 0.02));
        Assert.True(quiet.Hears(0.03, 0.02));
        // A muted input says nothing about the room.
        for (int index = 0; index < 50; index++) Assert.False(quiet.Hears(0, 0.02));
        Assert.True(quiet.Hears(0.03, 0.02));
        Assert.False(quiet.Hears(0.004, 0.02));

        var fan = new SoundFloor();
        for (int index = 0; index < 50; index++) fan.Hears(0.01, 0.02);
        Assert.True(fan.Hears(0.2, 0.02));
        for (int index = 0; index < 1500; index++) fan.Hears(0.2, 0.02);
        Assert.False(fan.Hears(0.2, 0.02));
        Assert.True(fan.Hears(0.8, 0.02));
    }

    [Fact]
    public void TestLevelReadsTheLoudestChannel()
    {
        // A voice on the second channel of a two-channel buffer, the first channel silent.
        var samples = new float[640];
        for (int frame = 0; frame < 320; frame++) samples[frame * 2 + 1] = frame % 2 == 0 ? 0.02f : -0.02f;
        Assert.Equal(0.2, SoundFloor.Level(samples, 2), 6);
        Assert.Equal(0.2, SoundFloor.Level(samples.Where((_, index) => index % 2 == 1).ToArray()), 6);
        Assert.Equal(0, SoundFloor.Level(Array.Empty<float>()));
        Assert.Equal(1, SoundFloor.Level(Enumerable.Repeat(0.5f, 320).ToArray()));
    }
}

public class EndpointRefinementTests
{
    static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    [Fact]
    public void ARequestEndingOnAnArticleStaysOpenEvenWhenTheSessionWouldAcceptIt()
    {
        Assert.Equal(TaskCompleteness.Verdict.Incomplete, TaskCompleteness.Judge("open the", _ => true));
        Assert.Equal(TaskCompleteness.Verdict.Complete, TaskCompleteness.Judge("open notes", _ => true));
        var endpoint = new VoiceEndpoint { Recognizes = _ => true };
        endpoint.Heard("open the", false, TimeSpan.Zero);
        Assert.IsType<VoiceEndpoint.Decision.KeepListening>(endpoint.Evaluate(Pause));
    }

    [Fact]
    public void ADroppedFillerDoesNotRepeatAsTheTranscriptGrows()
    {
        var endpoint = new VoiceEndpoint();
        var at = TimeSpan.Zero;
        endpoint.Heard("um", false, at);
        Assert.IsType<VoiceEndpoint.Decision.Drop>(endpoint.Evaluate(at += Pause));
        endpoint.Heard("um open notes now", false, at);
        var decision = Assert.IsType<VoiceEndpoint.Decision.Submit>(endpoint.Evaluate(at + Pause));
        Assert.Equal("open notes now", decision.Text);
    }

    [Fact]
    public void NewWordsAfterAnUnfinishedRequestAreAddedToIt()
    {
        var endpoint = new VoiceEndpoint();
        var at = TimeSpan.Zero;
        endpoint.Heard("can you", true, at);
        Assert.IsType<VoiceEndpoint.Decision.KeepListening>(endpoint.Evaluate(at += Pause));
        endpoint.Heard("open notes", false, at);
        var decision = Assert.IsType<VoiceEndpoint.Decision.Submit>(endpoint.Evaluate(at + Pause));
        Assert.Equal("can you open notes", decision.Text);
    }
}
