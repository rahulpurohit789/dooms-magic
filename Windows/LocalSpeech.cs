using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace DoomsMagic;

/// The live microphone, captured as 16 kHz mono for both listeners.
sealed class WindowsMicrophone : LocalSpeechMicrophone
{
    public const int Rate = 16000;

    /// Whether the privacy page of Settings and any App Privacy policy let desktop apps listen, as far as Windows
    /// says: a switch never set counts by what opening the microphone said.
    public static bool Authorized() =>
        MicrophoneAccess.Current() is not (MicrophoneAccess.State.Policy or MicrophoneAccess.State.DeviceOff or
            MicrophoneAccess.State.AppsOff or MicrophoneAccess.State.DesktopAppsOff);

    public static bool Available() => MicrophoneAccess.Live.HasCaptureDevice();

    /// Raised when Windows refuses to open the microphone, so the bar can show which switch to turn on.
    public static event Action? Refused;

    public bool IsAuthorized() => Authorized();
    public bool HasMicrophone() => Available();

    public IDisposable Start(Action<float[], double> onChunk)
    {
        var context = SynchronizationContext.Current;
        return new Capture(null, (chunk, _) =>
        {
            if (context == null) onChunk(chunk, Rate);
            else context.Post(_ => onChunk(chunk, Rate), null);
        }, null);
    }

    /// One open input. Audio arrives on a capture thread as samples and as the same 16-bit bytes.
    internal sealed class Capture : IDisposable, IMMNotificationClient
    {
        readonly WaveInEvent? device;
        readonly CancellationTokenSource playing = new();
        readonly Action? onChange;
        MMDeviceEnumerator? devices;
        bool disposed;

        public Capture(string? file, Action<float[], byte[]> onData, Action? onChange)
        {
            this.onChange = onChange;
            if (file != null)
            {
                var (samples, rate) = LocalSpeech.ReadAudio(file);
                if (rate != Rate) throw new UserIssue("Choose a mono 16 kHz 16-bit PCM WAV.");
                _ = Play(samples, onData, playing.Token);
                return;
            }
            device = new WaveInEvent { WaveFormat = new WaveFormat(Rate, 16, 1), BufferMilliseconds = 30, NumberOfBuffers = 4 };
            device.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded < 2) return;
                var bytes = e.Buffer[..(e.BytesRecorded & ~1)];
                onData(Samples(bytes), bytes);
            };
            device.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null && !disposed) onChange?.Invoke();
            };
            try { device.StartRecording(); }
            catch (Exception failure)
            {
                device.Dispose();
                // Never the raw code on screen: say what happened and what to do.
                var readings = MicrophoneAccess.Readings.From(MicrophoneAccess.Live, probe: false);
                var capture = MicrophoneAccess.Classify(failure, readings.HasDevice,
                    readings.Settled && MicrophoneAccess.Evaluate(readings) == MicrophoneAccess.State.On);
                MicrophoneAccess.Forget();
                if (capture == MicrophoneAccess.Capture.Denied) Refused?.Invoke();
                // Refused earlier in this run with the switch turned on since: Windows has not caught up, the input is not at fault.
                if (capture is MicrophoneAccess.Capture.Denied or MicrophoneAccess.Capture.Failed && MicrophoneAccess.AfterRefusal(readings))
                    throw new UserIssue(MicrophoneAccess.NotYet, failure);
                throw new UserIssue(MicrophoneAccess.Failure(capture, MicrophoneAccess.Build), failure);
            }
            if (onChange == null) return;
            try
            {
                devices = new MMDeviceEnumerator();
                devices.RegisterEndpointNotificationCallback(this);
            }
            catch (Exception)
            {
                devices?.Dispose();
                devices = null;
            }
        }

        static float[] Samples(byte[] bytes)
        {
            var chunk = new float[bytes.Length / 2];
            for (int i = 0; i < chunk.Length; i++) chunk[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
            return chunk;
        }

        // A file plays at the speed it was recorded, then the line stays open and quiet.
        static async Task Play(float[] samples, Action<float[], byte[]> onData, CancellationToken token)
        {
            const int frames = Rate * 30 / 1000;
            var clock = Stopwatch.StartNew();
            try
            {
                for (long position = 0; !token.IsCancellationRequested; position += frames)
                {
                    var bytes = new byte[frames * 2];
                    for (int i = 0; i < frames && position + i < samples.Length; i++)
                        BitConverter.TryWriteBytes(bytes.AsSpan(i * 2),
                            (short)Math.Round(Math.Clamp(samples[position + i], -1f, 1f) * short.MaxValue));
                    onData(Samples(bytes), bytes);
                    var wait = TimeSpan.FromSeconds((double)(position + frames) / Rate) - clock.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            playing.Cancel();
            try { devices?.UnregisterEndpointNotificationCallback(this); }
            catch (Exception) { }
            devices?.Dispose();
            devices = null;
            if (device == null) return;
            // Closing an input can wait on the driver. Keep that off the interface thread.
            Task.Run(() =>
            {
                try
                {
                    device.StopRecording();
                    device.Dispose();
                }
                catch (Exception) { }
            });
        }

        void Changed(DataFlow? flow = null)
        {
            if (!disposed && flow != DataFlow.Render) onChange?.Invoke();
        }

        void IMMNotificationClient.OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed();
        void IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId) { }
        void IMMNotificationClient.OnDeviceRemoved(string deviceId) => Changed();
        void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => Changed(flow);
        void IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}

sealed partial class LocalSpeech
{
    public LocalSpeech() : this(null, true,
        CommandLine.Value("--whisper-lang") is { } language ? new Locale(language) : null,
        microphone: new WindowsMicrophone()) { }

    /// The Whisper model to listen with: the one named by --whisper, or the bundled one when its
    /// decoder is installed too. Nothing means Whisper is not set up and the desktop recognizer listens.
    /// The bundled model is English, and it hears commands far better than the desktop recognizer, so an
    /// English Windows uses it. Another language keeps the desktop recognizer wherever Windows has one.
    public static string? Model()
    {
        if (CommandLine.Value("--whisper") is { } chosen) return chosen;
        string bundled = Path.Combine(AppContext.BaseDirectory, "runtime", "ggml-base.en.bin");
        bool installed = File.Exists(bundled) && LocalProcess.Whisper.Executable() != null;
        if (installed && System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en") return bundled;
        if (Speech.IsAvailable) return null;
        return installed ? bundled : null;
    }
}

#if DEBUG
static partial class VoiceChecks
{
    /// Writes a 16 kHz recording of tones and pauses. A tone stands in for a spoken phrase.
    internal static string Recording(params (double Seconds, float Amplitude)[] segments)
    {
        string path = Path.Combine(Path.GetTempPath(), $"doomsmagic-voice-{Guid.NewGuid()}.wav");
        var samples = new List<float>();
        foreach (var (seconds, amplitude) in segments)
        {
            int count = (int)(WindowsMicrophone.Rate * seconds);
            for (int index = 0; index < count; index++)
                samples.Add((float)Math.Sin(2 * Math.PI * 440 * index / WindowsMicrophone.Rate) * amplitude);
        }
        LocalSpeech.WriteAudio(path, samples.ToArray(), WindowsMicrophone.Rate);
        return path;
    }

    internal static async Task<bool> Within(Task task, double seconds) =>
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) == task;

    internal static async Task<bool> Until(Func<bool> condition, double seconds)
    {
        var deadline = VoiceClock.Now + TimeSpan.FromSeconds(seconds);
        while (!condition() && VoiceClock.Now < deadline) await Task.Delay(20);
        return condition();
    }

    [Check]
    static async Task LocalSpeechHearsARecordedFile()
    {
        string wav = Recording((0.15, 0), (0.35, 0.35f), (0.9, 0), (0.35, 0.35f), (0.9, 0), (0.35, 0.35f), (0.45, 0));
        try
        {
            int thread = Environment.CurrentManagedThreadId;
            bool sameThread = true;
            string[] script = { "回车就可以了", "回车就可以了。", "不是，把字改大一点" };
            int calls = 0;
            var languages = new List<string?>();
            LocalSpeech.Transcriber scripted = async (samples, rate, _, language, token) =>
            {
                await Task.Delay(20, token);
                languages.Add(language);
                return samples.Length > rate * 0.2 ? script[Math.Min(calls++, script.Length - 1)] : "";
            };
            var speech = new LocalSpeech(scripted, true, new Locale("zh-Hans"),
                new TranscriptDeduplicator(TimeSpan.FromSeconds(5)));
            var heard = new List<string>();
            var states = new List<VoiceChannelState>();
            speech.OnStateChange = states.Add;
            double peak = 0;
            bool ended = false;
            var clock = Stopwatch.StartNew();
            var run = speech.Start("fixture.bin", wav, new SoundMonitor(),
                text => { heard.Add(text); sameThread &= Environment.CurrentManagedThreadId == thread; },
                level => { peak = Math.Max(peak, level); sameThread &= Environment.CurrentManagedThreadId == thread; },
                message => throw new Exception(message), () => ended = true);
            Checks.Check(await Within(run, 20) && ended && speech.State is VoiceChannelState.Idle,
                "A recorded voice file plays to its end and the listener goes idle");
            await run;
            Checks.Check(heard.SequenceEqual(new[] { "回车就可以了", "不是，把字改大一点" }),
                "Phrases split at pauses decode in order and a repeated Mandarin phrase runs once");
            Checks.Check(languages.Count == 3 && languages.All(language => language == "zh") && peak > 0.5 && sameThread &&
                clock.Elapsed > TimeSpan.FromSeconds(2) && states.FirstOrDefault() is VoiceChannelState.Listening,
                "The file is heard at its recorded pace on the interface thread with the Mandarin decoder language");

            // A typed correction silences what is still in the air.
            heard.Clear();
            var quick = new LocalSpeech(scripted, false) { TypedSwitchGuard = TimeSpan.FromSeconds(30) };
            run = quick.Start("fixture.bin", wav, new SoundMonitor(), heard.Add, _ => { }, _ => { }, () => { });
            quick.NotifyTypedInput("Can you hear me?");
            Checks.Check(await Within(run, 20) && heard.Count == 0,
                "A typed correction keeps speech captured around it from running as a command");

            // Assistant playback is not a command, and the phrase after it is.
            heard.Clear();
            calls = 0;
            var gated = new LocalSpeech(scripted, false, playbackGate: new HostPlaybackGate(TimeSpan.FromMilliseconds(40)));
            gated.SetHostPlayback(HostPlaybackState.HostReadAloud("Reader", "回车就可以了"));
            run = gated.Start("fixture.bin", wav, new SoundMonitor(), heard.Add, _ => { }, _ => { }, () => { });
            Checks.Check(await Within(run, 20) && heard.SequenceEqual(new[] { "不是，把字改大一点" }),
                "Audible read-aloud is told apart from a new spoken command");

            var cut = new LocalSpeech(async (_, _, _, _, token) => { await Task.Delay(TimeSpan.FromSeconds(30), token); return "late"; }, false);
            run = cut.Start("fixture.bin", wav, new SoundMonitor(), heard.Add, _ => { }, _ => { }, () => { });
            await Task.Delay(100);
            cut.Stop();
            Checks.Check(await Within(run, 5) && heard.Count == 1 && cut.State is VoiceChannelState.Idle,
                "Stopping cancels a decode in flight and nothing arrives late");
        }
        finally { File.Delete(wav); }
    }

    [Check]
    static async Task LocalProcessRunsOnlyKnownExecutables()
    {
        // A system tool stands in for the decoder, so the check never depends on installed media tools.
        string folder = Path.Combine(Path.GetTempPath(), "doomsmagic-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(folder, "whisper-cli.exe"));
            var found = LocalProcess.Whisper.Run(new[] { "/d", "/c", "echo", "two words" }, new[] { folder });
            Checks.Check(await Within(found, 20) && Encoding.UTF8.GetString(await found).Contains("two words"),
                "A known executable runs with separate arguments and returns its output");
            string failure = "", missing = "";
            var failed = LocalProcess.Whisper.Run(new[] { "/d", "/c", "exit", "3" }, new[] { folder });
            if (!await Within(failed, 20)) throw new Exception("A failing executable did not return");
            try { await failed; }
            catch (UserIssue issue) { failure = issue.Message; }
            try { await LocalProcess.Whisper.Run(new[] { "-h" }, new[] { Path.Combine(folder, "empty") }); }
            catch (UserIssue issue) { missing = issue.Message; }
            Checks.Check(failure == "whisper-cli could not process the media." && missing == "Install whisper-cli to use this feature.",
                "A failed or missing executable reports a plain message");
        }
        finally
        {
            // Windows can hold a program file for a moment after it exits.
            for (int attempt = 0; attempt < 20 && Directory.Exists(folder); attempt++)
            {
                try { Directory.Delete(folder, true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
            }
        }
    }

    [Check]
    static async Task WhisperDecodesWhenInstalled()
    {
        if (LocalSpeech.Model() is not { } model || !File.Exists(model) || LocalProcess.Whisper.Executable() == null)
        {
            Checks.Skip("Whisper is not installed here, so no real decode ran");
            return;
        }
        var decode = LocalSpeech.Transcribe(new float[WindowsMicrophone.Rate], WindowsMicrophone.Rate, model);
        Checks.Check(await Within(decode, 120), "Whisper decodes a second of silence without stalling");
        await decode;
    }

    [Check]
    static async Task LiveMicrophoneOpensAndCloses()
    {
        if (!WindowsMicrophone.Available() || !WindowsMicrophone.Authorized())
        {
            var speech = new LocalSpeech(microphone: new WindowsMicrophone());
            string message = "";
            try { await speech.Start("fixture.bin", null, new SoundMonitor(), _ => { }, _ => { }, _ => { }, () => { }); }
            catch (UserIssue issue) { message = issue.Message; }
            Checks.Check(message is "No microphone available." or "Enable Microphone in Doom's Magic → Permissions." &&
                speech.State is VoiceChannelState.Failed, "Without a microphone the listener says so and stays stopped");
            Checks.Skip("No usable microphone here, so live capture did not run");
            return;
        }
        int chunks = 0;
        var live = new LocalSpeech((_, _, _, _, _) => Task.FromResult(""), microphone: new WindowsMicrophone());
        await live.Start("fixture.bin", null, new SoundMonitor(), _ => { }, _ => chunks++, _ => { }, () => { });
        bool captured = await Until(() => chunks > 3, 5);
        live.MuteMicrophone(true);
        bool muted = live.State is VoiceChannelState.MutedForTyping;
        live.Stop();
        Checks.Check(captured && muted && live.State is VoiceChannelState.Idle,
            "The live microphone delivers audio, mutes for typing and closes");
    }
}
#endif
