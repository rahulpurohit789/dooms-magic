using System.Globalization;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace DoomsMagic;

// Adjacent analysis windows overlap. Require two strong matches and a
// quiet interval before treating further matches as a new gesture.
sealed class SoundGate
{
    SoundCue? last;
    double previousTime = double.NegativeInfinity;
    bool fired;

    public bool Accept(SoundCue cue, double confidence, double time)
    {
        // Short bursts of clapping can resemble a finger snap at their edges.
        double threshold = cue == SoundCue.Snap ? 0.99 : 0.90;
        if (!(confidence >= threshold) || !(time > previousTime)) return false;
        double gap = time - previousTime;
        bool repeated = cue == last;
        last = cue;
        previousTime = time;
        if (gap >= 0.8) fired = false;
        if (fired || !repeated || gap > 0.16) return false;
        fired = true;
        return true;
    }
}

enum SignalCertainty
{
    Uncertain,
    Moderate,
    High
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(LocalMicrophone), "localMicrophone")]
[JsonDerivedType(typeof(RecordedFile), "recordedFile")]
[JsonDerivedType(typeof(MixedOrUnknown), "mixedOrUnknown")]
abstract record AudioSourcePath
{
    public sealed record LocalMicrophone : AudioSourcePath;
    public sealed record RecordedFile(string Name) : AudioSourcePath;
    public sealed record MixedOrUnknown(string Detail) : AudioSourcePath;

    public string Description => this switch
    {
        RecordedFile file => $"Controlled audio fixture ({file.Name})",
        MixedOrUnknown mixed => mixed.Detail.Length == 0 ? "Mixed or unverified audio path" : mixed.Detail,
        _ => "Local microphone input (cannot separate room pickup from speaker return)"
    };
}

sealed class AudioAccessStatus
{
    public static readonly AudioAccessStatus Authorized = new(null);
    public static readonly AudioAccessStatus Denied =
        new("Microphone access is denied. Enable Microphone in Doom's Magic → Permissions.");
    public static readonly AudioAccessStatus Restricted = new("Microphone access is restricted by system policy.");
    public static readonly AudioAccessStatus NotDetermined = new("Microphone permission has not been granted yet.");
    public static readonly AudioAccessStatus NoDevice = new("No microphone input device is available.");

    public string? IssueMessage { get; }

    /// The Permissions panel's microphone answer, with a policy that turns access off for every app on top.
    public static AudioAccessStatus From(PermissionGrant consent, bool policyDenies = false) =>
        policyDenies || consent == PermissionGrant.Restricted ? Restricted :
        consent == PermissionGrant.Denied ? Denied :
        consent == PermissionGrant.Granted ? Authorized :
        consent == PermissionGrant.NeedsSettings ? NoDevice : NotDetermined;

    AudioAccessStatus(string? issueMessage) { IssueMessage = issueMessage; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Snap), "snap")]
[JsonDerivedType(typeof(Clap), "clap")]
[JsonDerivedType(typeof(Cough), "cough")]
[JsonDerivedType(typeof(Whistle), "whistle")]
[JsonDerivedType(typeof(Knock), "knock")]
[JsonDerivedType(typeof(Laughter), "laughter")]
[JsonDerivedType(typeof(Sneeze), "sneeze")]
[JsonDerivedType(typeof(Sigh), "sigh")]
[JsonDerivedType(typeof(Gasp), "gasp")]
[JsonDerivedType(typeof(Bell), "bell")]
[JsonDerivedType(typeof(Custom), "custom")]
abstract record AudioCueKind
{
    public sealed record Snap : AudioCueKind;
    public sealed record Clap : AudioCueKind;
    public sealed record Cough : AudioCueKind;
    public sealed record Whistle : AudioCueKind;
    public sealed record Knock : AudioCueKind;
    public sealed record Laughter : AudioCueKind;
    public sealed record Sneeze : AudioCueKind;
    public sealed record Sigh : AudioCueKind;
    public sealed record Gasp : AudioCueKind;
    public sealed record Bell : AudioCueKind;
    public sealed record Custom(string Id) : AudioCueKind;

    public static AudioCueKind From(SoundCue cue) => cue == SoundCue.Snap ? new Snap() : new Clap();

    [JsonIgnore]
    public SoundCue? SoundCue => this switch
    {
        Snap => DoomsMagic.SoundCue.Snap,
        Clap => DoomsMagic.SoundCue.Clap,
        _ => null
    };

    [JsonIgnore]
    public string ClassifierIdentifier => this switch
    {
        Snap => "finger_snapping",
        Clap => "clapping",
        Cough => "cough",
        Whistle => "whistling",
        Knock => "knock",
        Laughter => "laughter",
        Sneeze => "sneeze",
        Sigh => "sigh",
        Gasp => "gasp",
        Bell => "bell",
        Custom custom => custom.Id,
        _ => ""
    };

    [JsonIgnore]
    public string DisplayName => this switch
    {
        Snap => "finger snap",
        Clap => "clapping",
        Cough => "throat clear / cough",
        Whistle => "whistle",
        Knock => "knock",
        Laughter => "laughter",
        Sneeze => "sneeze",
        Sigh => "sigh",
        Gasp => "gasp",
        Bell => "bell",
        Custom custom => custom.Id.Replace("_", " "),
        _ => ""
    };

    [JsonIgnore]
    public double DefaultThreshold => this switch
    {
        Snap => 0.99,
        Clap => 0.90,
        Cough => 0.65,
        Whistle or Knock or Bell => 0.75,
        Laughter or Sneeze or Sigh or Gasp => 0.70,
        _ => 0.75
    };

    public static HashSet<AudioCueKind> StandardNonverbal => new()
    {
        new Snap(), new Clap(), new Cough(), new Whistle(), new Knock(),
        new Laughter(), new Sneeze(), new Sigh(), new Gasp(), new Bell()
    };

    public static AudioCueKind? Match(string identifier, IEnumerable<AudioCueKind> watched) =>
        watched.FirstOrDefault(cue => cue.ClassifierIdentifier == identifier);
}

sealed record AudioClassificationFrame(double Timestamp, string TopIdentifier, double TopConfidence)
{
    public string? CompetingIdentifier { get; init; }
    public double? CompetingConfidence { get; init; }
    public double MusicConfidence { get; init; }
    public double SpeechConfidence { get; init; }
}

sealed record AudioTriggerEvent(AudioCueKind Cue, double Confidence, SignalCertainty Certainty, double Timestamp)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Identifier { get; init; } = Cue.ClassifierIdentifier;
    public string? CompetingIdentifier { get; init; }
    public double? CompetingConfidence { get; init; }
    public AudioSourcePath SourcePath { get; init; } = new AudioSourcePath.LocalMicrophone();
    public string? UncertaintyNote { get; init; }

    [JsonIgnore]
    public string SpokenSummary => Certainty switch
    {
        SignalCertainty.High => $"I heard a {Cue.DisplayName}.",
        SignalCertainty.Moderate => UncertaintyNote is string note
            ? $"I likely heard a {Cue.DisplayName} ({note})."
            : $"I likely heard a {Cue.DisplayName} (moderate confidence).",
        _ => UncertaintyNote is string note
            ? $"I may have heard a {Cue.DisplayName}, but I am uncertain ({note})."
            : $"I may have heard a {Cue.DisplayName}, but I am uncertain."
    };
}

sealed class AudioEventGate
{
    public sealed record Config
    {
        public IReadOnlyDictionary<AudioCueKind, double> Thresholds { get; init; } = new Dictionary<AudioCueKind, double>();
        public int RequiredConsecutiveMatches { get; init; } = 2;
        public double MaxWindowGap { get; init; } = 0.16;
        public double Cooldown { get; init; } = 0.8;
        public double CompetingMargin { get; init; } = 0.15;
        public double SuppressWhenCompetingMusicExceeds { get; init; } = 0.45;
        public bool AllowUncertainEvents { get; init; }

        public static Config Default => new();

        public double Threshold(AudioCueKind cue) =>
            Thresholds.TryGetValue(cue, out double threshold) ? threshold : cue.DefaultThreshold;

        public bool Equals(Config? other) =>
            other != null &&
            RequiredConsecutiveMatches == other.RequiredConsecutiveMatches &&
            MaxWindowGap == other.MaxWindowGap &&
            Cooldown == other.Cooldown &&
            CompetingMargin == other.CompetingMargin &&
            SuppressWhenCompetingMusicExceeds == other.SuppressWhenCompetingMusicExceeds &&
            AllowUncertainEvents == other.AllowUncertainEvents &&
            Thresholds.Count == other.Thresholds.Count &&
            Thresholds.All(pair => other.Thresholds.TryGetValue(pair.Key, out double value) && value == pair.Value);

        public override int GetHashCode() =>
            HashCode.Combine(RequiredConsecutiveMatches, MaxWindowGap, Cooldown, CompetingMargin, AllowUncertainEvents);
    }

    sealed class CueState
    {
        public int Streak;
        public double LastMatchTime = double.NegativeInfinity;
        public bool Fired;
        public double LastFiredTime = double.NegativeInfinity;
    }

    public Config Configuration { get; set; }
    public bool Suppressed { get; private set; }
    public string? SuppressionReason { get; private set; }
    Dictionary<AudioCueKind, CueState> states = new();
    double previousTime = double.NegativeInfinity;

    public AudioEventGate(Config? config = null)
    {
        Configuration = config ?? Config.Default;
    }

    public void SetSuppressed(bool value, string? reason = null)
    {
        Suppressed = value;
        SuppressionReason = value ? reason : null;
        if (value)
        {
            // Clear streaks so buffered audio across a mute boundary cannot stitch together.
            foreach (var state in states.Values) state.Streak = 0;
        }
    }

    public void Reset()
    {
        states = new();
        previousTime = double.NegativeInfinity;
    }

    public AudioTriggerEvent? Accept(
        AudioClassificationFrame frame,
        IEnumerable<AudioCueKind> watching,
        AudioSourcePath? sourcePath = null)
    {
        if (Suppressed || !(frame.Timestamp > previousTime)) return null;
        previousTime = frame.Timestamp;

        if (AudioCueKind.Match(frame.TopIdentifier, watching) is not AudioCueKind cue) return null;
        double threshold = Configuration.Threshold(cue);
        if (!(frame.TopConfidence >= threshold)) return null;

        double competing = frame.CompetingConfidence ?? 0;
        double margin = frame.TopConfidence - competing;
        bool heavyMusic = frame.MusicConfidence > Configuration.SuppressWhenCompetingMusicExceeds;
        bool heavySpeech = frame.SpeechConfidence > 0.45 && cue is not AudioCueKind.Cough;

        var certainty = SignalCertainty.High;
        var notes = new List<string>();

        if (heavyMusic)
        {
            certainty = SignalCertainty.Uncertain;
            notes.Add("competing background music");
        }
        else if (heavySpeech)
        {
            certainty = SignalCertainty.Uncertain;
            notes.Add("overlapping speech");
        }
        else if (competing > 0.25 || margin < Configuration.CompetingMargin)
        {
            certainty = SignalCertainty.Moderate;
            notes.Add(frame.CompetingIdentifier is string other
                ? "competing " + other.Replace("_", " ")
                : "narrow classification margin");
        }
        else if (frame.TopConfidence < Math.Min(0.95, threshold + 0.12))
        {
            certainty = SignalCertainty.Moderate;
            notes.Add("confidence " + Percent(frame.TopConfidence));
        }

        if (certainty == SignalCertainty.Uncertain && !Configuration.AllowUncertainEvents) return null;

        if (!states.TryGetValue(cue, out var state)) states[cue] = state = new CueState();
        double gapSinceMatch = frame.Timestamp - state.LastMatchTime;
        double gapSinceFire = frame.Timestamp - state.LastFiredTime;

        if (gapSinceMatch >= Configuration.Cooldown && gapSinceFire >= Configuration.Cooldown)
        {
            state.Fired = false;
            state.Streak = 0;
        }

        if (state.Streak == 0 || gapSinceMatch <= Configuration.MaxWindowGap) state.Streak += 1;
        else state.Streak = 1;
        state.LastMatchTime = frame.Timestamp;

        int required = Math.Max(1, Configuration.RequiredConsecutiveMatches);
        if (state.Fired || state.Streak < required) return null;

        state.Fired = true;
        state.LastFiredTime = frame.Timestamp;

        return new AudioTriggerEvent(cue, frame.TopConfidence, certainty, frame.Timestamp)
        {
            Identifier = frame.TopIdentifier,
            CompetingIdentifier = frame.CompetingIdentifier,
            CompetingConfidence = frame.CompetingConfidence,
            SourcePath = sourcePath ?? new AudioSourcePath.LocalMicrophone(),
            UncertaintyNote = notes.Count == 0 ? null : string.Join("; ", notes)
        };
    }

    static string Percent(double fraction) =>
        Math.Round(fraction * 100, MidpointRounding.ToEven).ToString("F0", CultureInfo.InvariantCulture) + "%";
}

/// Turns microphone audio into sound cues. Start, Stop, SetSuppressed and the feed
/// methods belong to the interface thread; Append may be called from any audio thread.
/// Handlers run on the thread that called Start when it has a synchronization context.
sealed partial class SoundMonitor
{
    /// The analysis queue of one monitoring run. The classifier and its position in the
    /// stream are only touched by the single reader of the queue.
    sealed class SoundStream
    {
        readonly Channel<(float[]? Samples, double Rate, Action? Marker)> queue =
            Channel.CreateUnbounded<(float[]?, double, Action?)>(new UnboundedChannelOptions { SingleReader = true });

        public SoundStream(Action<AudioClassificationFrame> deliverFrame, Action fail)
        {
            var classifier = new SoundClassifier(deliverFrame, fail);
            var reader = queue.Reader;
            Task.Run(async () =>
            {
                await foreach (var (samples, rate, marker) in reader.ReadAllAsync())
                {
                    if (samples != null) classifier.Analyze(samples, rate);
                    marker?.Invoke();
                }
            });
        }

        public void Analyze(float[] samples, double rate) => queue.Writer.TryWrite((samples, rate, null));
        public void Mark(Action marker)
        {
            // A closed stream has nothing left to wait for.
            if (!queue.Writer.TryWrite((null, 0, marker))) marker();
        }
        public void Close() => queue.Writer.TryComplete();
    }

    readonly object sync = new();
    // Written under sync, read without it, so the capture thread never waits for a handler.
    volatile SoundStream? stream;
    SynchronizationContext? context;
    Guid generation = Guid.NewGuid();
    SoundGate gate = new();
    AudioEventGate eventGate = new();
    HashSet<AudioCueKind> watchedCues = new();
    AudioSourcePath sourcePath = new AudioSourcePath.LocalMicrophone();
    Action<SoundCue>? legacyHandler;
    Action<AudioTriggerEvent>? eventHandler;
    Action? failureHandler;

    public bool IsMonitoring { get; private set; }
    public bool IsSuppressed { get { lock (sync) return eventGate.Suppressed; } }
    public string? SuppressionReason { get { lock (sync) return eventGate.SuppressionReason; } }

    static partial void ProbeMicrophone(ref AudioAccessStatus status);
    static partial void ReadMedia(string path, ref float[]? samples, ref double rate);
    partial void ReleaseCapture();

    /// Without the Windows half there is nothing to ask, so access stays undetermined.
    public static AudioAccessStatus CheckMicrophoneAccess()
    {
        var status = AudioAccessStatus.NotDetermined;
        ProbeMicrophone(ref status);
        return status;
    }

    public void SetSuppressed(bool suppressed, string? reason = null)
    {
        lock (sync) eventGate.SetSuppressed(suppressed, reason);
    }

    public void Start(Action<SoundCue> onCue, Action onFailure)
    {
        lock (sync)
        {
            Stop();
            IsMonitoring = true;
            legacyHandler = onCue;
            failureHandler = onFailure;
            Open(onFailure);
        }
    }

    public void Start(
        IEnumerable<AudioCueKind> watching,
        Action<AudioTriggerEvent> onEvent,
        Action onFailure,
        AudioSourcePath? sourcePath = null,
        AudioEventGate.Config? config = null)
    {
        lock (sync)
        {
            Stop();
            IsMonitoring = true;
            watchedCues = new HashSet<AudioCueKind>(watching);
            this.sourcePath = sourcePath ?? new AudioSourcePath.LocalMicrophone();
            eventGate = new AudioEventGate(config);
            eventHandler = onEvent;
            failureHandler = onFailure;
            Open(onFailure);
        }
    }

    void Open(Action onFailure)
    {
        var token = generation;
        context = SynchronizationContext.Current;
        stream = new SoundStream(
            frame => Deliver(() =>
            {
                if (generation == token) HandleFrame(frame);
            }),
            () => Deliver(() =>
            {
                if (generation != token) return;
                Stop();
                onFailure();
            }));
    }

    void Deliver(Action work)
    {
        void Run() { lock (sync) work(); }
        if (context is SynchronizationContext target) target.Post(_ => Run(), null);
        else Run();
    }

    public void Stop()
    {
        lock (sync)
        {
            generation = Guid.NewGuid();
            IsMonitoring = false;
            gate = new SoundGate();
            eventGate = new AudioEventGate(eventGate.Configuration);
            watchedCues = new();
            legacyHandler = null;
            eventHandler = null;
            failureHandler = null;
            stream?.Close();
            stream = null;
            ReleaseCapture();
        }
    }

    public void FeedClassification(AudioClassificationFrame frame)
    {
        lock (sync)
        {
            if (!IsMonitoring) return;
            HandleFrame(frame);
        }
    }

    public void SimulateFailure()
    {
        lock (sync)
        {
            if (!IsMonitoring) return;
            var fail = failureHandler;
            Stop();
            fail?.Invoke();
        }
    }

    void HandleFrame(AudioClassificationFrame frame)
    {
        if (legacyHandler != null)
        {
            if (eventGate.Suppressed ||
                SoundCue.FromRawValue(frame.TopIdentifier) is not SoundCue cue ||
                !gate.Accept(cue, frame.TopConfidence, frame.Timestamp)) return;
            legacyHandler(cue);
            return;
        }
        if (eventHandler != null && eventGate.Accept(frame, watchedCues, sourcePath) is AudioTriggerEvent heard)
            eventHandler(heard);
    }

    public void Append(double rate, Func<float[]> samples)
    {
        stream?.Analyze(samples(), rate);
    }

    /// Appends a capture buffer of 16-bit little-endian samples, keeping the first channel.
    public void Append(double rate, byte[] buffer, int count, int channels = 1)
    {
        Append(rate, () =>
        {
            int step = 2 * Math.Max(1, channels);
            var samples = new float[count / step];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (short)(buffer[i * step] | buffer[i * step + 1] << 8) / 32768f;
            return samples;
        });
    }

    /// Completes once every buffer appended so far has been analyzed and its results delivered,
    /// on a context that runs posts in order, as the interface thread does.
    public Task Drain()
    {
        if (stream is not SoundStream active) return Task.CompletedTask;
        var target = context;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        active.Mark(() =>
        {
            if (target != null) target.Post(_ => done.TrySetResult(), null);
            else done.TrySetResult();
        });
        return done.Task;
    }

    public static async Task<List<AudioTriggerEvent>> ClassifySamples(
        float[] samples,
        double rate,
        IEnumerable<AudioCueKind> cues,
        AudioSourcePath? sourcePath = null,
        AudioEventGate.Config? config = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (rate <= 0 || samples.Length == 0) return new List<AudioTriggerEvent>();
        if (!SoundClassifier.Supports(rate))
            throw new UserIssue($"Unsupported audio sample rate ({rate.ToString("0.0#####", CultureInfo.InvariantCulture)} Hz).");

        var watched = new HashSet<AudioCueKind>(cues);
        var path = sourcePath ?? new AudioSourcePath.RecordedFile("memory");
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var localGate = new AudioEventGate(config);
            var events = new List<AudioTriggerEvent>();
            bool failed = false;
            var classifier = new SoundClassifier(
                frame =>
                {
                    if (localGate.Accept(frame, watched, path) is AudioTriggerEvent heard) events.Add(heard);
                },
                () => failed = true);

            int chunkSize = Math.Max(1024, (int)(rate * 0.1));
            for (int offset = 0; offset < samples.Length && !failed; offset += chunkSize)
            {
                token.ThrowIfCancellationRequested();
                int end = Math.Min(samples.Length, offset + chunkSize);
                classifier.Analyze(samples[offset..end], rate);
            }
            if (!failed) classifier.Finish();
            if (failed) throw new UserIssue("Sound classification failed on the supplied audio.");
            return events;
        }, token);
    }

    public static Task<List<AudioTriggerEvent>> ClassifyFile(
        Uri url,
        IEnumerable<AudioCueKind> cues,
        AudioEventGate.Config? config = null,
        CancellationToken token = default) =>
        ClassifyFile(url.IsAbsoluteUri ? url.LocalPath : url.OriginalString, cues, config, token);

    public static async Task<List<AudioTriggerEvent>> ClassifyFile(
        string path,
        IEnumerable<AudioCueKind> cues,
        AudioEventGate.Config? config = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string name = Path.GetFileName(path);
        if (!File.Exists(path)) throw new UserIssue($"Audio file not found: {name}");

        // Reading and decoding stay off the caller's thread, as the Mac never reads on the main actor.
        var (samples, rate) = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            float[]? read = null;
            double readRate = 0;
            try
            {
                if (!ReadWave(File.ReadAllBytes(path), ref read, ref readRate)) ReadMedia(path, ref read, ref readRate);
            }
            catch (Exception e) when (e is not UserIssue and not OperationCanceledException)
            {
                throw new UserIssue($"Could not read audio file: {name}", e);
            }
            if (read == null) throw new UserIssue($"Could not read audio file: {name}");
            return (read, readRate);
        }, token);
        if (rate <= 0 || samples.Length == 0) return new List<AudioTriggerEvent>();
        return await ClassifySamples(samples, rate, cues, new AudioSourcePath.RecordedFile(name), config, token);
    }

    /// Reads the first channel of an uncompressed WAV file: 8 to 32-bit integers or floating point.
    static bool ReadWave(byte[] data, ref float[]? samples, ref double rate)
    {
        if (data.Length < 12 || Encoding.ASCII.GetString(data, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(data, 8, 4) != "WAVE") return false;

        int format = 0, channels = 0, bits = 0, sampleRate = 0;
        for (int at = 12; at + 8 <= data.Length;)
        {
            string id = Encoding.ASCII.GetString(data, at, 4);
            long size = BitConverter.ToUInt32(data, at + 4);
            int body = at + 8;
            if (id == "fmt " && size >= 16 && body + 16 <= data.Length)
            {
                format = BitConverter.ToUInt16(data, body);
                channels = BitConverter.ToUInt16(data, body + 2);
                sampleRate = BitConverter.ToInt32(data, body + 4);
                bits = BitConverter.ToUInt16(data, body + 14);
                // The extensible layout keeps the real format in the first two bytes of its identifier.
                if (format == 0xFFFE && size >= 26 && body + 26 <= data.Length) format = BitConverter.ToUInt16(data, body + 24);
            }
            else if (id == "data")
            {
                bool integer = format == 1 && bits is 8 or 16 or 24 or 32;
                bool floating = format == 3 && bits is 32 or 64;
                if (channels < 1 || sampleRate <= 0 || !(integer || floating)) return false;
                int width = bits / 8, frame = width * channels;
                int count = (int)(Math.Min(size, data.Length - body) / frame);
                var result = new float[count];
                for (int i = 0; i < count; i++)
                {
                    int p = body + i * frame;
                    result[i] = (format, bits) switch
                    {
                        (1, 8) => (data[p] - 128) / 128f,
                        (1, 16) => BitConverter.ToInt16(data, p) / 32768f,
                        (1, 24) => ((data[p] | data[p + 1] << 8 | (sbyte)data[p + 2] << 16)) / 8388608f,
                        (1, 32) => BitConverter.ToInt32(data, p) / 2147483648f,
                        (3, 32) => BitConverter.ToSingle(data, p),
                        _ => (float)BitConverter.ToDouble(data, p)
                    };
                }
                samples = result;
                rate = sampleRate;
                return true;
            }
            at = body + (int)Math.Min(size + (size & 1), int.MaxValue - body);
        }
        return false;
    }
}
