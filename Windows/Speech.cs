using System.Net.Http.Json;
using System.Threading.Channels;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using NAudio.Wave;

namespace DoomsMagic;

static class External
{
    public static string Find(string file)
    {
        var local=Path.Combine(AppContext.BaseDirectory,"runtime",file);
        if (File.Exists(local)) return local;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH")??"").Split(';'))
        {
            var full=Path.Combine(dir.Trim('"'),file);
            if (Path.IsPathFullyQualified(full) && File.Exists(full)) return full;
        }
        throw new Exception($"Install {file} in Doom's Magic’s runtime folder or PATH.");
    }

    public static async Task<string> Run(string exe,CancellationToken token,params string[] args)
    {
        var info=new ProcessStartInfo(Find(exe)){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8};
        foreach (string a in args) info.ArgumentList.Add(a);
        token.ThrowIfCancellationRequested();
        using var process=Process.Start(info)!;
        using var stop=token.Register(()=>{try {process.Kill(true);}catch(InvalidOperationException){}});
        var output=process.StandardOutput.ReadToEndAsync();
        var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode!=0) throw new Exception(exe+" · "+(await error).Split('\n',StringSplitOptions.RemoveEmptyEntries).LastOrDefault());
        return (await output).Trim();
    }
}

/// The desktop speech recognizer behind the streaming listener. The microphone stays open
/// across turns and feeds one recognizer, so only the recognition turn rotates.
sealed class WindowsSpeechBackend : SpeechBackend
{
    readonly SynchronizationContext? context = SynchronizationContext.Current;
    readonly string? file;
    volatile bool audioMuted;
    volatile bool live;
    volatile AudioPipe? pipe;
    WindowsMicrophone.Capture? engine;
    Guid capture = Guid.NewGuid();

    SpeechRecognitionEngine? recognizer;
    string culture = "";
    int opening;
    bool running;
    Action<SpeechRecognitionEvent>? handler;
    bool finalized, phraseInFlight, phraseReported, skipping;
    string? missed;

    static IReadOnlyList<RecognizerInfo>? installed;

    /// Pass a WAV file to hear it in place of the microphone.
    public WindowsSpeechBackend(string? file = null) => this.file = file;

    /// The speech recognizers installed with Windows, one per language.
    public static IReadOnlyList<RecognizerInfo> Recognizers()
    {
        if (installed != null) return installed;
        try { installed = SpeechRecognitionEngine.InstalledRecognizers().ToList(); }
        catch (Exception) { installed = Array.Empty<RecognizerInfo>(); }
        return installed;
    }

    static RecognizerInfo? Recognizer(Locale locale) => Recognizers().FirstOrDefault(info =>
        string.Equals(info.Culture.Name, locale.Identifier.Replace("_", "-"), StringComparison.OrdinalIgnoreCase));

    // Recognizer events arrive on a System.Speech worker thread. They must reach the interface thread, so with no
    // captured context (a backend made before the dispatcher set one) they go through the application's dispatcher.
    void Post(Action step)
    {
        if (context != null)
        {
            if (context == SynchronizationContext.Current) step();
            else context.Post(_ => step(), null);
            return;
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(step);
        else step();
    }

    public void CheckPermissions()
    {
        if (file == null)
        {
            if (!WindowsMicrophone.Authorized()) throw new UserIssue("Enable Microphone in Doom's Magic → Permissions.");
            if (!HasMicrophone()) throw new UserIssue("No microphone available.");
        }
        if (Recognizers().Count == 0)
            throw new UserIssue("Add a speech recognition language in Settings → Time & language → Speech, or install the Whisper model.");
    }

    public bool HasMicrophone() => file != null || WindowsMicrophone.Available();

    public IReadOnlySet<Locale> SupportedLocales() =>
        Recognizers().Select(info => new Locale(info.Culture.Name)).ToHashSet();

    public bool SupportsOnDeviceRecognition(Locale locale) => Recognizer(locale) != null;

    public void StartRecognition(Locale locale, Action<SpeechRecognitionEvent> onEvent)
    {
        var info = Recognizer(locale) ?? throw new UserIssue(
            $"On-device speech is unavailable for {locale.Identifier}. Check Speech Recognition access and your dictation language.");
        if (!running || !string.Equals(culture, info.Culture.Name, StringComparison.OrdinalIgnoreCase))
        {
            Open(info);
            missed = null;
        }
        // Words already shown to the previous turn belong to it. Drop the rest of that phrase.
        else skipping = phraseInFlight && (skipping || phraseReported);
        handler = onEvent;
        finalized = false;
        phraseReported = false;
        live = true;
        if (missed is { } text)
        {
            // A phrase that finished between two turns opens the new turn.
            missed = null;
            context?.Post(_ =>
            {
                if (handler != onEvent || finalized) return;
                finalized = true;
                onEvent(new SpeechRecognitionEvent.Result(text, true));
            }, null);
        }
    }

    public void CancelRecognition()
    {
        handler = null;
        live = false;
        missed = null;
        skipping = phraseInFlight;
        phraseReported = false;
    }

    public void SetAudioMuted(bool muted) => audioMuted = muted;

    public void EnsureEngineRunning(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange)
    {
        if (engine != null) return;
        InstallAndStartEngine(sounds, onLevel, onConfigurationChange);
    }

    public void RestartEngine(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange) =>
        InstallAndStartEngine(sounds, onLevel, onConfigurationChange);

    void InstallAndStartEngine(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange)
    {
        engine?.Dispose();
        engine = null;
        if (!HasMicrophone()) throw new UserIssue("No microphone available.");
        var token = Guid.NewGuid();
        capture = token;
        bool changing = false;
        try
        {
            engine = new WindowsMicrophone.Capture(file, (chunk, bytes) =>
            {
                if (audioMuted)
                {
                    pipe?.Append(new byte[bytes.Length]);
                    Post(() => { if (capture == token) onLevel(0); });
                    return;
                }
                // Between turns the recognizer hears silence, so a discarded phrase can end.
                pipe?.Append(live ? bytes : new byte[bytes.Length]);
                sounds.Append(WindowsMicrophone.Rate, () => chunk);
                double level = SoundFloor.Level(chunk);
                Post(() => { if (capture == token) onLevel(level); });
            }, () => Post(() =>
            {
                // One device change arrives as several notices. Answer the first.
                if (capture != token || changing) return;
                changing = true;
                onConfigurationChange();
            }));
        }
        catch (Exception error)
        {
            StopAll();
            throw error is UserIssue ? error : new UserIssue("No microphone available.", error);
        }
    }

    public void StopAll()
    {
        capture = Guid.NewGuid();
        audioMuted = false;
        engine?.Dispose();
        engine = null;
        CancelRecognition();
        Close();
    }

    // Loading a recognizer takes a moment, so it happens off the interface thread.
    // Audio captured meanwhile waits in the pipe and is heard as soon as it is ready.
    void Open(RecognizerInfo info)
    {
        Close();
        int ticket = opening;
        var stream = new AudioPipe();
        pipe = stream;
        culture = info.Culture.Name;
        running = true;
        phraseInFlight = phraseReported = skipping = false;
        Task.Run(() =>
        {
            SpeechRecognitionEngine? created = null;
            try
            {
                created = new SpeechRecognitionEngine(info);
                created.LoadGrammar(new DictationGrammar());
                created.SetInputToAudioStream(stream,
                    new SpeechAudioFormatInfo(WindowsMicrophone.Rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                created.SpeechHypothesized += (_, e) => { string text = e.Result?.Text ?? ""; Post(() => Hypothesized(ticket, text)); };
                created.SpeechRecognized += (_, e) => { string text = e.Result?.Text ?? ""; Post(() => Recognized(ticket, text)); };
                created.SpeechRecognitionRejected += (_, _) => Post(() => Rejected(ticket));
                created.RecognizeCompleted += (_, e) => { string? reason = e.Error?.Message; Post(() => Completed(ticket, reason)); };
                created.RecognizeAsync(RecognizeMode.Multiple);
            }
            catch (Exception error)
            {
                Release(created, stream);
                Post(() => Completed(ticket, error.Message));
                return;
            }
            Post(() =>
            {
                if (ticket == opening) recognizer = created;
                else Task.Run(() => Release(created, stream));
            });
        });
    }

    void Close()
    {
        opening++;
        var old = recognizer;
        var stream = pipe;
        recognizer = null;
        pipe = null;
        running = false;
        phraseInFlight = phraseReported = skipping = false;
        stream?.End();
        if (old != null) Task.Run(() => Release(old, stream));
    }

    static void Release(SpeechRecognitionEngine? old, AudioPipe? stream)
    {
        stream?.End();
        try
        {
            old?.RecognizeAsyncCancel();
            old?.Dispose();
        }
        catch (Exception) { }
    }

    void Hypothesized(int ticket, string text)
    {
        if (ticket != opening) return;
        phraseInFlight = true;
        if (skipping || handler == null || finalized) return;
        phraseReported = true;
        handler(new SpeechRecognitionEvent.Result(text, false));
    }

    void Recognized(int ticket, string text)
    {
        if (ticket != opening) return;
        bool skip = skipping;
        phraseInFlight = phraseReported = skipping = false;
        if (skip || handler == null) return;
        if (finalized)
        {
            missed = text;
            return;
        }
        finalized = true;
        handler(new SpeechRecognitionEvent.Result(text, true));
    }

    void Rejected(int ticket)
    {
        if (ticket != opening) return;
        phraseInFlight = phraseReported = skipping = false;
    }

    void Completed(int ticket, string? reason)
    {
        if (ticket != opening) return;
        var report = finalized ? null : handler;
        Close();
        report?.Invoke(new SpeechRecognitionEvent.Error(SpeechRecognitionError.Interrupted(reason)));
    }

    /// Hands captured audio to the recognizer, which reads it from its own thread.
    sealed class AudioPipe : Stream
    {
        const int Limit = WindowsMicrophone.Rate * 2 * 30;
        readonly object gate = new();
        readonly Queue<byte[]> chunks = new();
        int head, queued;
        long position;
        bool ended;

        public void Append(byte[] bytes)
        {
            lock (gate)
            {
                if (ended || bytes.Length == 0) return;
                chunks.Enqueue(bytes);
                queued += bytes.Length;
                while (queued > Limit && chunks.Count > 1)
                {
                    queued -= chunks.Dequeue().Length - head;
                    head = 0;
                }
                Monitor.PulseAll(gate);
            }
        }

        public void End()
        {
            lock (gate)
            {
                ended = true;
                Monitor.PulseAll(gate);
            }
        }

        // The recognizer treats a short read as the end of speech, so wait for all of it.
        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (gate)
            {
                while (!ended && queued < count) Monitor.Wait(gate);
                int copied = 0;
                while (copied < count && chunks.Count > 0)
                {
                    var first = chunks.Peek();
                    int take = Math.Min(count - copied, first.Length - head);
                    Buffer.BlockCopy(first, head, buffer, offset + copied, take);
                    copied += take;
                    head += take;
                    if (head == first.Length)
                    {
                        chunks.Dequeue();
                        head = 0;
                    }
                }
                queued -= copied;
                position += copied;
                return copied;
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => long.MaxValue;
        public override long Position { get => position; set { } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => position;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

sealed partial class Speech
{
    public Speech(SoundMonitor sounds) : this(sounds, new WindowsSpeechBackend()) { }

    /// Whether Windows has a speech recognizer for the streaming listener.
    public static bool IsAvailable => WindowsSpeechBackend.Recognizers().Count > 0;

    const int Chunk=640;
    static readonly WaveFormat Format=new(16000,16,1);
    /// Hears Whisper phrases until they describe a task, then submits them. Unfinished words go to draft after the hold.
    public static async Task Listen(string? file,Func<bool> muted,Action<double> level,Action<string> submit,CancellationToken token,bool realtime=true,Action<string>? draft=null)
    {
        string model=Program.Option("--whisper")??Path.Combine(AppContext.BaseDirectory,"runtime","ggml-base.en.bin");
        if (!File.Exists(model)) throw new Exception("Install the Whisper model or supply --whisper.");
        External.Find("whisper-cli.exe");
        using var scope=CancellationTokenSource.CreateLinkedTokenSource(token);
        var audio=Channel.CreateUnbounded<byte[]>();
        var phrases=Channel.CreateUnbounded<byte[]>();
        var mic=file==null?new WaveInEvent {WaveFormat=Format,BufferMilliseconds=20,NumberOfBuffers=4}:null;
        if (mic!=null)
        {
            mic.DataAvailable+=(_,e)=>audio.Writer.TryWrite(e.Buffer[..e.BytesRecorded]);
            mic.RecordingStopped+=(_,e)=>audio.Writer.TryComplete(e.Exception);
            mic.StartRecording();
        }
        else _=Feed(file!,audio.Writer,scope.Token,realtime);
        var endpoint=new VoiceEndpoint {Recognizes=TaskCompleteness.IsStopPhrase};
        void Decide(VoiceEndpoint.Decision decision)
        {
            if (decision is VoiceEndpoint.Decision.Submit run) submit(run.Text);
            else if (decision is VoiceEndpoint.Decision.Hold held) draft?.Invoke(held.Draft);
        }
        async Task Judge()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(50,scope.Token);
                    if (endpoint.Deadline is {} due && VoiceClock.Now>=due) Decide(endpoint.Evaluate(VoiceClock.Now));
                }
            }
            catch (OperationCanceledException) { }
        }
        var judge=Judge();
        var detector=Detect(audio.Reader,phrases.Writer,value => { endpoint.HeardLevel(value,VoiceClock.Now); level(value); },muted,scope.Token);
        try
        {
            await foreach (var data in phrases.Reader.ReadAllAsync(token))
            {
                string path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".wav");
                try
                {
                    using (var wav=new WaveFileWriter(path,Format)) wav.Write(data,0,data.Length);
                    // The same quick settings the voice loop uses: a context sized to the phrase, greedy decoding, every core.
                    string words=await External.Run("whisper-cli.exe",token,"-m",model,"-f",path,"-nt","-np","-l","en",
                        "-t",LocalSpeech.Threads.ToString(),"-bs","1","-bo","1",
                        "-ac",LocalSpeech.AudioContext(data.Length/2,Format.SampleRate).ToString());
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(words) || words.StartsWith('[')) continue;
                    // A phrase is part of a request until the words describe a task. Stopping listening acts at once.
                    if (TaskCompleteness.IsStopListening(words)) { endpoint.Cancel(); submit(words.Trim()); }
                    else endpoint.Heard(words,true,VoiceClock.Now);
                }
                finally { File.Delete(path); }
            }
            await detector;
            Decide(endpoint.Conclude());
        }
        finally
        {
            scope.Cancel();
            // Closing an input can wait on the driver, so it happens off the interface thread.
            if (mic!=null) _=Task.Run(() => { try { mic.StopRecording(); mic.Dispose(); } catch (Exception) { } });
            await judge;
        }
    }

    static async Task Feed(string file,ChannelWriter<byte[]> output,CancellationToken token,bool realtime)
    {
        try
        {
            using var wav=new WaveFileReader(file);
            if (!wav.WaveFormat.Equals(Format)) throw new Exception("Choose a mono 16 kHz 16-bit PCM WAV.");
            var clock=Stopwatch.StartNew();
            int elapsed=0;
            var bytes=new byte[Chunk];
            int count;
            while ((count=wav.Read(bytes,0,Chunk))>0)
            {
                token.ThrowIfCancellationRequested();
                output.TryWrite(bytes[..count]);
                elapsed+=20;
                if (realtime && elapsed>clock.ElapsedMilliseconds)
                    await Task.Delay(Math.Max(1,elapsed-(int)clock.ElapsedMilliseconds),token);
            }
            output.TryComplete();
        }
        catch (Exception e) { output.TryComplete(e); }
    }

    static readonly int Pause=(int)(new VoiceEndpoint.Timing().Pause.TotalMilliseconds/20);
    static async Task Detect(ChannelReader<byte[]> input,ChannelWriter<byte[]> output,Action<double> level,Func<bool> muted,CancellationToken token)
    {
        try
        {
            using var phrase=new MemoryStream();
            var lead=new Queue<byte[]>();
            int quiet=0,active=0;
            void Flush()
            {
                if (active>=6) output.TryWrite(phrase.ToArray());
                phrase.SetLength(0);
                quiet=active=0;
                lead.Clear();
            }
            await foreach (var bytes in input.ReadAllAsync(token))
            {
                double energy=0;
                for (int i=0;i+1<bytes.Length;i+=2) energy+=Math.Pow(BitConverter.ToInt16(bytes,i)/32768.0,2);
                double rms=Math.Sqrt(energy*2/bytes.Length);
                if (muted()) { active=0; Flush(); level(0); continue; }
                level(Math.Min(1,rms*10));
                if (rms>.012)
                {
                    while (lead.TryDequeue(out var prefix)) phrase.Write(prefix);
                    active++;
                    quiet=0;
                }
                else if (active==0)
                {
                    lead.Enqueue(bytes);
                    if (lead.Count>9) lead.Dequeue();
                    continue;
                }
                else quiet++;
                phrase.Write(bytes);
                // The same pause ends a sentence in every speech engine.
                if (quiet>=Pause || phrase.Length>32000*20) Flush();
            }
            Flush();
            output.TryComplete();
        }
        catch (Exception e) { output.TryComplete(e); }
    }
}

#if DEBUG
static partial class VoiceChecks
{
    // Stands in for a recognizer so the listener's own timing can be checked on a real interface thread.
    sealed class Scripted : SpeechBackend
    {
        public int Starts, Cancels;
        public bool Muted;
        Action<SpeechRecognitionEvent>? handler;
        public void CheckPermissions() { }
        public bool HasMicrophone() => true;
        public IReadOnlySet<Locale> SupportedLocales() => new HashSet<Locale> { new("en-US"), new("zh-CN") };
        public bool SupportsOnDeviceRecognition(Locale locale) => true;
        public void StartRecognition(Locale locale, Action<SpeechRecognitionEvent> onEvent) { Starts++; handler = onEvent; }
        public void CancelRecognition() { Cancels++; handler = null; }
        public void SetAudioMuted(bool muted) => Muted = muted;
        public void EnsureEngineRunning(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange) { }
        public void RestartEngine(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange) { }
        public void StopAll() => handler = null;
        public void Say(string text, bool final) => handler?.Invoke(new SpeechRecognitionEvent.Result(text, final));
        public void Fail(Exception error) => handler?.Invoke(new SpeechRecognitionEvent.Error(error));
    }

    [Check]
    static async Task StreamingListenerKeepsItsTurnsOnTheInterfaceThread()
    {
        int thread = Environment.CurrentManagedThreadId;
        bool sameThread = true;
        var backend = new Scripted();
        var speech = new Speech(new SoundMonitor(), backend, new Locale("en-US"),
            new SpeechErrorPolicy(2, new[] { TimeSpan.FromMilliseconds(30) }),
            playbackGate: new HostPlaybackGate(TimeSpan.FromMilliseconds(60)))
        { TypedSwitchGuard = TimeSpan.FromMilliseconds(120) };
        speech.OnStateChange = _ => sameThread &= Environment.CurrentManagedThreadId == thread;
        var heard = new List<(string Text, bool Final)>();
        var errors = new List<string>();
        await speech.Start((text, final) => heard.Add((text, final)), _ => { }, errors.Add);

        backend.Say("While you're doing that, can you", false);
        speech.NotifyTypedInput("Can you hear me?");
        backend.Say("While you're doing that, can you hear me?", true);
        Checks.Check(heard.Count == 1 && !heard[0].Final && backend.Starts == 2,
            "A typed correction retires the spoken hypothesis and its late final never runs");
        await Task.Delay(160);
        backend.Say("write that in red", true);
        await speech.Start((text, final) => heard.Add((text, final)), _ => { }, errors.Add);
        backend.Say("Write that in red.", true);
        Checks.Check(heard.Count == 2 && heard[1] == ("write that in red", true),
            "After the guard a spoken command runs once, even when recognition revises the same phrase");

        speech.SetHostPlayback(HostPlaybackState.Assistant("Yes, I can hear you"));
        bool paused = backend.Muted && speech.State is VoiceChannelState.PausedForPlayback;
        speech.SetHostPlayback(HostPlaybackState.Inactive);
        bool resumed = await Until(() => speech.State is VoiceChannelState.Listening && !backend.Muted, 3);
        Checks.Check(paused && resumed, "Recognition pauses for the assistant's voice and resumes after it");

        int starts = backend.Starts;
        backend.Fail(SpeechRecognitionError.Interrupted());
        bool recovering = speech.State is VoiceChannelState.Recovering;
        bool recovered = await Until(() => backend.Starts == starts + 1 && speech.State is VoiceChannelState.Listening, 3);
        backend.Fail(SpeechRecognitionError.NoSpeech());
        Checks.Check(recovering && recovered && errors.Count == 0 && heard.Last() == ("", true) && sameThread,
            "A recognizer error retries quietly and a long quiet period ends the turn without an error");
        speech.SetLocale(new Locale("zh-CN"));
        backend.Say("回车就可以了。", true);
        speech.Stop();
        Checks.Check(heard.Last() == ("回车就可以了。", true) && speech.ActiveLocale.Identifier == "zh-CN" &&
            speech.State is VoiceChannelState.Idle, "The listening language changes without closing the microphone");
    }

    // Speaks each line into a 16 kHz recording with a pause between them.
    static string Spoken(params string[] lines)
    {
        string path = Path.Combine(Path.GetTempPath(), $"doomsmagic-voice-{Guid.NewGuid()}.wav");
        using var voice = new System.Speech.Synthesis.SpeechSynthesizer();
        voice.SetOutputToWaveFile(path, new SpeechAudioFormatInfo(WindowsMicrophone.Rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        var prompt = new System.Speech.Synthesis.PromptBuilder();
        foreach (string line in lines)
        {
            prompt.AppendBreak(TimeSpan.FromSeconds(1.5));
            prompt.AppendText(line);
        }
        prompt.AppendBreak(TimeSpan.FromSeconds(1.5));
        voice.Speak(prompt);
        voice.SetOutputToNull();
        return path;
    }

    [Check]
    static async Task DesktopRecognizerHearsARecordedFile()
    {
        string wav = Recording((0.2, 0), (0.6, 0.35f), (0.6, 0), (0.6, 0.35f), (30, 0));
        try
        {
            double peak = 0, last = 1;
            var capture = new WindowsSpeechBackend(wav);
            capture.EnsureEngineRunning(new SoundMonitor(), level => { peak = Math.Max(peak, level); last = level; }, () => { });
            bool loud = await Until(() => peak > 0.5, 5);
            capture.SetAudioMuted(true);
            await Task.Delay(150);
            last = 1;
            bool silent = await Until(() => last == 0, 3);
            capture.StopAll();
            Checks.Check(loud && silent, "The streaming engine meters its input and goes quiet while muted");

            var errors = new List<string>();
            var speech = new Speech(new SoundMonitor(), new WindowsSpeechBackend(wav));
            if (!Speech.IsAvailable)
            {
                string message = "";
                try { await speech.Start((_, _) => { }, _ => { }, errors.Add); }
                catch (UserIssue issue) { message = issue.Message; }
                Checks.Check(message.Contains("speech recognition language") && speech.State is VoiceChannelState.Idle,
                    "Without a Windows recognizer the streaming listener declines with a way forward");
                Checks.Skip("No Windows speech recognizer is installed here, so live recognition did not run");
                return;
            }
            // Windows reads two requests aloud into a recording, and its recognizer hears them back.
            string spoken;
            try { spoken = Spoken("Can you hear me?", "Write that in red."); }
            catch (Exception)
            {
                Checks.Skip("Windows has no voice to speak a recording here, so live recognition did not run");
                return;
            }
            try
            {
                var heard = new List<(string Text, bool Final)>();
                speech = new Speech(new SoundMonitor(), new WindowsSpeechBackend(spoken));
                void Turn() => _ = speech.Start((text, final) =>
                {
                    heard.Add((text, final));
                    // The session opens the next turn as soon as one ends.
                    if (final) Turn();
                }, _ => { }, errors.Add);
                Turn();
                bool listening = speech.State is VoiceChannelState.Listening;
                bool first = await Until(() => heard.Any(item => item.Final && item.Text.Length > 0), 30);
                await Until(() => heard.Count(item => item.Final && item.Text.Length > 0) > 1, 12);
                string finals = string.Join(" | ", heard.Where(item => item.Final).Select(item => item.Text));
                int partials = heard.TakeWhile(item => !item.Final).Count();
                Checks.Check(listening && first && partials > 0 && errors.Count == 0,
                    $"The Windows recognizer streams partial results and then finals for a spoken recording ({partials} partials, then: {finals})");

                speech.NotifyTypedInput("Can you hear me?");
                speech.SetHostPlayback(HostPlaybackState.Assistant("Yes, I can hear you"));
                bool paused = speech.State is VoiceChannelState.PausedForPlayback;
                speech.SetHostPlayback(HostPlaybackState.Inactive);
                bool resumed = await Until(() => speech.State is VoiceChannelState.Listening, 3);
                speech.SetLocale(speech.ActiveLocale);
                await Task.Delay(500);
                speech.Stop();
                Checks.Check(paused && resumed && errors.Count == 0 && speech.State is VoiceChannelState.Idle,
                    "The Windows recognizer stays usable through a typed correction, playback and a language change");
            }
            finally { File.Delete(spoken); }
        }
        finally { File.Delete(wav); }
    }
}
#endif
