using System.Collections.Concurrent;

namespace DoomsMagic;

/// Runs a test the way the app runs its listeners: every step on one thread, in order.
static class VoiceTestThread
{
    sealed class Pump : SynchronizationContext
    {
        public readonly BlockingCollection<(SendOrPostCallback Step, object? State)> Queue = new();
        public override void Post(SendOrPostCallback step, object? state)
        {
            try { Queue.Add((step, state)); }
            catch (InvalidOperationException) { }
        }
    }

    /// Runs the body on one thread with its own voice clock, which moves only when a test advances it.
    public static void Run(Func<Task> body)
    {
        var previous = SynchronizationContext.Current;
        var pump = new Pump();
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            var task = Timed(body);
            task.ContinueWith(_ => pump.Queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (step, state) in pump.Queue.GetConsumingEnumerable()) step(state);
            task.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    static async Task Timed(Func<Task> body)
    {
        VoiceClock.Override.Value = new VirtualVoiceTime();
        await body();
    }

    /// Moves the voice clock on, waking each sleeper in order of its due time.
    public static Task Advance(double milliseconds) =>
        VoiceClock.Override.Value is VirtualVoiceTime clock
            ? clock.Advance(TimeSpan.FromMilliseconds(milliseconds))
            : Task.Delay(TimeSpan.FromMilliseconds(milliseconds));

    /// Waits for the condition, moving the voice clock 5 ms a step, for up to the given seconds of voice time.
    public static async Task Until(Func<bool> condition, double seconds = 2)
    {
        var limit = Stopwatch.StartNew();
        for (double waited = 0; !condition() && waited < seconds * 1000 && limit.Elapsed < TimeSpan.FromSeconds(30); waited += 5)
        {
            await Advance(5);
            // Work outside the voice clock, such as a thread pool task, gets real time to finish.
            if (!condition()) await Task.Delay(1);
        }
    }
}

/// Voice time that stands still until a test moves it.
sealed class VirtualVoiceTime : VoiceTime
{
    readonly object gate = new();
    readonly List<(TimeSpan Due, long Order, TaskCompletionSource Wake)> sleepers = new();
    long order;

    public TimeSpan Now { get; private set; } = TimeSpan.FromHours(1);

    public Task Sleep(TimeSpan duration, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled(token);
        if (duration <= TimeSpan.Zero) return Task.CompletedTask;
        var wake = new TaskCompletionSource();
        (TimeSpan, long, TaskCompletionSource) entry;
        lock (gate)
        {
            entry = (Now + duration, order++, wake);
            sleepers.Add(entry);
        }
        token.Register(() =>
        {
            lock (gate) sleepers.Remove(entry);
            wake.TrySetCanceled(token);
        });
        return wake.Task;
    }

    public async Task Advance(TimeSpan span)
    {
        var target = Now + span;
        while (true)
        {
            await Settle();
            (TimeSpan Due, long Order, TaskCompletionSource Wake) next;
            lock (gate)
            {
                var due = sleepers.Where(sleeper => sleeper.Due <= target)
                                  .OrderBy(sleeper => sleeper.Due).ThenBy(sleeper => sleeper.Order).ToList();
                if (due.Count == 0) break;
                next = due[0];
                sleepers.Remove(next);
                if (next.Due > Now) Now = next.Due;
            }
            next.Wake.TrySetResult();
        }
        Now = target;
        await Settle();
    }

    // Lets the work woken so far run on the test thread before time moves again.
    static async Task Settle()
    {
        for (int turn = 0; turn < 4; turn++) await Task.Yield();
    }
}

file sealed class MockSpeechBackend : SpeechBackend
{
    public Exception? PermissionError;
    public bool MicAvailable = true;
    public HashSet<Locale> Supported = new() { new("en-US"), new("zh-Hans-CN"), new("zh-Hant-TW") };
    public HashSet<string> OnDeviceUnsupported = new();

    public int EngineStarts;
    public int EngineRestarts;
    public int RecognitionStarts;
    public int RecognitionCancels;
    public int StopAllCalls;
    public List<Locale> StartedLocales = new();
    public bool AudioMuted;

    Action<SpeechRecognitionEvent>? eventHandler;
    Action<double>? levelHandler;
    Action? configChangeHandler;

    public void CheckPermissions()
    {
        if (PermissionError != null) throw PermissionError;
        if (!MicAvailable) throw new UserIssue("No microphone available.");
    }

    public bool HasMicrophone() => MicAvailable;

    public IReadOnlySet<Locale> SupportedLocales() => Supported;

    public bool SupportsOnDeviceRecognition(Locale locale) =>
        !OnDeviceUnsupported.Contains(locale.Identifier.Replace("_", "-").ToLowerInvariant());

    public void StartRecognition(Locale locale, Action<SpeechRecognitionEvent> onEvent)
    {
        if (!SupportsOnDeviceRecognition(locale))
            throw new UserIssue($"On-device speech is unavailable for {locale.Identifier}.");
        RecognitionStarts++;
        StartedLocales.Add(locale);
        eventHandler = onEvent;
    }

    public void CancelRecognition()
    {
        RecognitionCancels++;
        eventHandler = null;
    }

    public void SetAudioMuted(bool muted) => AudioMuted = muted;

    public void EnsureEngineRunning(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange)
    {
        if (EngineStarts == 0) EngineStarts++;
        levelHandler = onLevel;
        configChangeHandler = onConfigurationChange;
    }

    public void RestartEngine(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange)
    {
        if (!MicAvailable) throw new UserIssue("No microphone available.");
        EngineRestarts++;
        levelHandler = onLevel;
        configChangeHandler = onConfigurationChange;
    }

    public void StopAll()
    {
        StopAllCalls++;
        AudioMuted = false;
        eventHandler = null;
        levelHandler = null;
        configChangeHandler = null;
    }

    public void EmitResult(string text, bool isFinal) => eventHandler?.Invoke(new SpeechRecognitionEvent.Result(text, isFinal));

    public void EmitError(Exception error) => eventHandler?.Invoke(new SpeechRecognitionEvent.Error(error));

    public void EmitLevel(double level) => levelHandler?.Invoke(level);

    public void TriggerConfigurationChange() => configChangeHandler?.Invoke();
}

file static class AudioFixture
{
    public readonly record struct Segment(double DurationSeconds, float Amplitude);

    public static string WriteWav(Segment[] segments, double sampleRate = 16000)
    {
        string url = Path.Combine(Path.GetTempPath(), $"doomsmagic-voice-{Guid.NewGuid()}.wav");
        var samples = new List<float>();
        foreach (var segment in segments)
        {
            int count = (int)(sampleRate * segment.DurationSeconds);
            for (int index = 0; index < count; index++)
            {
                double phase = 2.0 * Math.PI * 440.0 * index / sampleRate;
                samples.Add(segment.Amplitude > 0 ? (float)Math.Sin(phase) * segment.Amplitude : 0);
            }
        }
        LocalSpeech.WriteAudio(url, samples.ToArray(), sampleRate);
        return url;
    }
}

public class ContinuousVoiceTests
{
    static Exception AssistantError(int code) => new SpeechRecognitionError("kAFAssistantErrorDomain", code);
    static readonly VoiceChannelState Listening = new VoiceChannelState.Listening();

    // Type, speak and switch channels

    [Fact]
    public void TestChannelSwitchMuteUnmuteKeepsAudioEngineAlive() => VoiceTestThread.Run(async () =>
    {
        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"));
        var received = new List<(string, bool)>();
        var levels = new List<double>();
        var states = new List<VoiceChannelState>();
        speech.OnStateChange = states.Add;

        await speech.Start(
            (text, final) => received.Add((text, final)),
            levels.Add,
            message => Assert.Fail($"Unexpected error: {message}"));
        Assert.Equal(1, backend.EngineStarts);
        Assert.Equal(Listening, speech.State);

        backend.EmitResult("Tell me how to", false);
        Assert.Equal(("Tell me how to", false), received.Last());

        // Switch to typing channel: mutes audio without tearing down engine tap.
        speech.SetMuted(true);
        Assert.True(backend.AudioMuted);
        Assert.Equal(VoiceInputChannel.Typing, speech.InputChannel);
        Assert.Equal(new VoiceChannelState.MutedForTyping(), speech.State);
        Assert.Equal(0, backend.StopAllCalls);

        backend.EmitLevel(0.8);
        Assert.Equal(0, levels.Last());

        // Switch back to voice channel: rotates recognition on same engine.
        speech.SetMuted(false);
        Assert.False(backend.AudioMuted);
        Assert.Equal(VoiceInputChannel.Voice, speech.InputChannel);
        Assert.Equal(Listening, speech.State);
        Assert.Equal(1, backend.EngineStarts);
        Assert.Equal(2, backend.RecognitionStarts);

        backend.EmitResult("write that in red", true);
        Assert.Equal(("write that in red", true), received.Last());
        Assert.Contains(new VoiceChannelState.MutedForTyping(), states);
    });

    [Fact]
    public void TestTypedCorrectionDiscardsInFlightPartialAndGuardsRace() => VoiceTestThread.Run(async () =>
    {
        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"));
        speech.TypedSwitchGuard = TimeSpan.FromMilliseconds(80);
        var received = new List<(string, bool)>();

        await speech.Start(
            (text, final) => received.Add((text, final)),
            _ => { },
            message => Assert.Fail($"Unexpected error: {message}"));

        backend.EmitResult("Tell me how to mask", false);
        Assert.Single(received);

        // User submits typed correction while mic is live.
        speech.NotifyTypedInput("Tell me how to mask the branch");
        Assert.Equal(2, backend.RecognitionStarts);

        // Immediate trailing speech inside typed-switch guard is suppressed.
        backend.EmitResult("mask the", true);
        Assert.Single(received);

        // After guard expires, spoken follow-up is accepted normally.
        await VoiceTestThread.Advance(100);
        backend.EmitResult("write that in red", true);
        Assert.Equal(2, received.Count);
        Assert.Equal(("write that in red", true), received.Last());
    });

    [Fact]
    public void TestSessionVoiceToTypedChannelSteering() => VoiceTestThread.Run(async () =>
    {
        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"));
        var commands = new List<string>();
        var session = new VoiceLoop(speech, new LocalSpeech(), new SoundMonitor()) { OnCommand = commands.Add };

        session.ToggleMic();
        await VoiceTestThread.Until(() => backend.RecognitionStarts > 0);
        Assert.True(session.Listening);

        backend.EmitResult("Can you hear me?", true);
        await VoiceTestThread.Until(() => commands.Count > 0);
        Assert.Equal(new[] { "Can you hear me?" }, commands);
        Assert.True(session.Listening);

        // Typed follow-up steers the ongoing voice task without turning off listening.
        await VoiceTestThread.Until(() => backend.RecognitionStarts == 2);
        backend.EmitResult("write that in", false);
        session.TypedInput("write that in red");
        backend.EmitResult("write that in blue", true);
        await VoiceTestThread.Advance(50);
        Assert.Equal(new[] { "Can you hear me?" }, commands);
        Assert.True(session.Listening);
        Assert.Equal(1, backend.EngineStarts);
        Assert.Equal(Listening, speech.State);
        session.StopVoice();
        Assert.Equal(new VoiceChannelState.Idle(), speech.State);
    });

    // Open microphone, deduplication, errors, permissions, cancellation

    [Fact]
    public void TestContinuousListeningAcrossPausesAndDedupeFinalizations() => VoiceTestThread.Run(async () =>
    {
        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"),
            deduplicator: new TranscriptDeduplicator(TimeSpan.FromMilliseconds(120)));
        var received = new List<(string Text, bool Final)>();
        var errors = new List<string>();
        Task Turn() => speech.Start((text, final) => received.Add((text, final)), _ => { }, errors.Add);

        await Turn();

        // Partial results build across pauses; duplicate partial is ignored.
        backend.EmitResult("Can you", false);
        backend.EmitResult("Can you", false);
        backend.EmitResult("Can you hear me?", false);
        backend.EmitResult("Can you hear me?", true);
        // Duplicate final, stale partial, and trailing error on same task are all ignored.
        backend.EmitResult("Can you hear me?", true);
        backend.EmitResult("Can you hear", false);
        backend.EmitError(AssistantError(203));

        Assert.Empty(errors);
        Assert.Equal(new[] { "Can you", "Can you hear me?", "Can you hear me?" }, received.Select(item => item.Text));
        Assert.Equal(new[] { false, false, true }, received.Select(item => item.Final));

        // Rapid rotation emitting the same finalized text with different punctuation is deduped.
        await Turn();
        backend.EmitResult("can you hear me", true);
        Assert.Equal(3, received.Count);

        // Idle no-speech (1110) emits empty final so the session renews without error.
        await Turn();
        backend.EmitError(AssistantError(1110));
        Assert.Equal(("", true), received.Last());
        Assert.Empty(errors);

        // After dedup window elapses, an intentional repeated command is accepted.
        await VoiceTestThread.Advance(150);
        await Turn();
        backend.EmitResult("Can you hear me?", true);
        Assert.Equal(("Can you hear me?", true), received.Last());
    });

    [Fact]
    public void TestDeniedPermissionsNoMicUnsupportedLocaleAndCancellation() => VoiceTestThread.Run(async () =>
    {
        static Task Begin(Speech speech, CancellationToken token = default) =>
            speech.Start((_, _) => { }, _ => { }, _ => { }, token);

        // Denied microphone
        var deniedMic = new MockSpeechBackend { PermissionError = new UserIssue("Enable Microphone in Doom's Magic → Permissions.") };
        var micIssue = await Assert.ThrowsAsync<UserIssue>(() => Begin(new Speech(new SoundMonitor(), deniedMic)));
        Assert.Contains("Enable Microphone", micIssue.Message);

        // Denied speech recognition
        var deniedRec = new MockSpeechBackend { PermissionError = new UserIssue("Enable Speech Recognition in Doom's Magic → Permissions.") };
        var recIssue = await Assert.ThrowsAsync<UserIssue>(() => Begin(new Speech(new SoundMonitor(), deniedRec)));
        Assert.Contains("Enable Speech Recognition", recIssue.Message);

        // No microphone available
        var noMic = new MockSpeechBackend { MicAvailable = false };
        var noMicIssue = await Assert.ThrowsAsync<UserIssue>(() => Begin(new Speech(new SoundMonitor(), noMic)));
        Assert.Contains("No microphone", noMicIssue.Message);

        // Unsupported on-device locale
        var badLocale = new MockSpeechBackend { OnDeviceUnsupported = new() { "fr-fr" } };
        var localeIssue = await Assert.ThrowsAsync<UserIssue>(
            () => Begin(new Speech(new SoundMonitor(), badLocale, new Locale("fr-FR"))));
        Assert.Contains("fr-FR", localeIssue.Message);

        // Cancellation before start
        var cancelBackend = new MockSpeechBackend();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Begin(new Speech(new SoundMonitor(), cancelBackend), cancelled.Token));
        Assert.Equal(0, cancelBackend.EngineStarts);
    });

    [Fact]
    public void TestTransientRecognitionErrorsRetryWithBackoffAndExhaustCleanly() => VoiceTestThread.Run(async () =>
    {
        var backend = new MockSpeechBackend();
        var policy = new SpeechErrorPolicy(2, new[] { TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20) });
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"), errorPolicy: policy);
        var received = new List<string>();
        var errors = new List<string>();
        var states = new List<VoiceChannelState>();
        speech.OnStateChange = states.Add;
        Task Turn() => speech.Start((text, final) => { if (final) received.Add(text); }, _ => { }, errors.Add);

        await Turn();

        // First transient error retries automatically and recovers.
        backend.EmitError(AssistantError(203));
        Assert.Equal(1, backend.RecognitionStarts);
        await VoiceTestThread.Until(() => backend.RecognitionStarts == 2);
        Assert.Equal(2, backend.RecognitionStarts);
        Assert.Contains(new VoiceChannelState.Recovering(1), states);
        Assert.Empty(errors);

        backend.EmitResult("write that in red", true);
        Assert.Equal(new[] { "write that in red" }, received);

        // Start next turn, then exhaust retries -> surfaces clean error.
        await Turn();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int starts = backend.RecognitionStarts;
            backend.EmitError(AssistantError(1101));
            if (attempt < 2) await VoiceTestThread.Until(() => backend.RecognitionStarts > starts);
        }
        Assert.Single(errors);
        Assert.Contains("repeated errors", errors[0]);
    });

    [Fact]
    public void TestAudioConfigurationChangeRestartsOrReportsDisconnect() => VoiceTestThread.Run(async () =>
    {
        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"));
        var errors = new List<string>();

        await speech.Start((_, _) => { }, _ => { }, errors.Add);

        // Route change with mic still present restarts engine and keeps listening.
        backend.TriggerConfigurationChange();
        Assert.Equal(1, backend.EngineRestarts);
        Assert.Equal(Listening, speech.State);
        Assert.Empty(errors);

        // Mic unplugged reports disconnect and stops cleanly.
        backend.MicAvailable = false;
        backend.TriggerConfigurationChange();
        Assert.Single(errors);
        Assert.Contains("Microphone disconnected", errors[0]);
        Assert.Equal(1, backend.StopAllCalls);
    });

    // Mandarin requests, locale changes, recorded fixtures and host playback

    [Fact]
    public void TestMandarinLocaleResolutionAndRuntimeSwitching() => VoiceTestThread.Run(async () =>
    {
        Assert.Equal("zh", SpeechLocale.WhisperLanguageCode(new Locale("zh-CN")));
        Assert.Equal("zh", SpeechLocale.WhisperLanguageCode(new Locale("zh-Hans")));
        Assert.Equal("zh", SpeechLocale.WhisperLanguageCode(new Locale("zh-Hant-TW")));
        Assert.Equal("en", SpeechLocale.WhisperLanguageCode(new Locale("en-US")));
        Assert.Equal("auto", SpeechLocale.WhisperLanguageCode(null));

        var args = LocalSpeech.WhisperArguments("/tmp/model.bin", "/tmp/clip.wav", 512, "zh");
        Assert.Contains("-l", args);
        Assert.Equal("zh", args[args.IndexOf("-l") + 1]);
        // Greedy decoding on every core, with a context sized to the phrase instead of the 30-second window.
        Assert.Equal((LocalSpeech.Threads.ToString(), "512", "1", "1"),
            (args[args.IndexOf("-t") + 1], args[args.IndexOf("-ac") + 1], args[args.IndexOf("-bs") + 1], args[args.IndexOf("-bo") + 1]));
        Assert.Contains("-nt", args);
        Assert.Equal(Math.Clamp(Environment.ProcessorCount, 1, 16), LocalSpeech.Threads);
        Assert.Equal(384, LocalSpeech.AudioContext(16000, 16000));
        Assert.Equal(620, LocalSpeech.AudioContext(16000 * 10, 16000));
        Assert.Equal(1500, LocalSpeech.AudioContext(16000 * 60, 16000));

        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"));
        var localeChanges = new List<string>();
        var received = new List<string>();
        speech.OnLocaleChange = locale => localeChanges.Add(locale.Identifier);

        await speech.Start(
            (text, final) => { if (final) received.Add(text); },
            _ => { },
            message => Assert.Fail($"Unexpected error: {message}"));
        Assert.Equal("en-US", speech.ActiveLocale.Identifier);

        // Switch runtime locale to Mandarin (zh-CN resolves to supported zh-Hans-CN).
        speech.SetLocale(new Locale("zh-CN"));
        Assert.Equal("zh-Hans-CN", speech.ActiveLocale.Identifier);
        Assert.Equal(1, backend.EngineStarts);
        Assert.Equal(2, backend.RecognitionStarts);

        backend.EmitResult("回车就可以了。", true);
        Assert.Equal(new[] { "回车就可以了。" }, received);

        // Switch back to English without dropping audio engine.
        speech.SetLocale(new Locale("en-US"));
        Assert.Equal("en-US", speech.ActiveLocale.Identifier);
        Assert.Equal(1, backend.EngineStarts);
        Assert.Contains("zh-Hans-CN", localeChanges);
    });

    [Fact]
    public void TestLocalSpeechMandarinRecordedWavFixtureAndLocaleSwitch() => VoiceTestThread.Run(async () =>
    {
        // Real 16kHz PCM WAV fixture with 3 voiced utterances separated by silence.
        string wav = AudioFixture.WriteWav(new AudioFixture.Segment[]
        {
            new(0.15, 0),
            new(0.35, 0.35f), // Utterance 1 (Mandarin)
            new(0.9, 0),
            new(0.35, 0.35f), // Utterance 2 (Duplicate Mandarin -> deduped)
            new(0.9, 0),
            new(0.35, 0.35f), // Utterance 3 (Revised Mandarin)
            new(0.45, 0)
        });
        try
        {
            string[] script = { "回车就可以了", "回车就可以了。", "不是，把字改大一点" };
            int calls = 0;
            var languages = new List<string?>();
            var localSpeech = new LocalSpeech(
                (samples, rate, _, language, _) =>
                {
                    Assert.True(samples.Length > (int)(rate * 0.2));
                    languages.Add(language);
                    return Task.FromResult(script[Math.Min(calls++, script.Length - 1)]);
                },
                realtimeFilePlayback: false,
                locale: new Locale("zh-Hans"),
                deduplicator: new TranscriptDeduplicator(TimeSpan.FromSeconds(5)));

            var transcripts = new List<string>();
            bool ended = false;
            await localSpeech.Start("fixture.bin", wav, new SoundMonitor(),
                transcripts.Add,
                _ => { },
                message => Assert.Fail($"Unexpected error: {message}"),
                () => ended = true);

            Assert.True(ended);
            // Utterance 2 ("回车就可以了。") deduped against Utterance 1 ("回车就可以了").
            Assert.Equal(new[] { "回车就可以了", "不是，把字改大一点" }, transcripts);
            Assert.Equal(new string?[] { "zh", "zh", "zh" }, languages);
        }
        finally { File.Delete(wav); }
    });

    [Fact]
    public void WhisperStockPhrasesOnNearSilenceAreDropped()
    {
        foreach (string heard in new[] { "you", " You. ", "Thank you.", "thanks for watching!", "Bye.", ".", "…" })
        {
            Assert.Null(WhisperArtefacts.Clean(heard, 0.6, 0.1));
            Assert.Null(WhisperArtefacts.Clean(heard, 2.0, 0.1));
        }
        // Said clearly after a task, "thank you" stays, short or long.
        Assert.Equal("Thank you.", WhisperArtefacts.Clean("Thank you.", 0.6, 0.9));
        Assert.Equal("Thank you.", WhisperArtefacts.Clean("Thank you.", 2.0, 0.2));
        Assert.Equal("You can close it", WhisperArtefacts.Clean("You can close it", 0.6, 0.1));
        Assert.Equal("Speech under voice control.", WhisperArtefacts.Clean("Speech under voice control. Speech under voice control.", 2, 0.9));
        Assert.Equal("Yes. No. Yes.", WhisperArtefacts.CollapseRepeats("Yes. No. Yes."));
        Assert.Equal("Add to diagram. audio", WhisperArtefacts.CollapseRepeats("Add to diagram. Add to diagram! audio"));
    }

    [Fact]
    public void TestLocalSpeechDropsWhisperArtefacts() => VoiceTestThread.Run(async () =>
    {
        string wav = AudioFixture.WriteWav(new AudioFixture.Segment[]
        {
            new(0.2, 0), new(0.5, 0.012f), // A faint start Whisper hears as "you"
            new(1.0, 0), new(0.6, 0.35f),  // "Thank you." said clearly
            new(1.0, 0), new(0.8, 0.35f),  // A sentence Whisper writes twice
            new(1.0, 0)
        });
        try
        {
            string[] script = { "you", "Thank you.", "Speech under voice control. Speech under voice control." };
            int calls = 0;
            var localSpeech = new LocalSpeech((_, _, _, _, _) => Task.FromResult(script[Math.Min(calls++, script.Length - 1)]),
                realtimeFilePlayback: false);
            var transcripts = new List<string>();
            await localSpeech.Start("fixture.bin", wav, new SoundMonitor(), transcripts.Add, _ => { },
                message => Assert.Fail($"Unexpected error: {message}"), () => { });
            Assert.Equal(3, calls);
            Assert.Equal(new[] { "Thank you.", "Speech under voice control." }, transcripts);
        }
        finally { File.Delete(wav); }
    });

    [Fact]
    public void TestLocalSpeechTransientRetryAndCancellation() => VoiceTestThread.Run(async () =>
    {
        string wav = AudioFixture.WriteWav(new AudioFixture.Segment[] { new(0.1, 0), new(0.3, 0.35f), new(0.45, 0) });
        try
        {
            int attempts = 0;
            var localSpeech = new LocalSpeech(
                (_, _, _, _, _) =>
                {
                    attempts++;
                    if (attempts == 1) throw AssistantError(203);
                    return Task.FromResult("回车就可以了");
                },
                realtimeFilePlayback: false,
                locale: new Locale("zh-CN"),
                errorPolicy: new SpeechErrorPolicy(2, new[] { TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10) }));

            var received = new List<string>();
            await localSpeech.Start("fixture.bin", wav, new SoundMonitor(),
                received.Add,
                _ => { },
                message => Assert.Fail($"Unexpected error: {message}"),
                () => { });
            Assert.Equal(new[] { "回车就可以了" }, received);
            Assert.Equal(2, attempts);

            // Stop cancels in-flight transcription and suppresses late callbacks.
            bool decoding = false;
            var slowSpeech = new LocalSpeech(
                async (_, _, _, _, token) =>
                {
                    decoding = true;
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    return "late result";
                },
                realtimeFilePlayback: false);
            var lateText = new List<string>();
            using var cancel = new CancellationTokenSource();
            var clock = Stopwatch.StartNew();
            var task = slowSpeech.Start("fixture.bin", wav, new SoundMonitor(),
                lateText.Add, _ => { }, _ => { }, () => { }, cancel.Token);
            await VoiceTestThread.Until(() => decoding);
            slowSpeech.Stop();
            cancel.Cancel();
            try { await task; }
            catch (OperationCanceledException) { }
            Assert.Empty(lateText);
            Assert.Equal(new VoiceChannelState.Idle(), slowSpeech.State);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5));
        }
        finally { File.Delete(wav); }
    });

    [Fact]
    public void TestHostPlaybackDistinguishedFromNewCommand() => VoiceTestThread.Run(async () =>
    {
        // 1. Unit tests on HostPlaybackGate for Mandarin and English read-aloud.
        var gate = new HostPlaybackGate(TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(4));
        gate.Update(HostPlaybackState.HostReadAloud("ChatGPT", "好的，我现在帮你按回车发送这条消息。"));
        Assert.Equal(PlaybackDecision.SuppressEcho, gate.Evaluate("我现在帮你按回车发送"));
        Assert.Equal(PlaybackDecision.AllowBargeIn, gate.Evaluate("停止"));
        Assert.Equal(PlaybackDecision.AllowBargeIn, gate.Evaluate("别说了"));
        Assert.Equal(PlaybackDecision.Allow, gate.Evaluate("回车就可以了"));

        gate.Update(HostPlaybackState.HostReadAloud("ChatGPT", "To mask the branch, add a layer mask and paint with black."));
        Assert.Equal(PlaybackDecision.SuppressEcho, gate.Evaluate("add a layer mask and paint with black"));
        Assert.Equal(PlaybackDecision.AllowBargeIn, gate.Evaluate("stop"));

        // Unknown host playback (no reference text) suppresses non-barge-in audio.
        gate.Update(HostPlaybackState.HostReadAloud("ChatGPT", null));
        Assert.True(gate.IsAudioGated());
        Assert.Equal(PlaybackDecision.SuppressHostPlayback, gate.Evaluate("some played audio"));
        Assert.Equal(PlaybackDecision.AllowBargeIn, gate.Evaluate("stop listening"));

        // After playback ends, tail guard protects acoustic reverb, then resumes.
        gate.Update(HostPlaybackState.Inactive);
        Assert.True(gate.IsAudioGated());
        await VoiceTestThread.Advance(80);
        Assert.False(gate.IsAudioGated());
        Assert.Equal(PlaybackDecision.Allow, gate.Evaluate("write that in red"));

        // 2. End-to-end through Speech with host read-aloud active.
        var backend = new MockSpeechBackend();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("zh-CN"),
            playbackGate: new HostPlaybackGate(TimeSpan.FromMilliseconds(40), TimeSpan.FromSeconds(4)));
        var received = new List<string>();
        await speech.Start(
            (text, final) => { if (final && text.Length > 0) received.Add(text); },
            _ => { },
            message => Assert.Fail($"Unexpected error: {message}"));

        speech.SetHostPlayback(HostPlaybackState.HostReadAloud("ChatGPT", "好的，我现在帮你按回车发送这条消息。"));
        backend.EmitResult("我现在帮你按回车发送", true);
        Assert.Empty(received);

        // Explicit Mandarin barge-in command passes through during playback.
        backend.EmitResult("停止", true);
        Assert.Equal(new[] { "停止" }, received);

        // The assistant's own playback mutes backend audio and resumes after tail guard.
        speech.SetHostPlayback(HostPlaybackState.Assistant("Yes, I can hear you"));
        Assert.True(backend.AudioMuted);
        Assert.Equal(new VoiceChannelState.PausedForPlayback(new PlaybackSource.AssistantSpeech()), speech.State);
        speech.SetHostPlayback(HostPlaybackState.Inactive);
        Assert.True(backend.AudioMuted);
        await VoiceTestThread.Until(() => !backend.AudioMuted);
        Assert.False(backend.AudioMuted);
        Assert.Equal(Listening, speech.State);

        // 3. End-to-end through LocalSpeech with a recorded WAV fixture during host read-aloud.
        string wav = AudioFixture.WriteWav(new AudioFixture.Segment[]
        {
            new(0.1, 0),
            new(0.3, 0.35f), // Echo of host read-aloud -> suppressed
            new(0.9, 0),
            new(0.3, 0.35f), // Distinct new Mandarin command -> allowed
            new(0.45, 0)
        });
        try
        {
            string[] lines = { "我现在帮你按回车发送", "回车就可以了" };
            int index = 0;
            var localSpeech = new LocalSpeech(
                (_, _, _, _, _) => Task.FromResult(lines[Math.Min(index++, lines.Length - 1)]),
                realtimeFilePlayback: false,
                locale: new Locale("zh-Hans"));
            localSpeech.SetHostPlayback(HostPlaybackState.HostReadAloud("ChatGPT", "好的，我现在帮你按回车发送这条消息。"));

            var localReceived = new List<string>();
            await localSpeech.Start("fixture.bin", wav, new SoundMonitor(),
                localReceived.Add,
                _ => { },
                message => Assert.Fail($"Unexpected error: {message}"),
                () => { });
            Assert.Equal(new[] { "回车就可以了" }, localReceived);
        }
        finally { File.Delete(wav); }
    });
}
