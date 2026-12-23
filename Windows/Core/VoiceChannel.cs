using System.Globalization;

namespace DoomsMagic;

enum VoiceInputChannel { Voice, Typing }

abstract record PlaybackSource
{
    public sealed record None : PlaybackSource;
    public sealed record AssistantSpeech : PlaybackSource;
    public sealed record HostReadAloud(string? App) : PlaybackSource;
    public sealed record MediaPlayback(string? App) : PlaybackSource;
}

readonly record struct HostPlaybackState(bool Active, PlaybackSource Source, string? SpokenText)
{
    public static readonly HostPlaybackState Inactive = new(false, new PlaybackSource.None(), null);

    public static HostPlaybackState Assistant(string? text) =>
        new(true, new PlaybackSource.AssistantSpeech(), text);

    public static HostPlaybackState HostReadAloud(string? app = null, string? text = null) =>
        new(true, new PlaybackSource.HostReadAloud(app), text);

    public static HostPlaybackState Media(string? app = null, string? text = null) =>
        new(true, new PlaybackSource.MediaPlayback(app), text);
}

abstract record VoiceChannelState
{
    public sealed record Idle : VoiceChannelState;
    public sealed record Listening : VoiceChannelState;
    public sealed record MutedForTyping : VoiceChannelState;
    public sealed record PausedForPlayback(PlaybackSource Source) : VoiceChannelState;
    public sealed record Recovering(int Attempt) : VoiceChannelState;
    public sealed record Failed(string Message) : VoiceChannelState;
}

/// The steady clock the voice channel measures guards, windows and backoff with.
/// A clock that moves only when told, standing in for real time in one flow of work.
interface VoiceTime
{
    TimeSpan Now { get; }
    Task Sleep(TimeSpan duration, CancellationToken token);
}

static class VoiceClock
{
    /// Replaces real time for the current flow of work and what it starts.
    public static readonly AsyncLocal<VoiceTime?> Override = new();

    public static TimeSpan Now => Override.Value?.Now ?? Stopwatch.GetElapsedTime(0);

    public static Task Sleep(TimeSpan duration, CancellationToken token = default) =>
        Override.Value?.Sleep(duration, token) ?? Task.Delay(duration, token);
}

static class SpeechLocale
{
    const string ExtraTrimCharacters = "。，？！、；：“”‘’「」『』（）【】《》〈〉…—–·";

    static readonly HashSet<string> BargeInCommands = new(StringComparer.Ordinal)
    {
        "stop", "stop listening", "disconnect", "cancel", "pause", "be quiet", "quiet",
        "停止", "停", "停下", "停止监听", "断开", "取消", "别说了", "闭嘴", "暂停", "静音"
    };

    static bool IsWhitespace(Rune scalar) => Rune.IsWhiteSpace(scalar);

    static bool IsTrimCharacter(Rune scalar) =>
        Rune.IsWhiteSpace(scalar) || Rune.IsPunctuation(scalar) ||
        (scalar.IsBmp && ExtraTrimCharacters.Contains((char)scalar.Value));

    static string Trim(string text, Func<Rune, bool> remove)
    {
        var scalars = text.EnumerateRunes().ToList();
        int start = 0, end = scalars.Count;
        while (start < end && remove(scalars[start])) start++;
        while (end > start && remove(scalars[end - 1])) end--;
        return string.Concat(scalars.Skip(start).Take(end - start).Select(scalar => scalar.ToString()));
    }

    static int Count(string text) => new StringInfo(text).LengthInTextElements;

    public static string? WhisperLanguageCode(Locale? locale)
    {
        if (locale is not { } value) return "auto";
        string raw = value.Identifier.Replace("_", "-").ToLowerInvariant();
        if (raw.Length == 0 || raw == "auto") return "auto";
        if (raw.StartsWith("zh", StringComparison.Ordinal)) return "zh";
        if (value.LanguageCode is { Length: > 0 } code) return code;
        return raw.Split('-', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    public static List<string> CandidateIdentifiers(Locale locale)
    {
        string normalized = locale.Identifier.Replace("_", "-");
        string lower = normalized.ToLowerInvariant();
        var candidates = new List<string> { normalized };
        if (lower is "zh-cn" or "zh-hans" or "zh-hans-cn" or "zh")
            candidates.AddRange(new[] { "zh-Hans-CN", "zh-Hans", "zh-CN" });
        else if (lower is "zh-tw" or "zh-hant" or "zh-hant-tw")
            candidates.AddRange(new[] { "zh-Hant-TW", "zh-Hant", "zh-TW" });
        else if (lower is "zh-hk" or "zh-hant-hk")
            candidates.AddRange(new[] { "zh-Hant-HK", "zh-HK", "zh-Hant" });
        else if (locale.LanguageCode is { Length: > 0 } lang)
            candidates.Add(lang);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return candidates.Where(candidate => seen.Add(candidate.ToLowerInvariant())).ToList();
    }

    public static Locale? Resolve(Locale? requested,
                                  IReadOnlySet<Locale> supported,
                                  Func<Locale, bool> onDeviceSupported,
                                  Locale? fallback = null)
    {
        var byLower = new Dictionary<string, Locale>(StringComparer.Ordinal);
        foreach (var locale in supported)
            byLower.TryAdd(locale.Identifier.Replace("_", "-").ToLowerInvariant(), locale);

        Locale? Match(Locale locale)
        {
            foreach (string id in CandidateIdentifiers(locale))
                if (byLower.TryGetValue(id.ToLowerInvariant(), out var exact) && onDeviceSupported(exact))
                    return exact;
            if (locale.LanguageCode is { } lang)
            {
                foreach (var same in supported.Where(item => item.LanguageCode == lang)
                             .OrderBy(item => item.Identifier, StringComparer.Ordinal))
                    if (onDeviceSupported(same)) return same;
            }
            return onDeviceSupported(locale) ? locale : null;
        }

        if (requested is { } wanted) return Match(wanted);
        if (Match(fallback ?? Locale.Current) is { } resolved) return resolved;
        foreach (var locale in supported.OrderBy(item => item.Identifier, StringComparer.Ordinal))
            if (onDeviceSupported(locale)) return locale;
        return null;
    }

    public static string NormalizeTranscript(string text)
    {
        string trimmed = Trim(text, IsTrimCharacter);
        if (trimmed.Length == 0) return "";
        var result = new StringBuilder(trimmed.Length);
        bool pendingSpace = false, lastWasCJK = false;

        foreach (var scalar in trimmed.ToLowerInvariant().EnumerateRunes())
        {
            if (IsTrimCharacter(scalar))
            {
                if (result.Length > 0) pendingSpace = true;
                continue;
            }
            bool cjk = IsCJK(scalar);
            if (pendingSpace)
            {
                if (!(lastWasCJK && cjk)) result.Append(' ');
                pendingSpace = false;
            }
            result.Append(scalar.ToString());
            lastWasCJK = cjk;
        }
        return Trim(result.ToString(), IsWhitespace);
    }

    public static bool IsBargeInControlCommand(string text)
    {
        string normalized = NormalizeTranscript(text);
        return normalized.Length > 0 && BargeInCommands.Contains(normalized);
    }

    public static double PlaybackOverlap(string candidate, string reference)
    {
        string cand = NormalizeTranscript(candidate);
        string refText = NormalizeTranscript(reference);
        if (cand.Length == 0 || refText.Length == 0) return 0;
        if (cand == refText) return 1.0;
        if (refText.Contains(cand, StringComparison.Ordinal) && Count(cand) >= 4) return 1.0;
        if (cand.Contains(refText, StringComparison.Ordinal) && Count(refText) >= 4)
            return (double)Count(refText) / Count(cand);

        var candTokens = SimilarityUnits(cand);
        var refTokens = new HashSet<string>(SimilarityUnits(refText), StringComparer.Ordinal);
        if (candTokens.Count == 0 || refTokens.Count == 0) return 0;
        int hits = candTokens.Count(refTokens.Contains);
        return (double)hits / candTokens.Count;
    }

    static List<string> SimilarityUnits(string normalized)
    {
        var units = new List<string>();
        var latinBuffer = new StringBuilder();
        var cjkChars = new List<string>();

        void FlushLatin()
        {
            if (latinBuffer.Length == 0) return;
            units.Add(latinBuffer.ToString());
            latinBuffer.Clear();
        }

        void FlushCJK()
        {
            if (cjkChars.Count == 0) return;
            if (cjkChars.Count == 1) units.Add(cjkChars[0]);
            else
                for (int index = 0; index < cjkChars.Count - 1; index++)
                    units.Add(cjkChars[index] + cjkChars[index + 1]);
            cjkChars.Clear();
        }

        var characters = StringInfo.GetTextElementEnumerator(normalized);
        while (characters.MoveNext())
        {
            string character = characters.GetTextElement();
            if (character.EnumerateRunes().All(IsWhitespace))
            {
                FlushLatin();
                FlushCJK();
            }
            else if (character.EnumerateRunes().All(IsCJK))
            {
                FlushLatin();
                cjkChars.Add(character);
            }
            else
            {
                FlushCJK();
                latinBuffer.Append(character);
            }
        }
        FlushLatin();
        FlushCJK();
        return units;
    }

    static bool IsCJK(Rune scalar) => scalar.Value is
        (>= 0x4E00 and <= 0x9FFF) or // CJK Unified Ideographs
        (>= 0x3400 and <= 0x4DBF) or // CJK Extension A
        (>= 0x3040 and <= 0x30FF) or // Hiragana & Katakana
        (>= 0xAC00 and <= 0xD7AF);   // Hangul
}

abstract record TranscriptDecision
{
    public sealed record Emit(string Text, bool Final) : TranscriptDecision;
    public sealed record Ignore : TranscriptDecision;
}

sealed class TranscriptDeduplicator
{
    public TimeSpan Window;
    string lastPartial = "";
    string? lastFinalNormalized;
    TimeSpan? lastFinalAt;
    bool taskFinalized;

    public TranscriptDeduplicator(TimeSpan? window = null) => Window = window ?? TimeSpan.FromMilliseconds(1200);

    public bool IsTaskFinalized => taskFinalized;

    public void BeginTurn()
    {
        lastPartial = "";
        taskFinalized = false;
    }

    public void DiscardPartial()
    {
        lastPartial = "";
        taskFinalized = false;
    }

    public void Reset()
    {
        lastPartial = "";
        lastFinalNormalized = null;
        lastFinalAt = null;
        taskFinalized = false;
    }

    public TranscriptDecision Accept(string rawText, bool final, TimeSpan? now = null)
    {
        var time = now ?? VoiceClock.Now;
        string trimmed = rawText.Trim();
        if (trimmed.Length == 0)
        {
            if (!final || taskFinalized) return new TranscriptDecision.Ignore();
            taskFinalized = true;
            lastPartial = "";
            return new TranscriptDecision.Emit("", true);
        }

        if (!final)
        {
            if (taskFinalized) return new TranscriptDecision.Ignore();
            if (trimmed == lastPartial) return new TranscriptDecision.Ignore();
            lastPartial = trimmed;
            return new TranscriptDecision.Emit(trimmed, false);
        }

        if (taskFinalized) return new TranscriptDecision.Ignore();
        taskFinalized = true;
        lastPartial = "";

        string normalized = SpeechLocale.NormalizeTranscript(trimmed);
        if (normalized.Length == 0) return new TranscriptDecision.Emit("", true);
        if (lastFinalNormalized is { } prev && lastFinalAt is { } prevTime &&
            time - prevTime < Window && prev == normalized)
            return new TranscriptDecision.Ignore();
        lastFinalNormalized = normalized;
        lastFinalAt = time;
        return new TranscriptDecision.Emit(trimmed, true);
    }
}

enum PlaybackDecision { Allow, AllowBargeIn, SuppressHostPlayback, SuppressEcho }

sealed class HostPlaybackGate
{
    public TimeSpan TailGuard;
    public TimeSpan EchoWindow;
    public double OverlapThreshold;
    public bool SuppressUnknownHostAudio;

    public HostPlaybackState State { get; private set; } = HostPlaybackState.Inactive;
    TimeSpan? lastEndedAt;
    readonly List<(string Normalized, TimeSpan RecordedAt)> recentPlaybackTexts = new();

    public HostPlaybackGate(TimeSpan? tailGuard = null,
                            TimeSpan? echoWindow = null,
                            double overlapThreshold = 0.60,
                            bool suppressUnknownHostAudio = true)
    {
        TailGuard = tailGuard ?? TimeSpan.FromMilliseconds(450);
        EchoWindow = echoWindow ?? TimeSpan.FromSeconds(4);
        OverlapThreshold = overlapThreshold;
        SuppressUnknownHostAudio = suppressUnknownHostAudio;
    }

    public void Update(HostPlaybackState newState, TimeSpan? now = null)
    {
        var time = now ?? VoiceClock.Now;
        if (newState.Active && newState.SpokenText is { } spoken)
        {
            string normalized = SpeechLocale.NormalizeTranscript(spoken);
            if (normalized.Length > 0)
            {
                recentPlaybackTexts.Add((normalized, time));
                if (recentPlaybackTexts.Count > 8)
                    recentPlaybackTexts.RemoveRange(0, recentPlaybackTexts.Count - 8);
            }
        }
        if (State.Active && !newState.Active) lastEndedAt = time;
        State = newState;
        Prune(time);
    }

    public void Reset()
    {
        State = HostPlaybackState.Inactive;
        lastEndedAt = null;
        recentPlaybackTexts.Clear();
    }

    bool HasReferenceText => !string.IsNullOrWhiteSpace(State.SpokenText);

    public bool IsAudioGated(TimeSpan? now = null)
    {
        var time = now ?? VoiceClock.Now;
        if (State.Active)
        {
            if (State.Source is PlaybackSource.AssistantSpeech) return true;
            if (SuppressUnknownHostAudio && !HasReferenceText) return true;
            return false;
        }
        return lastEndedAt is { } ended && time - ended < TailGuard;
    }

    public PlaybackDecision Evaluate(string transcript, TimeSpan? now = null)
    {
        var time = now ?? VoiceClock.Now;
        Prune(time);
        if (SpeechLocale.IsBargeInControlCommand(transcript))
            return State.Active ? PlaybackDecision.AllowBargeIn : PlaybackDecision.Allow;
        if (MatchesRecentPlayback(transcript)) return PlaybackDecision.SuppressEcho;
        if (State.Active)
        {
            if (State.Source is PlaybackSource.AssistantSpeech) return PlaybackDecision.SuppressHostPlayback;
            if (SuppressUnknownHostAudio && !HasReferenceText) return PlaybackDecision.SuppressHostPlayback;
        }
        if (lastEndedAt is { } ended && time - ended < TailGuard && recentPlaybackTexts.Count == 0)
            return PlaybackDecision.SuppressHostPlayback;
        return PlaybackDecision.Allow;
    }

    bool MatchesRecentPlayback(string transcript)
    {
        if (State.Active && State.SpokenText is { } current &&
            SpeechLocale.PlaybackOverlap(transcript, current) >= OverlapThreshold)
            return true;
        foreach (var item in recentPlaybackTexts)
            if (SpeechLocale.PlaybackOverlap(transcript, item.Normalized) >= OverlapThreshold)
                return true;
        return false;
    }

    void Prune(TimeSpan now) => recentPlaybackTexts.RemoveAll(item => now - item.RecordedAt > EchoWindow);
}

abstract record SpeechErrorClass
{
    public sealed record IdleNoSpeech : SpeechErrorClass;
    public sealed record Cancelled : SpeechErrorClass;
    public sealed record Transient : SpeechErrorClass;
    public sealed record Fatal(string Message) : SpeechErrorClass;
}

/// A failure reported by a speech recognizer, by domain and code, the way the recognizer names it.
sealed class SpeechRecognitionError : Exception
{
    public const string AssistantDomain = "kAFAssistantErrorDomain";
    public const string SpeechDomain = "SFSpeechErrorDomain";
    public const string CocoaDomain = "NSCocoaErrorDomain";
    public const int UserCancelled = 3072;

    public string Domain { get; }
    public int Code { get; }

    public SpeechRecognitionError(string domain, int code, string? message = null)
        : base(message ?? $"The operation couldn’t be completed. ({domain} error {code}.)")
    {
        Domain = domain;
        Code = code;
    }

    /// Recognition ended because nobody spoke.
    public static SpeechRecognitionError NoSpeech() => new(AssistantDomain, 1110);
    /// Recognition was stopped on purpose.
    public static SpeechRecognitionError Stopped() => new(AssistantDomain, 216);
    /// The recognizer failed in a way that a new attempt may fix.
    public static SpeechRecognitionError Interrupted(string? message = null) => new(SpeechDomain, 1, message);
}

sealed class SpeechErrorPolicy
{
    public int MaxRetries;
    public TimeSpan[] BackoffDurations;
    public int ConsecutiveFailures { get; private set; }

    public SpeechErrorPolicy(int maxRetries = 3, TimeSpan[]? backoffDurations = null)
    {
        MaxRetries = maxRetries;
        BackoffDurations = backoffDurations ?? new[]
        {
            TimeSpan.FromMilliseconds(150),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(900)
        };
    }

    public static SpeechErrorClass Classify(Exception error)
    {
        if (error is OperationCanceledException) return new SpeechErrorClass.Cancelled();
        if (error is UserIssue issue) return new SpeechErrorClass.Fatal(issue.Message);
        if (error is SpeechRecognitionError recognition)
        {
            if (recognition.Domain == SpeechRecognitionError.AssistantDomain)
            {
                switch (recognition.Code)
                {
                    case 1110: return new SpeechErrorClass.IdleNoSpeech();
                    case 209 or 216 or 301: return new SpeechErrorClass.Cancelled();
                    case 203 or 1101 or 1107: return new SpeechErrorClass.Transient();
                }
            }
            if (recognition.Domain == SpeechRecognitionError.CocoaDomain &&
                recognition.Code == SpeechRecognitionError.UserCancelled)
                return new SpeechErrorClass.Cancelled();
            if (recognition.Domain is SpeechRecognitionError.SpeechDomain or "com.apple.Speech")
                return new SpeechErrorClass.Transient();
        }
        return new SpeechErrorClass.Fatal("Speech ended. Tap the mic to retry.");
    }

    public void RecordSuccess() => ConsecutiveFailures = 0;

    public void Reset() => ConsecutiveFailures = 0;

    public TimeSpan? NextRetryDelay()
    {
        if (ConsecutiveFailures >= MaxRetries) return null;
        int index = Math.Min(ConsecutiveFailures, Math.Max(0, BackoffDurations.Length - 1));
        ConsecutiveFailures++;
        return BackoffDurations.Length == 0 ? TimeSpan.FromMilliseconds(200) : BackoffDurations[index];
    }
}
