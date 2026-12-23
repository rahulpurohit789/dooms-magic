using System.Globalization;

namespace DoomsMagic;

/// What the person asked Doom's Magic to stop, pause or give back while it works.
abstract record Interruption
{
    public sealed record StopTask(string? Target = null) : Interruption;
    public sealed record StopAll : Interruption;
    public sealed record EmergencyStop : Interruption;
    public sealed record Pause : Interruption;
    public sealed record HandBack : Interruption;
    public sealed record EndVoice : Interruption;
    public sealed record ContextCheck : Interruption;

    Interruption() { }

    /// The Mac sources call this type Effect. A C# type cannot share a name with the
    /// Effect property beside it, so the type carries the longer name.
    public sealed record EffectSet(
        bool CancelActiveWorker,
        bool CancelAllWorkers,
        bool StopVoice,
        bool SilenceReply,
        bool DismissPendingApproval,
        bool PreserveOverlays,
        bool LeaveFieldAvailable,
        bool UndoesHostActions,
        bool Durable,
        string FieldLabel);

    public EffectSet Effect => this switch
    {
        StopTask => new(
            CancelActiveWorker: true,
            CancelAllWorkers: false,
            StopVoice: false,
            SilenceReply: true,
            DismissPendingApproval: true,
            PreserveOverlays: true,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: true,
            FieldLabel: "Control computer"),
        StopAll => new(
            CancelActiveWorker: true,
            CancelAllWorkers: true,
            StopVoice: false,
            SilenceReply: true,
            DismissPendingApproval: true,
            PreserveOverlays: true,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: true,
            FieldLabel: "Control computer"),
        EmergencyStop => new(
            CancelActiveWorker: true,
            CancelAllWorkers: true,
            StopVoice: true,
            SilenceReply: true,
            DismissPendingApproval: true,
            PreserveOverlays: false,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: true,
            FieldLabel: "Control computer"),
        Pause => new(
            CancelActiveWorker: false,
            CancelAllWorkers: false,
            StopVoice: false,
            SilenceReply: true,
            DismissPendingApproval: false,
            PreserveOverlays: true,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: false,
            FieldLabel: "Paused"),
        HandBack => new(
            CancelActiveWorker: false,
            CancelAllWorkers: false,
            StopVoice: false,
            SilenceReply: false,
            DismissPendingApproval: false,
            PreserveOverlays: true,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: false,
            FieldLabel: "Control computer"),
        EndVoice => new(
            CancelActiveWorker: false,
            CancelAllWorkers: false,
            StopVoice: true,
            SilenceReply: true,
            DismissPendingApproval: false,
            PreserveOverlays: true,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: true,
            FieldLabel: "Control computer"),
        _ => new(
            CancelActiveWorker: false,
            CancelAllWorkers: false,
            StopVoice: false,
            SilenceReply: false,
            DismissPendingApproval: false,
            PreserveOverlays: true,
            LeaveFieldAvailable: true,
            UndoesHostActions: false,
            Durable: false,
            FieldLabel: "Control computer")
    };

    public static Interruption? Parse(string input)
    {
        string trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0) return null;

        string stripped = StripLeadingAddress(trimmed);
        string normalized = Normalize(stripped);
        if (normalized.Length == 0) return null;

        if (MatchesContextCheck(normalized)) return new ContextCheck();
        if (MatchesEmergencyStop(normalized)) return new EmergencyStop();
        if (MatchesEndVoice(normalized)) return new EndVoice();
        if (MatchesStopAll(normalized)) return new StopAll();
        if (MatchesHandBack(normalized)) return new HandBack();
        if (MatchesPause(normalized)) return new Pause();

        if (MatchStopTask(stripped, normalized) is string target)
            return new StopTask(target.Length == 0 ? null : target);

        return null;
    }

    const RegexOptions Plain = RegexOptions.CultureInvariant;

    static readonly Regex leadingAddress = new(
        @"^(?:hey|ok|okay|yo|please|uh|um)[,.\s]+(?:(?:" + AppName.Pattern + @"|skydive)[,.\s]+)?|^(?:" + AppName.Pattern + @"|skydive)[,.\s]+",
        Plain | RegexOptions.IgnoreCase);

    static string StripLeadingAddress(string text)
    {
        string current = text;
        while (leadingAddress.Match(current) is { Success: true } match)
        {
            string next = current[(match.Index + match.Length)..].Trim();
            if (next == current) break;
            current = next;
        }
        return current;
    }

    static readonly Regex unwanted = new(@"[^a-z0-9'\s]", Plain);
    static readonly Regex spaces = new(@"\s+", Plain);

    static string Normalize(string text)
    {
        string lowered = text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');
        string cleaned = unwanted.Replace(lowered, " ");
        return string.Join(" ", spaces.Split(cleaned).Where(word => word.Length > 0));
    }

    static readonly HashSet<string> contextChecks = new(StringComparer.Ordinal)
    {
        "did you know what we were just talking about",
        "do you know what we were just talking about",
        "do you remember what we were just talking about",
        "do you remember what we were talking about",
        "what were we just talking about",
        "what were we talking about",
        "do you remember what we were doing",
        "what were we just doing",
        "did you lose context",
        "did you miss the context"
    };
    static readonly Regex contextCheckPattern = new(
        @"^(?:do|did) you (?:know|remember) what we were (?:just )?(?:talking about|working on|doing)$", Plain);

    static bool MatchesContextCheck(string text) =>
        contextChecks.Contains(text) || contextCheckPattern.IsMatch(text);

    static readonly HashSet<string> emergencyStops = new(StringComparer.Ordinal)
    {
        "emergency stop",
        "kill all",
        "hard stop"
    };

    static bool MatchesEmergencyStop(string text) => emergencyStops.Contains(text);

    static readonly HashSet<string> endVoices = new(StringComparer.Ordinal)
    {
        "hang up",
        "hang up now",
        "end the call",
        "end call",
        "end voice",
        "end voice mode",
        "stop listening",
        "turn off mic",
        "turn off microphone",
        "turn off the mic",
        "turn off the microphone",
        "mute mic",
        "mute microphone",
        "disconnect",
        "disconnect voice",
        "disconnect now",
        "can we hang up",
        "can we hang up and end the call",
        "could we hang up and end the call",
        "let's hang up",
        "lets hang up",
        "let's hang up and end the call",
        "lets hang up and end the call",
        "please hang up",
        "hang up and end the call"
    };
    static readonly Regex endVoicePattern = new(
        @"^(?:(?:can|could|shall) (?:we|you) |let'?s |please )?(?:hang up(?: and end (?:the )?call)?|end (?:the )?(?:call|voice(?: mode| session)?)|stop listening|disconnect(?: voice)?)(?: please| now)?$",
        Plain);

    static bool MatchesEndVoice(string text) => endVoices.Contains(text) || endVoicePattern.IsMatch(text);

    static readonly HashSet<string> stopAlls = new(StringComparer.Ordinal)
    {
        "stop all",
        "stop everything",
        "cancel all",
        "cancel everything",
        "abort all",
        "abort everything",
        "stop all tasks",
        "cancel all tasks"
    };

    static bool MatchesStopAll(string text) => stopAlls.Contains(text);

    static readonly HashSet<string> handBacks = new(StringComparer.Ordinal)
    {
        "hand back",
        "hand control back",
        "hand back control",
        "give me control",
        "give me back control",
        "give control back",
        "i'll take over",
        "ill take over",
        "i will take over",
        "let me take over",
        "take over",
        "my turn",
        "i got it",
        "i've got it",
        "ive got it",
        "i'll drive",
        "i will drive",
        "let me drive"
    };

    static bool MatchesHandBack(string text) => handBacks.Contains(text);

    static readonly HashSet<string> pauses = new(StringComparer.Ordinal)
    {
        "pause",
        "pause task",
        "pause working",
        "pause for a second",
        "pause for a sec",
        "hold on",
        "hold on a second",
        "hold on a sec",
        "wait",
        "wait a second",
        "wait a sec",
        "wait a moment",
        "one second",
        "one sec",
        "freeze"
    };

    static bool MatchesPause(string text) => pauses.Contains(text);

    static readonly HashSet<string> bareStops = new(StringComparer.Ordinal)
    {
        "stop",
        "stop it",
        "stop that",
        "stop now",
        "stop please",
        "stop working",
        "stop the task",
        "stop task",
        "stop this",
        "cancel",
        "cancel it",
        "cancel that",
        "cancel task",
        "cancel the task",
        "abort",
        "abort task",
        "abort the task",
        "never mind",
        "nevermind"
    };

    // Reject host-domain media and calendar commands so "stop the music" or "cancel the meeting"
    // continue to route to their normal handlers.
    static readonly string[] excludedTargets =
    {
        "music", "song", "track", "playlist", "video", "movie", "playback", "audio",
        "timer", "alarm", "meeting", "event", "appointment", "calendar", "recording",
        "download", "export"
    };

    // Targeted task stops like "stop drawing in Excalidraw" or "stop editing".
    static readonly string[] actionPrefixes =
    {
        "drawing", "painting", "typing", "clicking", "scrolling", "editing",
        "moving", "playing", "running", "searching", "writing", "working"
    };

    static readonly Regex stopPrefix = new(
        @"^(?:please\s+)?(?:stop|cancel|abort)\s+(.+?)(?:\s+please|\s+now)?[.!?]*$",
        Plain | RegexOptions.IgnoreCase);

    /// Empty text means a stop with no target. Null means this is not a stop.
    static string? MatchStopTask(string original, string normalized)
    {
        if (bareStops.Contains(normalized)) return "";

        var match = stopPrefix.Match(original);
        if (!match.Success) return null;

        string rawTarget = match.Groups[1].Value.Trim();
        string normTarget = Normalize(rawTarget);
        if (normTarget.Length == 0) return "";

        string[] tokens = normTarget.Split(' ');
        if (excludedTargets.Contains(tokens[0])) return null;
        if (tokens.Length >= 2 && tokens[0] is "the" or "my" or "this" && excludedTargets.Contains(tokens[1]))
            return null;

        return actionPrefixes.Contains(tokens[0]) ? rawTarget : null;
    }
}

/// Decides what one press of Escape means in the bar, and turns two quick presses
/// into an emergency stop.
sealed record EscapeKeyHandler
{
    public sealed record Context(
        bool Compact,
        bool HasCaretFocus = false,
        bool DraftIsEmpty = true,
        bool HasActiveTask = false,
        bool IsListening = false);

    public abstract record Decision
    {
        public sealed record ClearDraft(string Hint) : Decision;
        public sealed record FoldField : Decision;
        public sealed record StopActive : Decision;
        public sealed record EmergencyStop : Decision;
        public sealed record HideOverlay : Decision;
        Decision() { }
    }

    public double DoubleTapWindow { get; }
    public double? LastEscapeTimestamp { get; private set; }

    public EscapeKeyHandler(double doubleTapWindow = 1.0)
    {
        DoubleTapWindow = Math.Max(0.1, doubleTapWindow);
    }

    public void Reset()
    {
        LastEscapeTimestamp = null;
    }

    public Decision HandleEscape(double now, Context context)
    {
        if (LastEscapeTimestamp is double previous && now >= previous && now - previous <= DoubleTapWindow)
        {
            LastEscapeTimestamp = null;
            return new Decision.EmergencyStop();
        }
        LastEscapeTimestamp = now;

        if (!context.Compact)
        {
            if (context.HasCaretFocus && !context.DraftIsEmpty)
            {
                string hint = context.HasActiveTask
                    ? "Draft cleared. Press Esc again within 1s or click Stop to cancel active work."
                    : "";
                return new Decision.ClearDraft(hint);
            }
            return new Decision.FoldField();
        }

        if (context.HasActiveTask || context.IsListening) return new Decision.StopActive();

        return new Decision.HideOverlay();
    }
}

/// Tracks who is driving the desktop: the assistant, the person for a moment, or the
/// person until a new task begins.
sealed class HumanTakeoverTracker
{
    public enum UserInputKind
    {
        PointerMove,
        KeyPress,
        AppSwitch
    }

    public abstract record ControlOwner
    {
        public sealed record Assistant : ControlOwner;
        public sealed record UserTemporary(double Until, UserInputKind LastInput) : ControlOwner;
        public sealed record UserDurable : ControlOwner;
        ControlOwner() { }
    }

    public double Cooldown { get; }
    public ControlOwner Owner { get; private set; } = new ControlOwner.Assistant();
    public int TakeoverCount { get; private set; }

    public HumanTakeoverTracker(double cooldown = 1.5)
    {
        Cooldown = Math.Max(0.05, cooldown);
    }

    public void RecordUserInput(UserInputKind kind, double now)
    {
        if (Owner is ControlOwner.UserDurable) return;
        TakeoverCount += 1;
        Owner = new ControlOwner.UserTemporary(now + Cooldown, kind);
    }

    public void RecordExplicitStop()
    {
        Owner = new ControlOwner.UserDurable();
    }

    public void BeginNewTask()
    {
        Owner = new ControlOwner.Assistant();
    }

    public ControlOwner Evaluate(double now)
    {
        if (Owner is ControlOwner.UserTemporary temporary && now >= temporary.Until)
            Owner = new ControlOwner.Assistant();
        return Owner;
    }

    public bool CanAssistantAct(double now) => Evaluate(now) is ControlOwner.Assistant;
}

readonly record struct OperationToken(Guid WorkerID, ulong Generation, ulong GlobalEpoch, Guid TaskID);

enum InvalidationReason
{
    Stopped,
    Cancelled,
    Superseded,
    TimedOut,
    Disconnected,
    EmergencyStop
}

/// Raised in place of a result that arrived after its operation was invalidated.
sealed class StaleResultError : Exception, IEquatable<StaleResultError>
{
    public OperationToken Token { get; }
    public InvalidationReason Reason { get; }

    public StaleResultError(OperationToken token, InvalidationReason reason)
        : base($"Ignored late result for invalidated operation ({RawValue(reason)}).")
    {
        Token = token;
        Reason = reason;
    }

    /// The reason as the Mac sources spell it: stopped, timedOut, emergencyStop.
    public static string RawValue(InvalidationReason reason)
    {
        string name = reason.ToString();
        return char.ToLower(name[0], CultureInfo.InvariantCulture) + name[1..];
    }

    public bool Equals(StaleResultError? other) => other != null && Token == other.Token && Reason == other.Reason;
    public override bool Equals(object? other) => Equals(other as StaleResultError);
    public override int GetHashCode() => HashCode.Combine(Token, Reason);
}

/// Either the value of an operation that is still current or the reason it was dropped.
readonly record struct OperationResult<T>(bool IsSuccess, T? Value, StaleResultError? Error)
{
    public static OperationResult<T> Success(T value) => new(true, value, null);
    public static OperationResult<T> Failure(StaleResultError error) => new(false, default, error);

    /// The accepted value. Throws the stale result error otherwise.
    public T Get() => IsSuccess ? Value! : throw Error!;
}

/// Hands out a token for each model request and refuses results whose token was
/// invalidated by Stop, Stop All, a timeout or a newer request.
sealed class OperationGuard
{
    readonly Dictionary<Guid, ulong> workerGenerations = new();
    readonly Dictionary<Guid, InvalidationReason> workerReasons = new();
    ulong globalEpoch;
    InvalidationReason globalReason = InvalidationReason.Stopped;
    public int DiscardedLateResultCount { get; private set; }

    public OperationToken Begin(Guid workerID)
    {
        ulong next = workerGenerations.GetValueOrDefault(workerID) + 1;
        workerGenerations[workerID] = next;
        workerReasons.Remove(workerID);
        return new OperationToken(workerID, next, globalEpoch, Guid.NewGuid());
    }

    public void Invalidate(Guid workerID, InvalidationReason reason)
    {
        workerGenerations[workerID] = workerGenerations.GetValueOrDefault(workerID) + 1;
        workerReasons[workerID] = reason;
    }

    public void InvalidateAll(InvalidationReason reason)
    {
        globalEpoch += 1;
        globalReason = reason;
        foreach (var workerID in workerGenerations.Keys.ToList())
        {
            workerGenerations[workerID] += 1;
            workerReasons[workerID] = reason;
        }
    }

    public bool IsCurrent(OperationToken token) =>
        token.GlobalEpoch == globalEpoch &&
        workerGenerations.TryGetValue(token.WorkerID, out ulong generation) && generation == token.Generation;

    public OperationResult<T> Accept<T>(T value, OperationToken token)
    {
        if (!IsCurrent(token))
        {
            DiscardedLateResultCount += 1;
            var reason = workerReasons.TryGetValue(token.WorkerID, out var known) ? known : globalReason;
            return OperationResult<T>.Failure(new StaleResultError(token, reason));
        }
        return OperationResult<T>.Success(value);
    }
}

/// One Escape key transition seen anywhere on the desktop.
/// Time is in seconds on any steady clock. Modified means Ctrl, Alt, Shift or the
/// Windows key was held. FromDoomsMagic marks a key Doom's Magic typed itself.
readonly record struct EscapeKeyEvent(double Time, bool IsDown, bool Modified = false, bool FromDoomsMagic = false);

/// Where Escape presses come from. The Windows app answers with an observe-only
/// keyboard hook. Tests answer from a script.
interface IEscapeKeySource
{
    event Action<EscapeKeyEvent>? Key;
}

/// Raises Triggered when the person taps Escape twice in quick succession, whichever
/// window has focus. Holding the key, shortcuts that include Escape and keys typed by
/// Doom's Magic itself never count.
sealed class EmergencyEscape : IDisposable
{
    readonly IEscapeKeySource source;
    readonly EscapeKeyHandler handler;
    bool held;
    double lastDown;
    bool started;

    // Key repeat starts within a second of the press. A longer silence while the key
    // counts as held means its release was never seen, for example behind the lock screen.
    const double MissedRelease = 1.5;

    public double DoubleTapWindow => handler.DoubleTapWindow;
    public int TriggerCount { get; private set; }
    public event Action? Triggered;

    public EmergencyEscape(IEscapeKeySource source, double doubleTapWindow = 1.0)
    {
        this.source = source;
        handler = new EscapeKeyHandler(doubleTapWindow);
    }

    public void Start()
    {
        if (started) return;
        started = true;
        source.Key += Observe;
    }

    public void Dispose()
    {
        if (started) source.Key -= Observe;
        started = false;
        held = false;
        handler.Reset();
    }

    void Observe(EscapeKeyEvent key)
    {
        if (key.FromDoomsMagic) return;
        if (!key.IsDown) { held = false; return; }
        bool repeat = held && key.Time >= lastDown && key.Time - lastDown < MissedRelease;
        lastDown = key.Time;
        if (repeat) return;
        held = true;
        if (key.Modified) { handler.Reset(); return; }
        if (handler.HandleEscape(key.Time, new EscapeKeyHandler.Context(Compact: true)) is EscapeKeyHandler.Decision.EmergencyStop)
        {
            TriggerCount += 1;
            Triggered?.Invoke();
        }
    }
}
