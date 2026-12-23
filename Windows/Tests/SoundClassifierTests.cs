namespace DoomsMagic;

// Controlled media for the detector that stands in for the Mac's system sound classifier.
public class SoundClassifierTests
{
    static readonly AudioCueKind[] Sharp = { new AudioCueKind.Snap(), new AudioCueKind.Clap(), new AudioCueKind.Knock() };
    static readonly AudioCueKind[] All =
    {
        new AudioCueKind.Snap(), new AudioCueKind.Clap(), new AudioCueKind.Knock(), new AudioCueKind.Whistle()
    };

    static float[] Room(double seconds, double rate = 16000) => SoundFixture.Noise(seconds, 0.002, 11, rate);

    static List<AudioClassificationFrame> Frames(float[] samples, double rate = 16000)
    {
        var frames = new List<AudioClassificationFrame>();
        var classifier = new SoundClassifier(frames.Add, () => Assert.Fail("Unexpected failure"));
        for (int offset = 0; offset < samples.Length; offset += 320)
            classifier.Analyze(samples[offset..Math.Min(samples.Length, offset + 320)], rate);
        classifier.Finish();
        return frames;
    }

    [Fact]
    public async Task SnapIsHeardOnceWithHighCertainty()
    {
        var recording = SoundFixture.Place(Room(2), 1.0, SoundFixture.Snap());
        var events = await SoundMonitor.ClassifySamples(recording, 16000, Sharp);
        var heard = Assert.Single(events);
        Assert.Equal(new AudioCueKind.Snap(), heard.Cue);
        Assert.Equal(SignalCertainty.High, heard.Certainty);
        Assert.True(heard.Confidence >= 0.99);
        Assert.InRange(heard.Timestamp, 1.0, 1.6);
        Assert.Equal(new AudioSourcePath.RecordedFile("memory"), heard.SourcePath);
    }

    [Fact]
    public async Task ClapIsHeardAsAClapAndNotAsASnap()
    {
        var recording = SoundFixture.Place(Room(2), 0.8, SoundFixture.Clap());
        var events = await SoundMonitor.ClassifySamples(recording, 16000, Sharp);
        var heard = Assert.Single(events);
        Assert.Equal(new AudioCueKind.Clap(), heard.Cue);
        Assert.True(heard.Confidence >= 0.90);

        // Watching only for snaps, a clap stays silent.
        Assert.Empty(await SoundMonitor.ClassifySamples(recording, 16000, new[] { new AudioCueKind.Snap() }));
        // And a snap never passes for a clap.
        var snap = SoundFixture.Place(Room(2), 0.8, SoundFixture.Snap());
        Assert.Empty(await SoundMonitor.ClassifySamples(snap, 16000, new[] { new AudioCueKind.Clap() }));
    }

    [Fact]
    public async Task KnockAndWhistleAreNonWordCues()
    {
        var knock = SoundFixture.Place(Room(2), 0.7, SoundFixture.Knock());
        var heardKnock = Assert.Single(await SoundMonitor.ClassifySamples(knock, 16000, All));
        Assert.Equal(new AudioCueKind.Knock(), heardKnock.Cue);

        var whistle = SoundFixture.Place(Room(2.5), 0.7, SoundFixture.Whistle());
        var heardWhistle = Assert.Single(await SoundMonitor.ClassifySamples(whistle, 16000, All));
        Assert.Equal(new AudioCueKind.Whistle(), heardWhistle.Cue);
    }

    [Fact]
    public async Task RepeatedSignalFiresOncePerGesture()
    {
        var recording = Room(6);
        foreach (double at in new[] { 1.0, 2.5, 4.0 }) SoundFixture.Place(recording, at, SoundFixture.Snap());
        var events = await SoundMonitor.ClassifySamples(recording, 16000, Sharp);
        Assert.Equal(3, events.Count);
        Assert.Equal(3, events.Select(heard => heard.Id).Distinct().Count());
        Assert.All(events, heard => Assert.Equal(new AudioCueKind.Snap(), heard.Cue));
        Assert.True(events[1].Timestamp - events[0].Timestamp > 1.3 && events[2].Timestamp - events[1].Timestamp > 1.3);

        // Two snaps inside the quiet interval are one gesture.
        var close = Room(3);
        SoundFixture.Place(close, 1.0, SoundFixture.Snap());
        SoundFixture.Place(close, 1.35, SoundFixture.Snap());
        Assert.Single(await SoundMonitor.ClassifySamples(close, 16000, Sharp));
    }

    [Fact]
    public async Task SilenceNoiseSpeechAndMusicNeverFire()
    {
        Assert.Empty(await SoundMonitor.ClassifySamples(SoundFixture.Silence(3), 16000, All));
        Assert.Empty(await SoundMonitor.ClassifySamples(SoundFixture.Noise(4, 0.1, 2), 16000, All));
        // Noise that starts and stops abruptly is not a cue either.
        var gated = SoundFixture.Place(Room(4), 1.0, SoundFixture.Noise(1.2, 0.3, 4));
        Assert.Empty(await SoundMonitor.ClassifySamples(gated, 16000, All));

        foreach (int seed in new[] { 3, 4, 5, 6 })
        {
            var speech = SoundFixture.Place(Room(8), 0, SoundFixture.Speech(8, 110 + 20 * seed, 0.4, seed));
            Assert.Empty(await SoundMonitor.ClassifySamples(speech, 16000, All));
        }
        var music = SoundFixture.Music(10);
        Assert.Empty(await SoundMonitor.ClassifySamples(music, 16000, All));
    }

    [Fact]
    public async Task ARunOfClicksIsAtMostOneGesture()
    {
        // Typing: sharp clicks a fifth of a second apart. Only the first can pass for a cue.
        var typing = Room(5);
        for (int key = 0; key < 12; key++) SoundFixture.Place(typing, 1.0 + key * 0.2, SoundFixture.Snap(0.2));
        var events = await SoundMonitor.ClassifySamples(typing, 16000, All);
        Assert.True(events.Count <= 1);
        Assert.All(events, heard => Assert.InRange(heard.Timestamp, 1.0, 1.6));
    }

    [Fact]
    public void SpeechAndMusicAreNamedInTheFrames()
    {
        var speech = Frames(SoundFixture.Place(Room(6), 0, SoundFixture.Speech(6)));
        Assert.Contains(speech, frame => frame.TopIdentifier == SoundClassifier.Speech);
        Assert.True(speech.Skip(10).Count(frame => frame.SpeechConfidence > 0.45) > speech.Count / 2);
        Assert.DoesNotContain(speech, frame => frame.TopIdentifier is SoundClassifier.Snapping or SoundClassifier.Clapping);

        var music = Frames(SoundFixture.Music(8));
        Assert.True(music.Skip(25).All(frame => frame.MusicConfidence > 0.45));
        Assert.Equal(SoundClassifier.Music, music[^1].TopIdentifier);

        var quiet = Frames(SoundFixture.Silence(1));
        Assert.All(quiet, frame => Assert.Equal(SoundClassifier.Silence, frame.TopIdentifier));
        Assert.Equal(0.1, quiet[1].Timestamp - quiet[0].Timestamp, 6);
    }

    [Fact]
    public async Task MediaPlaybackMasksACueUnlessUncertainEventsAreAllowed()
    {
        var recording = SoundFixture.Music(8, 0.03);
        SoundFixture.Place(recording, 5.0, SoundFixture.Snap(0.95));
        Assert.Empty(await SoundMonitor.ClassifySamples(recording, 16000, Sharp));

        var allowed = AudioEventGate.Config.Default with { AllowUncertainEvents = true };
        var heard = Assert.Single(await SoundMonitor.ClassifySamples(recording, 16000, Sharp, config: allowed));
        Assert.Equal(SignalCertainty.Uncertain, heard.Certainty);
        Assert.Contains("music", heard.UncertaintyNote);
        Assert.Contains("uncertain", heard.SpokenSummary);

        // A sound no louder than the music around it is not a cue at any setting.
        var level = SoundFixture.Music(8, 0.3);
        SoundFixture.Place(level, 5.0, SoundFixture.Snap(0.3));
        Assert.Empty(await SoundMonitor.ClassifySamples(level, 16000, Sharp, config: allowed));
    }

    [Fact]
    public async Task OverlappingSpeakersNeverFireAndLabelACueBetweenThem()
    {
        var talk = SoundFixture.Speech(8, 105, 0.3, 21);
        SoundFixture.Place(talk, 0, SoundFixture.Speech(8, 190, 0.3, 22));
        SoundFixture.Place(talk, 0, Room(8));
        Assert.Empty(await SoundMonitor.ClassifySamples(talk, 16000, All));

        // A loud snap over two quiet talkers is reported only when asked for, and labeled.
        var allowed = AudioEventGate.Config.Default with { AllowUncertainEvents = true };
        var crowd = SoundFixture.Speech(8, 105, 0.02, 21);
        SoundFixture.Place(crowd, 0, SoundFixture.Speech(8, 190, 0.02, 22));
        SoundFixture.Place(crowd, 5.0, SoundFixture.Snap(0.95));
        Assert.Empty(await SoundMonitor.ClassifySamples(crowd, 16000, Sharp));
        var masked = Assert.Single(await SoundMonitor.ClassifySamples(crowd, 16000, Sharp, config: allowed));
        Assert.Equal(SignalCertainty.Uncertain, masked.Certainty);
        Assert.NotNull(masked.UncertaintyNote);

        // The same over one talker, who pauses between words, names the speech.
        var single = SoundFixture.Speech(8, 120, 0.03, 23);
        SoundFixture.Place(single, 5.0, SoundFixture.Snap(0.95));
        Assert.Empty(await SoundMonitor.ClassifySamples(single, 16000, Sharp));
        var heard = Assert.Single(await SoundMonitor.ClassifySamples(single, 16000, Sharp, config: allowed));
        Assert.Equal(SignalCertainty.Uncertain, heard.Certainty);
        Assert.Equal("overlapping speech", heard.UncertaintyNote);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(48000)]
    public async Task OtherSampleRatesHearTheSameCues(int rate)
    {
        var clap = SoundFixture.Place(Room(2, rate), 0.9, SoundFixture.Clap(rate: rate), rate);
        Assert.Equal(new AudioCueKind.Clap(), Assert.Single(await SoundMonitor.ClassifySamples(clap, rate, Sharp)).Cue);
        if (rate < 16000) return; // a snap rings above what an 8 kHz recording keeps
        var snap = SoundFixture.Place(Room(2, rate), 0.9, SoundFixture.Snap(rate: rate), rate);
        Assert.Equal(new AudioCueKind.Snap(), Assert.Single(await SoundMonitor.ClassifySamples(snap, rate, Sharp)).Cue);
    }

    [Fact]
    public async Task QuietAndNoisyRoomsKeepTheirCertainty()
    {
        // A soft snap in a quiet room still counts.
        var soft = SoundFixture.Place(SoundFixture.Noise(2, 0.0005, 8), 1.0, SoundFixture.Snap(0.05));
        Assert.Single(await SoundMonitor.ClassifySamples(soft, 16000, Sharp));
        // The same snap buried in a loud room does not.
        var buried = SoundFixture.Place(SoundFixture.Noise(4, 0.05, 8), 3.0, SoundFixture.Snap(0.05));
        Assert.Empty(await SoundMonitor.ClassifySamples(buried, 16000, Sharp));
        // A clear snap over steady room noise is still heard once the floor has settled.
        var steady = SoundFixture.Place(SoundFixture.Noise(4, 0.02, 8), 3.0, SoundFixture.Snap(0.9));
        Assert.Single(await SoundMonitor.ClassifySamples(steady, 16000, Sharp));
    }

    [Fact]
    public void LiveBuffersReachTheHandlerOnceAndSuppressionHolds() => MainActor.Run(async () =>
    {
        var monitor = new SoundMonitor();
        var events = new List<AudioTriggerEvent>();
        int failures = 0;
        monitor.Start(Sharp, events.Add, () => failures++);

        var recording = SoundFixture.Place(Room(2), 1.0, SoundFixture.Snap());
        Feed(monitor, recording);
        await monitor.Drain();
        Assert.Equal(new AudioCueKind.Snap(), Assert.Single(events).Cue);
        Assert.Equal(new AudioSourcePath.LocalMicrophone(), events[0].SourcePath);

        // While Doom's Magic speaks or plays media the same sound is ignored.
        monitor.SetSuppressed(true, "Doom's Magic speaking");
        Feed(monitor, recording);
        await monitor.Drain();
        Assert.Single(events);
        Assert.Equal("Doom's Magic speaking", monitor.SuppressionReason);

        monitor.SetSuppressed(false);
        Feed(monitor, recording);
        await monitor.Drain();
        Assert.Equal(2, events.Count);

        // After stopping, buffers are dropped and nothing is left to wait for.
        var closing = monitor.Drain();
        monitor.Stop();
        await closing;
        Feed(monitor, recording);
        await monitor.Drain();
        Assert.Equal(2, events.Count);
        Assert.Equal(0, failures);
    });

    [Fact]
    public void ReentrantHandlersDoNotFireTwice() => MainActor.Run(async () =>
    {
        var monitor = new SoundMonitor();
        var engine = new EventTriggerEngine();
        engine.Register(new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Snap()), "Exit full screen"));
        int fired = 0, heard = 0;
        void Handle(AudioTriggerEvent sound)
        {
            heard++;
            // The handler evaluates the same event twice and restarts monitoring from inside the callback.
            if (engine.Evaluate(new TriggerSignal.Audio(sound)) is TriggerDispatchDecision.Fire) fired++;
            if (engine.Evaluate(new TriggerSignal.Audio(sound)) is TriggerDispatchDecision.Fire) fired++;
            monitor.Stop();
            monitor.Start(Sharp, Handle, () => { });
        }
        monitor.Start(Sharp, Handle, () => { });
        Feed(monitor, SoundFixture.Place(Room(2), 1.0, SoundFixture.Snap()));
        await monitor.Drain();
        Assert.Equal(1, heard);
        Assert.Equal(1, fired);
        Assert.True(monitor.IsMonitoring);
        monitor.Stop();
    });

    [Fact]
    public async Task UnmeasurableConfidenceNeverCounts()
    {
        var gate = new AudioEventGate();
        var nan = new AudioClassificationFrame(1.0, "finger_snapping", double.NaN);
        Assert.Null(gate.Accept(nan, Sharp));
        Assert.Null(gate.Accept(nan with { Timestamp = 1.1 }, Sharp));
        var sure = new AudioClassificationFrame(double.NaN, "finger_snapping", 0.999);
        Assert.Null(gate.Accept(sure, Sharp));
        Assert.Null(gate.Accept(sure, Sharp));

        var legacy = new SoundGate();
        Assert.False(legacy.Accept(SoundCue.Snap, double.NaN, 1.0));
        Assert.False(legacy.Accept(SoundCue.Snap, double.NaN, 1.1));
        Assert.False(legacy.Accept(SoundCue.Snap, 0.999, double.NaN));
        Assert.False(legacy.Accept(SoundCue.Snap, 0.999, double.NaN));

        // Samples far beyond full scale are clipped rather than overflowing into NaN scores.
        var loud = SoundFixture.Place(Room(2), 1.0, SoundFixture.Snap());
        for (int i = 0; i < loud.Length; i++) loud[i] *= float.MaxValue;
        foreach (var heard in await SoundMonitor.ClassifySamples(loud, 44100, Sharp))
            Assert.False(double.IsNaN(heard.Confidence));
        foreach (var heard in await SoundMonitor.ClassifySamples(loud, 16000, Sharp))
            Assert.False(double.IsNaN(heard.Confidence));
    }

    [Fact]
    public void CaptureKeepsFlowingWhileAHandlerRuns()
    {
        var monitor = new SoundMonitor();
        bool appended = false;
        void Handle(AudioTriggerEvent sound)
        {
            // The capture thread appends while the handler is still running.
            appended = Task.Run(() => monitor.Append(16000, () => new float[320])).Wait(TimeSpan.FromSeconds(2));
        }
        monitor.Start(Sharp, Handle, () => { });
        var frame = new AudioClassificationFrame(1.0, "finger_snapping", 0.999);
        monitor.FeedClassification(frame);
        monitor.FeedClassification(frame with { Timestamp = 1.1 });
        monitor.Stop();
        Assert.True(appended);
    }

    [Fact]
    public void BrokenAudioFailsOnceAndAllowsARetry() => MainActor.Run(async () =>
    {
        var monitor = new SoundMonitor();
        int failures = 0;
        var events = new List<AudioTriggerEvent>();
        monitor.Start(Sharp, events.Add, () => failures++);
        var done = monitor.Drain();
        monitor.Append(16000, () => new[] { 0f, float.NaN, 0f });
        monitor.Append(16000, () => new[] { float.NaN });
        await done;
        for (int i = 0; i < 100 && monitor.IsMonitoring; i++) await Task.Delay(10);
        Assert.False(monitor.IsMonitoring);
        Assert.Equal(1, failures);

        monitor.Start(Sharp, events.Add, () => failures++);
        Feed(monitor, SoundFixture.Place(Room(2), 1.0, SoundFixture.Snap()));
        await monitor.Drain();
        Assert.Single(events);
        monitor.Stop();

        var failed = await Assert.ThrowsAsync<UserIssue>(() =>
            SoundMonitor.ClassifySamples(new[] { 0f, float.PositiveInfinity }, 16000, Sharp));
        Assert.Equal("Sound classification failed on the supplied audio.", failed.Message);
        var unsupported = await Assert.ThrowsAsync<UserIssue>(() => SoundMonitor.ClassifySamples(new float[100], 4000, Sharp));
        Assert.Equal("Unsupported audio sample rate (4000.0 Hz).", unsupported.Message);
    });

    [Fact]
    public async Task WaveFilesOfEveryCommonLayoutAreRead()
    {
        var recording = SoundFixture.Place(Room(2), 1.0, SoundFixture.Clap());
        string folder = Path.Combine(AppPaths.Data, "sounds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string plain = Path.Combine(folder, "clap.wav");
            File.WriteAllBytes(plain, SoundFixture.Wave(recording));
            var heard = Assert.Single(await SoundMonitor.ClassifyFile(plain, Sharp));
            Assert.Equal(new AudioCueKind.Clap(), heard.Cue);
            Assert.Equal(new AudioSourcePath.RecordedFile("clap.wav"), heard.SourcePath);
            Assert.Single(await SoundMonitor.ClassifyFile(new Uri(plain), Sharp));

            // Stereo floating point with an extra chunk before the samples.
            string stereo = Path.Combine(folder, "stereo.wav");
            using (var writer = new BinaryWriter(File.Create(stereo)))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(0);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((short)3);
                writer.Write((short)2);
                writer.Write(16000);
                writer.Write(16000 * 8);
                writer.Write((short)8);
                writer.Write((short)32);
                writer.Write(Encoding.ASCII.GetBytes("LIST"));
                writer.Write(3);
                writer.Write(new byte[] { 1, 2, 3, 0 });
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(recording.Length * 8);
                foreach (float sample in recording) { writer.Write(sample); writer.Write(0f); }
            }
            Assert.Equal(new AudioCueKind.Clap(), Assert.Single(await SoundMonitor.ClassifyFile(stereo, Sharp)).Cue);

            string broken = Path.Combine(folder, "notes.txt");
            File.WriteAllText(broken, "not audio");
            var issue = await Assert.ThrowsAsync<UserIssue>(() => SoundMonitor.ClassifyFile(broken, Sharp));
            Assert.Equal("Could not read audio file: notes.txt", issue.Message);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void CaptureBuffersOfSixteenBitSamplesAreAccepted() => MainActor.Run(async () =>
    {
        var monitor = new SoundMonitor();
        var events = new List<AudioTriggerEvent>();
        monitor.Start(Sharp, events.Add, () => { });
        var recording = SoundFixture.Place(Room(2), 1.0, SoundFixture.Snap());
        byte[] wave = SoundFixture.Wave(recording);
        for (int offset = 44; offset < wave.Length; offset += 640)
        {
            int count = Math.Min(640, wave.Length - offset);
            monitor.Append(16000, wave[offset..(offset + count)], count);
        }
        monitor.Append(16000, new byte[16000], 16000);
        await monitor.Drain();
        Assert.Single(events);
        monitor.Stop();
    });

    [Fact]
    public async Task FilesAreReadOffTheCallersThread()
    {
        if (OperatingSystem.IsWindows()) return;
        string folder = Path.Combine(AppPaths.Data, "sounds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // A pipe with no writer blocks whoever reads it, as a slow disk or network share would.
            string pipe = Path.Combine(folder, "slow.wav");
            using (var make = System.Diagnostics.Process.Start("mkfifo", pipe)) make.WaitForExit();
            var started = Task.Factory.StartNew(() => SoundMonitor.ClassifyFile(pipe, Sharp), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
            bool returned = started.Wait(TimeSpan.FromSeconds(2));
            await File.WriteAllTextAsync(pipe, "not audio");
            Assert.True(returned);
            var issue = await Assert.ThrowsAsync<UserIssue>(async () => await await started);
            Assert.Equal("Could not read audio file: slow.wav", issue.Message);
        }
        finally { Directory.Delete(folder, true); }
    }

    static void Feed(SoundMonitor monitor, float[] samples)
    {
        for (int offset = 0; offset < samples.Length; offset += 320)
        {
            var chunk = samples[offset..Math.Min(samples.Length, offset + 320)];
            monitor.Append(16000, () => chunk);
        }
        // Half a second of room tone lets the last sound be judged, as a live microphone would.
        monitor.Append(16000, () => SoundFixture.Noise(0.5, 0.002, 12));
    }
}
