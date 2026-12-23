namespace DoomsMagic;

/// Decides when a spoken request is complete. Listening stays open until the words describe a task:
/// a pause alone never cuts a request short. Every timing lives in Timing and every word list in
/// TaskCompleteness. Moments are readings of VoiceClock.Now, passed in so tests can use their own.
///
/// How a session drives it, all from one thread:
///   Heard(text, final, at)   every partial and final transcript. Returns true when the words changed.
///   HeardLevel(level, at)    every input level (RMS times ten). Returns true when it counts as sound.
///   Deadline                 when to call Evaluate next, or null while no utterance is open.
///   Evaluate(at)             at or after the deadline: Submit(text), Drop, KeepListening or Hold(draft).
///   Conclude()               the input ended (a voice file ran out): decide now, without waiting.
///   Cancel()                 a typed request or the assistant's voice supersedes what was heard.
///   Reset()                  listening stopped: also forget the room's noise floor.
///   IsOpen, Text, Draft      whether an utterance is open, everything heard so far, a held draft.
sealed class VoiceEndpoint
{
    public sealed record Timing
    {
        /// Quiet needed after the last change in the words and after the last sound before the words are judged.
        public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(800);
        /// Words unchanged for this long are judged even while the room stays loud.
        public TimeSpan Stall { get; init; } = TimeSpan.FromSeconds(2);
        /// Quiet after an unfinished request before its words move into the command field as a draft.
        public TimeSpan Hold { get; init; } = TimeSpan.FromSeconds(8);
        /// The longest single utterance. It is judged at once and submitted unless it is filler.
        public TimeSpan Ceiling { get; init; } = TimeSpan.FromSeconds(60);
        /// Fewer words than this are not yet a task, unless the session recognizes them as a command.
        public int MinimumWords { get; init; } = 3;
    }

    /// What to do with the words heard so far.
    public abstract record Decision
    {
        /// Run the words as one command.
        public sealed record Submit(string Text) : Decision;
        /// Nothing but filler: forget it silently and keep listening.
        public sealed record Drop : Decision;
        /// Not a task yet: keep the utterance open and keep listening.
        public sealed record KeepListening : Decision;
        /// Still unfinished after the hold: show the words as a draft. Nothing runs, listening continues
        /// and the next speech continues the draft.
        public sealed record Hold(string Draft) : Decision;
    }

    public Timing Timings { get; set; }
    /// Whether the session recognizes the words as a command on its own. Supplied by the session.
    public Func<string, bool>? Recognizes { get; set; }

    readonly SoundFloor room = new();
    TimeSpan? lastLevel;
    string draft = "";
    string earlier = "";
    string segment = "";
    // The recognizer's running transcript in its current task, and the part of it already kept.
    string transcript = "";
    string anchor = "";
    TimeSpan? startedAt;
    TimeSpan? changedAt;
    bool judged;

    public TimeSpan? LastSound { get; private set; }

    public VoiceEndpoint(Timing? timing = null) => Timings = timing ?? new Timing();

    public bool IsOpen => startedAt != null;

    /// Everything heard so far in this utterance, after any held draft.
    public string Text => Join(draft, Join(earlier, segment));

    /// Words held after an unfinished request, which the next speech continues.
    public string Draft => draft;

    /// Takes one partial or final transcript. A final does not end the utterance: its words are kept.
    /// Returns false when the words did not change.
    public bool Heard(string text, bool final, TimeSpan at)
    {
        string raw = text.Trim();
        string words = raw;
        // The recognizer may still be repeating words already kept. Take only what is new.
        if (anchor.Length > 0)
        {
            if (StartsWithWords(raw, anchor, out string rest)) words = rest;
            else anchor = "";
        }
        transcript = raw;
        string before = Text;
        if (words.Length > 0)
        {
            // A recognizer can start its transcript over. Keep what it dropped.
            if (StartsOver(segment, words)) earlier = Join(earlier, segment);
            segment = words;
        }
        if (final)
        {
            earlier = Join(earlier, segment);
            segment = "";
            transcript = "";
            anchor = "";
        }
        if (Text == before) return false;
        startedAt ??= at;
        changedAt = at;
        judged = false;
        return true;
    }

    /// Takes one input level. Returns true when it is sound against the room's noise floor.
    public bool HeardLevel(double level, TimeSpan at)
    {
        double elapsed = lastLevel is { } last ? (at - last).TotalSeconds : 0;
        lastLevel = at;
        if (!room.Hears(level, elapsed)) return false;
        LastSound = at;
        return true;
    }

    public bool HeardSound(TimeSpan within, TimeSpan now) => LastSound is { } last && now < last + within;

    /// When the words should be judged next.
    public TimeSpan? Deadline
    {
        get
        {
            if (startedAt is not { } started || changedAt is not { } changed) return null;
            var quiet = judged ? Timings.Hold : Timings.Pause;
            var due = changed + quiet;
            if (LastSound is { } sound)
                due = Max(due, Min(sound + quiet, changed + Timings.Stall + (judged ? Timings.Hold : TimeSpan.Zero)));
            return Min(due, started + Timings.Ceiling);
        }
    }

    /// Judges the words at or after the deadline.
    public Decision Evaluate(TimeSpan at)
    {
        if (startedAt is not { } started || Deadline is not { } due || at < due) return new Decision.KeepListening();
        string text = Text;
        var verdict = TaskCompleteness.Judge(text, Recognizes, Timings.MinimumWords);
        if (at >= started + Timings.Ceiling)
            return verdict == TaskCompleteness.Verdict.Filler ? Dropped() : new Decision.Submit(Finish());
        switch (verdict)
        {
            case TaskCompleteness.Verdict.Complete: return new Decision.Submit(Finish());
            case TaskCompleteness.Verdict.Filler: return Dropped();
        }
        if (judged) return Held();
        // Keep listening. New speech extends these words and they are judged again at the next pause.
        judged = true;
        Keep();
        return new Decision.KeepListening();
    }

    /// The input ended: decide now. Unfinished words become a draft, never a command.
    public Decision Conclude()
    {
        if (!IsOpen) return new Decision.KeepListening();
        return TaskCompleteness.Judge(Text, Recognizes, Timings.MinimumWords) switch
        {
            TaskCompleteness.Verdict.Complete => new Decision.Submit(Finish()),
            TaskCompleteness.Verdict.Filler => Dropped(),
            _ => Held(),
        };
    }

    /// Forgets the open utterance and any held draft.
    public void Cancel()
    {
        draft = "";
        Close();
        transcript = "";
        anchor = "";
    }

    /// Forgets everything, including the room's noise floor.
    public void Reset()
    {
        Cancel();
        room.Reset();
        lastLevel = null;
        LastSound = null;
    }

    string Finish()
    {
        string spoken = Text;
        Cancel();
        return spoken;
    }

    // Dropped words are used up: a recognizer that carries on with the same transcript starts after them.
    Decision Dropped()
    {
        string used = transcript;
        Cancel();
        anchor = used;
        transcript = used;
        return new Decision.Drop();
    }

    Decision Held()
    {
        string spoken = Text;
        Keep();
        Close();
        draft = spoken;
        return new Decision.Hold(spoken);
    }

    // Keeps the words so far, so a recognizer that carries on with the same transcript only adds to them.
    void Keep()
    {
        earlier = Join(earlier, segment);
        segment = "";
        anchor = transcript;
    }

    void Close()
    {
        earlier = "";
        segment = "";
        startedAt = null;
        changedAt = null;
        judged = false;
    }

    /// A revision keeps its length or its opening word. A fresh start has neither.
    public static bool StartsOver(string previous, string next)
    {
        var before = previous.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var after = next.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (before.Length < 3 || after.Length == 0 || after.Length * 2 > before.Length) return false;
        return after[0] != before[0];
    }

    static bool StartsWithWords(string text, string prefix, out string rest)
    {
        var words = TaskCompleteness.Words(text);
        var start = TaskCompleteness.Words(prefix);
        rest = "";
        if (start.Count == 0 || words.Count < start.Count || !words.Take(start.Count).SequenceEqual(start)) return false;
        // Skip as many raw tokens as the prefix had, so the new words keep their own spelling.
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var prefixTokens = prefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        rest = tokens.Length >= prefixTokens.Length ? string.Join(' ', tokens.Skip(prefixTokens.Length)) : "";
        return true;
    }

    static string Join(string first, string second) =>
        first.Length == 0 ? second : second.Length == 0 ? first : first + " " + second;

    static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

/// Whether spoken words describe a task yet. A pure function: every word list lives here.
/// Culture-invariant, case-insensitive, punctuation around words ignored.
static class TaskCompleteness
{
    public enum Verdict { Complete, Incomplete, Filler }

    /// Words that alone are not a request: fillers, greetings and the wake word.
    public static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "um", "uh", "hmm", "er", "okay", "ok", "so", "well", "like", "yeah", "hey", "hi", "doomsmagic"
    };

    /// A request that ends on one of these words is still being spoken.
    public static readonly HashSet<string> OpenWords = new(StringComparer.Ordinal)
    {
        "and", "or", "but", "so", "then", "because", "if", "when", "while", "to", "the", "a", "an",
        "my", "your", "our", "their", "this", "these", "those", "with", "for", "of", "in", "on", "at",
        "from", "into", "about", "like", "um", "uh", "please", "also", "plus"
    };

    /// A request that ends on one of these words is still naming something, so the session's own
    /// recognition does not finish it: "open the" must not open an app whose name starts with "the".
    public static readonly HashSet<string> Articles = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "my", "your", "our", "their"
    };

    /// A request that ends on one of these phrases is still being spoken.
    public static readonly string[] OpenEndings =
    {
        "can you", "could you", "would you", "will you", "i want", "i want to", "i need", "i need to",
        "i'd like", "i'd like to", "let's", "go ahead and", "and then"
    };

    /// Spoken words that stop listening, at once.
    public static readonly HashSet<string> StopListening = new(StringComparer.Ordinal)
    {
        "stop listening", "停止监听", "停止聆听"
    };

    /// Spoken words that stop the current work.
    public static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "stop", "disconnect", "停止", "取消"
    };

    public static bool IsStopListening(string text) => StopListening.Contains(string.Join(' ', Words(text)));

    public static bool IsStopPhrase(string text)
    {
        string spoken = string.Join(' ', Words(text));
        return Stop.Contains(spoken) || StopListening.Contains(spoken);
    }

    /// Complete when the session recognizes a command; otherwise incomplete when the words end open
    /// or are fewer than the minimum; otherwise complete. Nothing but filler is filler.
    public static Verdict Judge(string text, Func<string, bool>? recognizes = null, int minimumWords = 3)
    {
        var words = Words(text);
        if (words.Count == 0) return Verdict.Filler;
        if (!Articles.Contains(words[^1]) && recognizes?.Invoke(text.Trim()) == true) return Verdict.Complete;
        if (words.All(Fillers.Contains)) return Verdict.Filler;
        if (OpenWords.Contains(words[^1])) return Verdict.Incomplete;
        foreach (string ending in OpenEndings)
        {
            var tail = ending.Split(' ');
            if (words.Count >= tail.Length && words.Skip(words.Count - tail.Length).SequenceEqual(tail))
                return Verdict.Incomplete;
        }
        return words.Count < minimumWords ? Verdict.Incomplete : Verdict.Complete;
    }

    /// Lowercase words without the punctuation around them. Each Chinese or Japanese character counts as a word.
    public static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        void End()
        {
            if (current.Length > 0) words.Add(current.ToString());
            current.Clear();
        }
        foreach (var scalar in AppName.Folded(text).Replace('’', '\'').ToLowerInvariant().EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(scalar)) End();
            else if (IsIdeograph(scalar)) { End(); words.Add(scalar.ToString()); }
            else if (Rune.IsLetterOrDigit(scalar) || scalar.Value == '\'') current.Append(scalar.ToString());
            else if (Rune.IsPunctuation(scalar) || Rune.IsSymbol(scalar)) { if (scalar.Value != '-') End(); else current.Append('-'); }
            else current.Append(scalar.ToString());
        }
        End();
        // An apostrophe at the edge of a word is a quote mark.
        for (int index = 0; index < words.Count; index++) words[index] = words[index].Trim('\'', '-');
        words.RemoveAll(word => word.Length == 0);
        return words;
    }

    static bool IsIdeograph(Rune scalar) =>
        scalar.Value is >= 0x3040 and <= 0x30FF or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF
            or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x2FFFF;
}

/// Judges sound against the room's own noise floor, so a quiet microphone still counts.
sealed class SoundFloor
{
    /// Sound is this many times the floor, plus a margin.
    public double Ratio = 2.5;
    public double Margin = 0.004;
    /// Seconds for the floor to follow a louder room, and a quieter one.
    public double Rise = 30.0;
    public double Fall = 0.15;
    public double StartCeiling = 0.05;
    public double? Floor { get; private set; }

    public void Reset() => Floor = null;

    /// Takes one input level and the seconds since the previous one. Returns true for sound.
    public bool Hears(double level, double elapsed)
    {
        // A muted or gated input reports exact silence and says nothing about the room.
        if (!(level > 0)) return false;
        if (Floor is not { } current)
        {
            double first = Math.Min(level, StartCeiling);
            Floor = first;
            return level > first * Ratio + Margin;
        }
        double seconds = Math.Min(Math.Max(elapsed, 0), 0.5);
        double step = 1 - Math.Exp(-seconds / (level < current ? Fall : Rise));
        double next = current + (level - current) * step;
        Floor = next;
        return level > next * Ratio + Margin;
    }

    /// The input level of one buffer: the loudest channel's RMS, times ten, at most one.
    /// Samples are interleaved when there is more than one channel.
    public static double Level(ReadOnlySpan<float> samples, int channels = 1)
    {
        channels = Math.Max(1, channels);
        int frames = samples.Length / channels;
        if (frames == 0) return 0;
        double loudest = 0;
        for (int channel = 0; channel < channels; channel++)
        {
            double power = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                double sample = samples[frame * channels + channel];
                power += sample * sample;
            }
            loudest = Math.Max(loudest, power);
        }
        return Math.Min(1, Math.Sqrt(loudest / frames) * 10);
    }
}
