using Microsoft.Win32;
using NAudio.Wave;

namespace DoomsMagic;

// The Windows half of the sound monitor: where the audio comes from.
// What is heard in it is decided in Core/SoundMonitor.cs and Core/SoundClassifier.cs.
sealed partial class SoundMonitor
{
    static readonly WaveFormat CaptureFormat = new(16000, 16, 1);
    WaveInEvent? capture;
    Action? detachCapture;
    int capturedBuffers;

    /// How many microphone buffers have arrived since this monitor was made.
    internal int CapturedBuffers => Volatile.Read(ref capturedBuffers);

    /// Windows asks no question for desktop apps: access is on, switched off in
    /// Settings → Privacy & security → Microphone, or switched off by policy.
    /// The answer is the one the Permissions panel gives.
    static partial void ProbeMicrophone(ref AudioAccessStatus status)
    {
        status = AudioAccessStatus.From(
            LivePermissionClient.MicrophoneConsent(LivePermissionClient.HasInputDevice()), PolicyDenies());
    }

    static bool PolicyDenies()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy");
            return key?.GetValue("LetAppsAccessMicrophone") is int policy && policy == 2;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    /// Reads the first channel of any file NAudio can open: AIFF, MP3 and the other formats Windows decodes.
    static partial void ReadMedia(string path, ref float[]? samples, ref double rate)
    {
        using var reader = new AudioFileReader(path);
        int channels = reader.WaveFormat.Channels;
        var first = new List<float>();
        var buffer = new float[reader.WaveFormat.SampleRate * channels];
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (int i = 0; i + channels <= count; i += channels) first.Add(buffer[i]);
        samples = first.ToArray();
        rate = reader.WaveFormat.SampleRate;
    }

    /// Feeds the running monitor from a microphone until Stop. Call it after Start.
    /// A missing or failing device stops monitoring and reports through the failure handler.
    public void StartCapture(int device = 0)
    {
        lock (sync)
        {
            if (!IsMonitoring) return;
            ReleaseCapture();
            var token = generation;
            void Failed() => Deliver(() =>
            {
                if (generation == token) SimulateFailure();
            });
            try
            {
                var input = new WaveInEvent { DeviceNumber = device, WaveFormat = CaptureFormat, BufferMilliseconds = 20, NumberOfBuffers = 4 };
                EventHandler<WaveInEventArgs> available = (_, heard) =>
                {
                    Interlocked.Increment(ref capturedBuffers);
                    Append(CaptureFormat.SampleRate, heard.Buffer, heard.BytesRecorded);
                };
                EventHandler<StoppedEventArgs> stopped = (_, end) => { if (end.Exception != null) Failed(); };
                input.DataAvailable += available;
                input.RecordingStopped += stopped;
                detachCapture = () =>
                {
                    input.DataAvailable -= available;
                    input.RecordingStopped -= stopped;
                };
                capture = input;
                input.StartRecording();
            }
            catch (Exception e) when (e is NAudio.MmException or InvalidOperationException or ArgumentException)
            {
                ReleaseCapture();
                Failed();
            }
        }
    }

    partial void ReleaseCapture()
    {
        var input = capture;
        capture = null;
        if (input == null) return;
        // Closing an input can wait on the driver, so it never holds the interface thread or the monitor lock.
        // Its handlers come off first, so nothing it still delivers reaches the monitor.
        detachCapture?.Invoke();
        detachCapture = null;
        Task.Run(() =>
        {
            try { input.StopRecording(); }
            catch (Exception e) when (e is NAudio.MmException or InvalidOperationException) { }
            try { input.Dispose(); }
            catch (Exception e) when (e is NAudio.MmException or InvalidOperationException) { }
        });
    }

    /// Feeds the running monitor from a recording in microphone-sized buffers,
    /// at the speed it was recorded or as fast as it can be read.
    public async Task Play(string path, bool realtime = true, CancellationToken token = default)
    {
        using var reader = new AudioFileReader(path);
        int channels = reader.WaveFormat.Channels;
        double rate = reader.WaveFormat.SampleRate;
        var buffer = new float[(int)(rate * 0.02) * channels];
        var clock = Stopwatch.StartNew();
        double played = 0;
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            var chunk = new float[count / channels];
            for (int i = 0; i < chunk.Length; i++) chunk[i] = buffer[i * channels];
            Append(rate, () => chunk);
            played += chunk.Length / rate * 1000;
            if (realtime && played > clock.ElapsedMilliseconds)
                await Task.Delay(Math.Max(1, (int)(played - clock.ElapsedMilliseconds)), token);
        }
    }
}

#if DEBUG
static class SoundMonitorChecks
{
    static readonly AudioCueKind[] Watched = { new AudioCueKind.Snap(), new AudioCueKind.Clap() };

    static async Task<bool> Within(Task task, double seconds) =>
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) == task;

    static string Fixture(string name)
    {
        string folder = Path.Combine(AppPaths.Data, "sound-checks");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, name);
    }

    /// A recording with speech, a snap, a clap, and a second snap that arrives while Doom's Magic is muted.
    static float[] Recording()
    {
        var recording = SoundFixture.Noise(9, 0.002, 11);
        SoundFixture.Place(recording, 0.2, SoundFixture.Speech(2.2, 120, 0.3, 3));
        SoundFixture.Place(recording, 4.0, SoundFixture.Snap());
        SoundFixture.Place(recording, 6.0, SoundFixture.Clap());
        return recording;
    }

    [Check]
    static async Task CuesInARecordingReachTheHandlerOnce()
    {
        string path = Fixture("cues.wav");
        File.WriteAllBytes(path, SoundFixture.Wave(Recording()));
        var monitor = new SoundMonitor();
        try
        {
            var heard = new List<AudioTriggerEvent>();
            var threads = new HashSet<int>();
            int failures = 0, home = Environment.CurrentManagedThreadId;
            monitor.Start(Watched, sound => { heard.Add(sound); threads.Add(Environment.CurrentManagedThreadId); }, () => failures++);

            // The recording goes through the same buffers a microphone delivers.
            Checks.Check(await Within(monitor.Play(path, realtime: false), 20) && await Within(monitor.Drain(), 20),
                "A recording plays through the capture path without hanging");
            Checks.Check(heard.Count == 2 && heard[0].Cue is AudioCueKind.Snap && heard[1].Cue is AudioCueKind.Clap && failures == 0,
                "A snap and a clap in a recording are each heard once, and speech is not");
            Checks.Check(heard.All(sound => sound.Certainty == SignalCertainty.High) && threads.SetEquals(new[] { home }),
                "Clear cues are reported with high certainty on the interface thread");
            Checks.Check(heard[0].Timestamp is > 4.0 and < 4.6 && heard[1].Timestamp is > 6.0 and < 6.6,
                "Each cue is reported within six tenths of a second of the sound");

            // While Doom's Magic speaks or plays media, the same recording stays silent.
            monitor.SetSuppressed(true, "Doom's Magic speaking");
            Checks.Check(await Within(monitor.Play(path, realtime: false), 20) && await Within(monitor.Drain(), 20) && heard.Count == 2,
                "Suppressed monitoring ignores the same sounds");
            monitor.SetSuppressed(false);

            // A real-time second of the recording keeps microphone pacing honest.
            var clock = Stopwatch.StartNew();
            using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await monitor.Play(path, realtime: true, brief.Token); }
            catch (OperationCanceledException) { }
            Checks.Check(clock.Elapsed.TotalSeconds is > 0.8 and < 5, "Real-time playback keeps the pace of the recording and can be cancelled");
        }
        finally
        {
            monitor.Stop();
            File.Delete(path);
        }
    }

    [Check]
    static async Task ASoundOnlyPreparesAConsequentialAction()
    {
        string path = Fixture("send.wav");
        File.WriteAllBytes(path, SoundFixture.Wave(SoundFixture.Place(SoundFixture.Noise(3, 0.002, 11), 1.0, SoundFixture.Snap())));
        var monitor = new SoundMonitor();
        try
        {
            var engine = new EventTriggerEngine();
            var notepad = new TriggerTargetContext(AppName: "Notepad");
            engine.Register(new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Snap()), "Hit send") { ExpectedTarget = notepad });
            var decisions = new List<TriggerDispatchDecision>();
            monitor.Start(Watched, sound =>
            {
                // Delivered twice on purpose: one authorized event may fire only once.
                decisions.Add(engine.Evaluate(new TriggerSignal.Audio(sound), notepad));
                decisions.Add(engine.Evaluate(new TriggerSignal.Audio(sound), notepad));
            }, () => { });
            Checks.Check(await Within(monitor.Play(path, realtime: false), 20) && await Within(monitor.Drain(), 20) && decisions.Count == 2,
                "One snap in a recording produces one event");
            Checks.Check(decisions[0] is TriggerDispatchDecision.Fire { RequiresReview: true, Trace.DispatchedTimestamp: null } &&
                decisions[1] is TriggerDispatchDecision.Rejected { Reason: TriggerRejectionReason.DuplicateEvent },
                "A snap mapped to Send stops for review and its duplicate is rejected");
            var signal = ((TriggerDispatchDecision.Fire)decisions[0]).Signal;
            Checks.Check(engine.ApprovePending(signal.Id, signal.Timestamp + 1, new TriggerTargetContext(AppName: "Paint"))
                is TriggerDispatchDecision.Rejected { Reason: TriggerRejectionReason.TargetChanged } && engine.PendingReviewIDs.Count == 0,
                "Approval is refused once another app is in front");
        }
        finally
        {
            monitor.Stop();
            File.Delete(path);
        }
    }

    [Check]
    static async Task OtherAudioFormatsAreReadThroughWindows()
    {
        string path = Fixture("clap.aiff");
        try
        {
            var recording = SoundFixture.Place(SoundFixture.Noise(2, 0.002, 11), 0.8, SoundFixture.Clap());
            using (var writer = new AiffFileWriter(path, new WaveFormat(16000, 16, 1)))
                foreach (float sample in recording) writer.WriteSample(sample);
            var classify = SoundMonitor.ClassifyFile(new Uri(path), Watched);
            Checks.Check(await Within(classify, 20), "An AIFF recording is classified without hanging");
            var heard = await classify;
            Checks.Check(heard.Count == 1 && heard[0].Cue is AudioCueKind.Clap &&
                heard[0].SourcePath == new AudioSourcePath.RecordedFile("clap.aiff"),
                "A clap in an AIFF recording is heard once and names its file");
        }
        finally { File.Delete(path); }
    }

    [Check]
    static async Task TheMicrophoneStartsOrFailsCleanly()
    {
        var status = SoundMonitor.CheckMicrophoneAccess();
        int devices = WaveInEvent.DeviceCount;
        Checks.Check(status != AudioAccessStatus.NotDetermined && (status == AudioAccessStatus.Authorized) == (status.IssueMessage == null) &&
            (devices > 0 || status != AudioAccessStatus.Authorized),
            $"Microphone access is read from Windows ({status.IssueMessage ?? "available"})");
        Checks.Check(status == AudioAccessStatus.From(LivePermissionClient.MicrophoneConsent(LivePermissionClient.HasInputDevice())) ||
            status == AudioAccessStatus.Restricted,
            "The sound monitor and the Permissions panel give the same microphone answer");

        var monitor = new SoundMonitor();
        try
        {
            int failures = 0;
            monitor.Start(Watched, _ => { }, () => failures++);
            monitor.StartCapture();
            for (int i = 0; i < 20 && failures == 0; i++) await Task.Delay(50);
            if (devices == 0)
            {
                Checks.Check(failures == 1 && !monitor.IsMonitoring, "Without a microphone, capture reports one failure and stops");
                Checks.Skip("live microphone capture: no input device on this system");
            }
            else if (failures > 0)
            {
                Checks.Check(failures == 1 && !monitor.IsMonitoring, "A microphone that cannot be opened reports one failure and stops");
                Checks.Skip("live microphone capture: the input device could not be opened");
            }
            else
            {
                // Twenty-millisecond buffers arrive about fifty times a second; ten is a lenient floor.
                bool fed = await Checks.Until(() => monitor.CapturedBuffers >= 10, 1000);
                Checks.Check(fed && monitor.IsMonitoring && failures == 0,
                    $"The microphone feeds the monitor for a second without a failure ({monitor.CapturedBuffers} buffers)");
                var clock = Stopwatch.StartNew();
                monitor.Stop();
                int after = monitor.CapturedBuffers;
                Checks.Check(clock.ElapsedMilliseconds < 200 && !await Checks.Until(() => monitor.CapturedBuffers > after + 2, 300),
                    "Stopping returns at once and the closed microphone feeds nothing more");
            }
            monitor.Stop();
            monitor.Start(Watched, _ => { }, () => failures++);
            Checks.Check(monitor.IsMonitoring, "Monitoring can be started again after the microphone path stopped");
        }
        finally { monitor.Stop(); }
    }
}
#endif
