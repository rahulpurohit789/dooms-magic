namespace DoomsMagic;

file sealed class TestDictation : Dictation
{
    public int Turns;
    public int Stops;
    public Action<string, bool>? Transcript;

    public Task Start(Action<string, bool> onText, Action<double> onLevel, Action<string> onError,
                      CancellationToken token = default)
    {
        Turns++;
        Transcript = onText;
        return Task.CompletedTask;
    }

    public void Stop()
    {
        Stops++;
        Transcript = null;
    }
}

public class VoiceEditing
{
    [Fact]
    public void TestTypedCorrectionSupersedesDelayedVoiceFinal() => VoiceTestThread.Run(async () =>
    {
        var mic = new TestDictation();
        var commands = new List<string>();
        var session = new VoiceLoop(mic, new LocalSpeech(), new SoundMonitor()) { OnCommand = commands.Add };
        session.ToggleMic();
        await Task.Yield();
        var oldTurn = mic.Transcript;
        Assert.NotNull(oldTurn);
        oldTurn("While you're doing that, can you hear me?", false);
        Assert.Equal("While you're doing that, can you hear me?", session.Partial);
        session.TypedInput("Can you hear me?");
        oldTurn("While you're doing that, can you hear me?", true);
        await VoiceTestThread.Advance(200);
        Assert.Empty(commands);
        Assert.Equal("", session.Partial);
        Assert.Equal(2, mic.Turns);
        Assert.True(session.Listening);
        session.StopVoice();
    });

    [Fact]
    public void TestWaitingAcrossIdleAndParallelRequests() => VoiceTestThread.Run(async () =>
    {
        var mic = new TestDictation();
        var commands = new List<string>();
        var session = new VoiceLoop(mic, new LocalSpeech(), new SoundMonitor()) { OnCommand = commands.Add };
        session.ToggleMic();
        string[] heard = { "", "Can you hear me?", "Meanwhile, can you hear me?", "stop listening" };
        for (int index = 0; index < heard.Length; index++)
        {
            await VoiceTestThread.Until(() => mic.Turns > index);
            Assert.Equal(index + 1, mic.Turns);
            Assert.True(session.Listening);
            Assert.Equal(0, mic.Stops);
            mic.Transcript?.Invoke(heard[index], true);
            // A request runs once its words have stopped for the pause.
            int expected = heard.Take(index + 1).Count(words => words.Length > 0 && words != "stop listening");
            await VoiceTestThread.Until(() => commands.Count == expected);
        }
        await Task.Yield();
        Assert.False(session.Listening);
        Assert.Equal(1, mic.Stops);
        Assert.Equal(new[] { "Can you hear me?", "Meanwhile, can you hear me?" }, commands);
    });

    [Fact]
    public void AFailingCommandIsReportedAndListeningGoesOn() => VoiceTestThread.Run(async () =>
    {
        var mic = new TestDictation();
        var statuses = new List<string>();
        var session = new VoiceLoop(mic, new LocalSpeech(), new SoundMonitor())
        {
            OnCommand = _ => throw new UserIssue("Choose a model first."),
            OnStatus = statuses.Add
        };
        session.ToggleMic();
        await VoiceTestThread.Until(() => mic.Turns == 1);
        mic.Transcript?.Invoke("Open the chart", true);
        await VoiceTestThread.Until(() => statuses.Contains("Choose a model first."));
        Assert.Contains("Choose a model first.", statuses);
        Assert.True(session.Listening);
        session.StopVoice();
    });

    [Fact]
    public void TestStopCancelsIdleRenewal() => VoiceTestThread.Run(async () =>
    {
        var mic = new TestDictation();
        var session = new VoiceLoop(mic, new LocalSpeech(), new SoundMonitor());
        session.ToggleMic();
        await Task.Yield();
        var transcript = mic.Transcript;
        Assert.NotNull(transcript);
        transcript("", true);
        session.ToggleMic();
        await VoiceTestThread.Advance(200);
        Assert.Equal(1, mic.Turns);
        Assert.False(session.Listening);
    });

    [Fact]
    public void TestSpokenHypothesisRunsOnceAfterSilence() => VoiceTestThread.Run(async () =>
    {
        var mic = new TestDictation();
        var commands = new List<string>();
        var statuses = new List<string>();
        var session = new VoiceLoop(mic, new LocalSpeech(), new SoundMonitor())
        {
            OnCommand = commands.Add, OnStatus = statuses.Add,
            Timing = new VoiceEndpoint.Timing { Pause = TimeSpan.FromMilliseconds(40) }
        };
        session.ToggleMic();
        await Task.Yield();
        var turn = mic.Transcript!;
        turn("Can you", false);
        turn("Can you hear me?", false);
        await VoiceTestThread.Until(() => commands.Count > 0);
        // The recognizer's own final for the same words arrives after the turn moved on.
        turn("Can you hear me?", true);
        await VoiceTestThread.Advance(50);
        Assert.Equal(new[] { "Can you hear me?" }, commands);
        Assert.Contains("Can you hear me?", statuses);
        Assert.Equal(2, mic.Turns);

        // The assistant's voice closes the microphone and its end opens it again.
        session.GateMicrophone(true);
        Assert.Equal(1, mic.Stops);
        Assert.True(session.Listening);
        session.GateMicrophone(false);
        await VoiceTestThread.Until(() => mic.Turns == 3);
        Assert.Equal(3, mic.Turns);
        int stops = 0;
        session.OnStop = () => stops++;
        mic.Transcript!("Stop.", true);
        await VoiceTestThread.Until(() => stops > 0);
        Assert.Equal(1, stops);
        session.StopVoice();
        Assert.False(session.Listening);
    });

    [Fact]
    public void TestVoiceFileRunsThroughTheLocalEngine() => VoiceTestThread.Run(async () =>
    {
        string wav = Path.Combine(Path.GetTempPath(), $"doomsmagic-voice-{Guid.NewGuid()}.wav");
        var samples = new float[16000 * 2];
        for (int index = 3200; index < 9600; index++) samples[index] = (float)Math.Sin(2 * Math.PI * 440 * index / 16000) * 0.35f;
        LocalSpeech.WriteAudio(wav, samples, 16000);
        try
        {
            var commands = new List<string>();
            var statuses = new List<string>();
            var local = new LocalSpeech((_, _, _, _, _) => Task.FromResult("Can you hear me?"), realtimeFilePlayback: false);
            var session = new VoiceLoop(new TestDictation(), local, new SoundMonitor(), "fixture.bin", wav,
                _ => Task.CompletedTask) { OnCommand = commands.Add, OnStatus = statuses.Add };
            session.ToggleMic();
            Assert.True(session.Listening);
            await VoiceTestThread.Until(() => !session.Listening);
            Assert.Equal(new[] { "Can you hear me?" }, commands);
            Assert.Contains("Preparing speech", statuses);
            Assert.False(session.Listening);
        }
        finally { File.Delete(wav); }
    });

    [Fact]
    public void TestUtteranceUsesSilenceAndResets()
    {
        var detector = new Utterance();
        var chunk = Enumerable.Repeat(0.08f, 1600).ToArray();
        // Half a second of quiet inside a sentence does not end it.
        foreach (double level in new[] { 0.0, 0.8, 0.8, 0, 0, 0, 0, 0, 0.9, 0, 0, 0, 0, 0, 0 })
            Assert.Null(detector.Append(chunk, 16000, level));
        var ended = Enumerable.Range(0, 3).Select(_ => detector.Append(chunk, 16000, 0)).OfType<float[]>().ToList();
        Assert.Single(ended);
        Assert.Null(detector.Append(chunk, 16000, 0));
    }

    [Fact]
    public void TestSoundRulePhrasing()
    {
        foreach (string text in new[] { "Remember that when I snap my fingers, exit full screen.",
            "exit full screen on snap", "snapping = un full screen", "when I snap exit fullscreen" })
            Assert.Equal(new RuleCommand.Save(new RuleTrigger.Sound(SoundCue.Snap), "Exit full screen"), RuleCommand.From(text));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Sound(SoundCue.Clap), "Enter full screen"), RuleCommand.From("When I clap, go full-screen"));
        Assert.Equal(new RuleCommand.Forget("snap"), RuleCommand.From("Forget the snap rule"));
        Assert.Null(RuleCommand.From("Explain how to exit full screen on snap"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Sound(SoundCue.Snap), "open Calendar"), RuleCommand.From("When I snap, open Calendar"));
    }

    [Fact]
    public void TestOpenEndedRules()
    {
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Phrase("start my day"), "summarize my meetings and deadlines"),
            RuleCommand.From("When I say “start my day”, summarize my meetings and deadlines"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Phrase("lunch"), "write a note saying LUNCH at 2:30"),
            RuleCommand.From("When I type lunch then write a note saying LUNCH at 2:30"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Application("Notepad"), "make it bigger"),
            RuleCommand.From("Whenever I switch to Notepad, make it bigger"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Instruction(), "I prefer examples in C#"),
            RuleCommand.From("Remember that I prefer examples in C#"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Instruction(), "When I ask for a recipe, use grams"),
            RuleCommand.From("When I ask for a recipe, use grams"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Instruction(), "When reviewing code, start with the most important bug"),
            RuleCommand.From("Rule: When reviewing code, start with the most important bug"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Phrase("my shortcut"), "show it on the other screen"),
            RuleCommand.From("Rule: my shortcut = show it on the other screen"));
        Assert.Null(RuleCommand.From("What happens when I say hello, is it saved?"));
        Assert.Null(RuleCommand.From("2 + 2 = 4"));
    }
}
