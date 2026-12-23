using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

sealed record TriggerTargetContext(
    string? AppName = null,
    string? BundleIdentifier = null,
    string? WindowTitle = null,
    string? DocumentIdentifier = null)
{
    [JsonIgnore]
    public bool IsEmpty => AppName == null && BundleIdentifier == null && WindowTitle == null && DocumentIdentifier == null;

    public bool Matches(TriggerTargetContext active)
    {
        if (AppName != null && !Equal(AppName, active.AppName)) return false;
        if (BundleIdentifier != null && !Equal(BundleIdentifier, active.BundleIdentifier)) return false;
        if (WindowTitle != null && !Equal(WindowTitle, active.WindowTitle)) return false;
        if (DocumentIdentifier != null && !Equal(DocumentIdentifier, active.DocumentIdentifier)) return false;
        return true;
    }

    static bool Equal(string expected, string? actual) =>
        actual != null && expected.Trim().ToLowerInvariant() == actual.Trim().ToLowerInvariant();
}

sealed record VisualStateEvent(string State, double Confidence, SignalCertainty Certainty, double Timestamp)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? Subject { get; init; }
    public string? SourceApp { get; init; }
    public string? UncertaintyNote { get; init; }
}

abstract record TriggerSignal
{
    public sealed record Audio(AudioTriggerEvent Event) : TriggerSignal
    {
        public override Guid Id => Event.Id;
        public override double Timestamp => Event.Timestamp;
        public override SignalCertainty Certainty => Event.Certainty;
        public override string? UncertaintyNote => Event.UncertaintyNote;
    }

    public sealed record Visual(VisualStateEvent Event) : TriggerSignal
    {
        public override Guid Id => Event.Id;
        public override double Timestamp => Event.Timestamp;
        public override SignalCertainty Certainty => Event.Certainty;
        public override string? UncertaintyNote => Event.UncertaintyNote;
    }

    public sealed record GameWinner : TriggerSignal
    {
        public Guid EventID { get; }
        public string Winner { get; }
        public string Move { get; }
        public override Guid Id => EventID;
        public override double Timestamp { get; }
        public override SignalCertainty Certainty { get; }
        public override string? UncertaintyNote { get; }

        public GameWinner(Guid eventID, string winner, string move, SignalCertainty certainty, double timestamp, string? uncertaintyNote)
        {
            EventID = eventID;
            Winner = winner;
            Move = move;
            Certainty = certainty;
            Timestamp = timestamp;
            UncertaintyNote = uncertaintyNote;
        }
    }

    public abstract Guid Id { get; }
    public abstract double Timestamp { get; }
    public abstract SignalCertainty Certainty { get; }
    public abstract string? UncertaintyNote { get; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Audio), "audio")]
[JsonDerivedType(typeof(VisualState), "visualState")]
[JsonDerivedType(typeof(GameWinner), "gameWinner")]
abstract record EventCondition
{
    public sealed record Audio(AudioCueKind Cue, SignalCertainty MinimumCertainty = SignalCertainty.Moderate) : EventCondition;
    public sealed record VisualState(string? Subject, string State, SignalCertainty MinimumCertainty = SignalCertainty.Moderate) : EventCondition;
    public sealed record GameWinner(string Player, SignalCertainty MinimumCertainty = SignalCertainty.Moderate) : EventCondition;

    public abstract SignalCertainty MinimumCertainty { get; init; }

    public bool MatchesKind(TriggerSignal signal)
    {
        switch (this, signal)
        {
            case (Audio expected, TriggerSignal.Audio heard):
                return expected.Cue == heard.Event.Cue;
            case (VisualState expected, TriggerSignal.Visual seen):
                if (Normalized(expected.State) != Normalized(seen.Event.State)) return false;
                if (expected.Subject == null) return true;
                return seen.Event.Subject != null && Normalized(expected.Subject) == Normalized(seen.Event.Subject);
            case (GameWinner expected, TriggerSignal.GameWinner won):
                return Normalized(expected.Player) == Normalized(won.Winner);
            default:
                return false;
        }
    }

    static string Normalized(string text) => text.Trim().ToLowerInvariant();
}

static class ConsequentialActionClassifier
{
    static readonly string[] consequentialPatterns =
    {
        @"\bsend\b",
        @"\bhit\s+send\b",
        @"\bsubmit\b",
        @"\bdelete\b",
        @"\bremove\b",
        @"\berase\b",
        @"\btrash\b",
        @"\bpurchase\b",
        @"\bbuy\b",
        @"\bpay\b",
        @"\bcheckout\b",
        @"\border\b",
        @"\bpost\b",
        @"\bpublish\b",
        @"\btweet\b",
        @"\btransfer\b",
        @"\bwire\b",
        @"\bmerge\b",
        @"\bdeploy\b",
        @"\bshare\s+publicly\b"
    };

    public static bool RequiresReview(string action)
    {
        string lower = action.Trim().ToLowerInvariant();
        if (lower.Length == 0) return false;
        return consequentialPatterns.Any(pattern => Regex.IsMatch(lower, pattern));
    }
}

sealed record SignalTrigger(EventCondition Condition, string Action)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public bool Enabled { get; init; } = true;
    public bool OneShot { get; init; }
    public double Cooldown { get; init; } = 0.8;
    public TriggerTargetContext? ExpectedTarget { get; init; }
    public bool? RequiresReviewOverride { get; init; }

    [JsonIgnore]
    public bool RequiresReview => RequiresReviewOverride ?? ConsequentialActionClassifier.RequiresReview(Action);

    public static SignalTrigger? From(Rule rule, TriggerTargetContext? expectedTarget = null)
    {
        if (rule.Trigger is not RuleTrigger.Sound sound) return null;
        return new SignalTrigger(new EventCondition.Audio(AudioCueKind.From(sound.Cue), SignalCertainty.Moderate), rule.Task)
        {
            Id = rule.Id,
            Enabled = rule.Enabled,
            ExpectedTarget = expectedTarget
        };
    }
}

abstract record TriggerRejectionReason
{
    public sealed record DuplicateEvent(Guid Id) : TriggerRejectionReason;
    public sealed record Suppressed(string Reason) : TriggerRejectionReason;
    public sealed record NoMatchingTrigger : TriggerRejectionReason;
    public sealed record TriggerPaused(Guid Id) : TriggerRejectionReason;
    public sealed record InsufficientCertainty(SignalCertainty Actual, SignalCertainty Required, string? Note) : TriggerRejectionReason;
    public sealed record CooldownActive(double Remaining) : TriggerRejectionReason;
    public sealed record TargetChanged(TriggerTargetContext Expected, TriggerTargetContext Actual) : TriggerRejectionReason;
    public sealed record Cancelled : TriggerRejectionReason;
}

sealed record TriggerTrace(Guid Id, double TransientTimestamp, SignalCertainty Certainty)
{
    public Guid? TriggerID { get; init; }
    public double? MarkerTimestamp { get; init; }
    public bool ReviewRequired { get; init; }
    public bool? ReviewApproved { get; init; }
    public double? DispatchedTimestamp { get; init; }
    public string? ObservedOutcome { get; init; }
    public bool SentFeedbackObserved { get; init; }
    public string? UncertaintyNote { get; init; }
}

abstract record TriggerDispatchDecision
{
    public sealed record Fire(SignalTrigger Trigger, TriggerSignal Signal, bool RequiresReview, TriggerTrace Trace) : TriggerDispatchDecision;
    public sealed record Rejected(TriggerRejectionReason Reason, TriggerTrace Trace) : TriggerDispatchDecision;
}

sealed class EventTriggerEngine
{
    readonly List<SignalTrigger> triggers = new();
    readonly List<TriggerTrace> traces = new();
    readonly HashSet<Guid> consumedEventIDs = new();
    readonly Dictionary<Guid, double> lastFiredByTrigger = new();
    readonly Dictionary<Guid, (SignalTrigger Trigger, TriggerSignal Signal)> pendingReview = new();

    public IReadOnlyList<SignalTrigger> Triggers => triggers;
    public IReadOnlyList<TriggerTrace> Traces => traces;
    public bool IsSuppressed { get; private set; }
    public string? SuppressionReason { get; private set; }

    public HashSet<Guid> PendingReviewIDs => new(pendingReview.Keys);

    public void Register(SignalTrigger trigger)
    {
        int index = triggers.FindIndex(item => item.Id == trigger.Id);
        if (index >= 0) triggers[index] = trigger;
        else triggers.Add(trigger);
    }

    public void Sync(IEnumerable<Rule> rules)
    {
        var ruleTriggers = rules.Select(rule => SignalTrigger.From(rule)).OfType<SignalTrigger>().ToList();
        var ruleIDs = ruleTriggers.Select(item => item.Id).ToHashSet();
        triggers.RemoveAll(item => !ruleIDs.Contains(item.Id));
        foreach (var item in ruleTriggers) Register(item);
    }

    public void Pause(Guid id)
    {
        int index = triggers.FindIndex(item => item.Id == id);
        if (index >= 0) triggers[index] = triggers[index] with { Enabled = false };
    }

    public void Resume(Guid id)
    {
        int index = triggers.FindIndex(item => item.Id == id);
        if (index >= 0) triggers[index] = triggers[index] with { Enabled = true };
    }

    public void Remove(Guid id)
    {
        triggers.RemoveAll(item => item.Id == id);
        lastFiredByTrigger.Remove(id);
        foreach (var signalID in pendingReview.Where(item => item.Value.Trigger.Id == id).Select(item => item.Key).ToList())
        {
            pendingReview.Remove(signalID);
            UpdateTrace(signalID, trace => trace with
            {
                ReviewApproved = false,
                ObservedOutcome = "cancelled: trigger removed"
            });
        }
    }

    public void SetSuppressed(bool value, string? reason = null)
    {
        IsSuppressed = value;
        SuppressionReason = value ? reason ?? "suppressed" : null;
    }

    public void CancelPending()
    {
        var ids = pendingReview.Keys.ToList();
        pendingReview.Clear();
        foreach (var signalID in ids)
        {
            UpdateTrace(signalID, trace => trace with
            {
                ReviewApproved = false,
                ObservedOutcome = "cancelled before commitment"
            });
        }
    }

    public TriggerDispatchDecision Evaluate(
        TriggerSignal signal,
        TriggerTargetContext? activeTarget = null,
        double? now = null)
    {
        var active = activeTarget ?? new TriggerTargetContext();
        double markerTime = now ?? signal.Timestamp;
        var trace = new TriggerTrace(signal.Id, signal.Timestamp, signal.Certainty)
        {
            MarkerTimestamp = markerTime,
            UncertaintyNote = signal.UncertaintyNote
        };

        TriggerDispatchDecision Reject(TriggerRejectionReason reason, string outcome)
        {
            trace = trace with { ObservedOutcome = outcome };
            traces.Add(trace);
            return new TriggerDispatchDecision.Rejected(reason, trace);
        }

        if (consumedEventIDs.Contains(signal.Id))
            return Reject(new TriggerRejectionReason.DuplicateEvent(signal.Id), "ignored duplicate event");

        if (IsSuppressed)
        {
            string reason = SuppressionReason ?? "monitoring suppressed";
            return Reject(new TriggerRejectionReason.Suppressed(reason), $"suppressed: {reason}");
        }

        var candidates = triggers.Where(item => item.Condition.MatchesKind(signal)).ToList();
        if (candidates.Count == 0)
            return Reject(new TriggerRejectionReason.NoMatchingTrigger(), "no matching trigger");

        int triggerIndex = triggers.FindIndex(item => item.Enabled && item.Condition.MatchesKind(signal));
        if (triggerIndex < 0)
        {
            var pausedID = candidates[0].Id;
            trace = trace with { TriggerID = pausedID };
            return Reject(new TriggerRejectionReason.TriggerPaused(pausedID), "trigger paused");
        }

        var trigger = triggers[triggerIndex];
        trace = trace with { TriggerID = trigger.Id };

        if (signal.Certainty < trigger.Condition.MinimumCertainty)
        {
            return Reject(
                new TriggerRejectionReason.InsufficientCertainty(signal.Certainty, trigger.Condition.MinimumCertainty, signal.UncertaintyNote),
                "below required certainty");
        }

        if (trigger.ExpectedTarget is { IsEmpty: false } expected && !expected.Matches(active))
            return Reject(new TriggerRejectionReason.TargetChanged(expected, active), "rejected: active target changed");

        if (lastFiredByTrigger.TryGetValue(trigger.Id, out double lastTime))
        {
            double elapsed = markerTime - lastTime;
            if (elapsed < trigger.Cooldown)
            {
                double remaining = Math.Max(0, trigger.Cooldown - elapsed);
                return Reject(new TriggerRejectionReason.CooldownActive(remaining), "rejected: cooldown active");
            }
        }

        // One authorized event fires at most once.
        consumedEventIDs.Add(signal.Id);
        lastFiredByTrigger[trigger.Id] = markerTime;
        if (trigger.OneShot) triggers[triggerIndex] = trigger with { Enabled = false };

        bool needsReview = trigger.RequiresReview;
        if (needsReview)
        {
            pendingReview[signal.Id] = (trigger, signal);
            trace = trace with
            {
                ReviewRequired = true,
                ObservedOutcome = "stopped before commitment; awaiting user review"
            };
        }
        else
        {
            trace = trace with
            {
                DispatchedTimestamp = markerTime,
                ObservedOutcome = "dispatched harmless action"
            };
        }
        traces.Add(trace);
        return new TriggerDispatchDecision.Fire(trigger, signal, needsReview, trace);
    }

    public TriggerDispatchDecision ApprovePending(Guid signalID, double time, TriggerTargetContext? activeTarget = null)
    {
        var active = activeTarget ?? new TriggerTargetContext();
        if (!pendingReview.Remove(signalID, out var item))
        {
            var trace = new TriggerTrace(signalID, time, SignalCertainty.Uncertain)
            {
                MarkerTimestamp = time,
                ObservedOutcome = "approval rejected: already consumed or cancelled"
            };
            traces.Add(trace);
            return new TriggerDispatchDecision.Rejected(new TriggerRejectionReason.DuplicateEvent(signalID), trace);
        }

        if (item.Trigger.ExpectedTarget is { IsEmpty: false } expected && !expected.Matches(active))
        {
            UpdateTrace(signalID, trace => trace with
            {
                ReviewApproved = false,
                ObservedOutcome = "approval aborted: active target changed"
            });
            var aborted = traces.LastOrDefault(trace => trace.Id == signalID) ??
                new TriggerTrace(signalID, item.Signal.Timestamp, item.Signal.Certainty)
                {
                    TriggerID = item.Trigger.Id,
                    MarkerTimestamp = time,
                    ReviewRequired = true,
                    ReviewApproved = false,
                    ObservedOutcome = "approval aborted: active target changed"
                };
            return new TriggerDispatchDecision.Rejected(new TriggerRejectionReason.TargetChanged(expected, active), aborted);
        }

        UpdateTrace(signalID, trace => trace with
        {
            ReviewApproved = true,
            DispatchedTimestamp = time,
            ObservedOutcome = "approved by user for single execution"
        });
        var updated = traces.LastOrDefault(trace => trace.Id == signalID) ??
            new TriggerTrace(signalID, item.Signal.Timestamp, item.Signal.Certainty)
            {
                TriggerID = item.Trigger.Id,
                MarkerTimestamp = time,
                ReviewRequired = true,
                ReviewApproved = true,
                DispatchedTimestamp = time,
                ObservedOutcome = "approved by user for single execution"
            };
        return new TriggerDispatchDecision.Fire(item.Trigger, item.Signal, false, updated);
    }

    public void DenyPending(Guid signalID, double time)
    {
        pendingReview.Remove(signalID);
        UpdateTrace(signalID, trace => trace with
        {
            ReviewApproved = false,
            ObservedOutcome = $"denied by user at {time.ToString("F3", CultureInfo.InvariantCulture)}s"
        });
    }

    public void RecordOutcome(Guid signalID, string outcome, bool sentFeedbackObserved = false)
    {
        UpdateTrace(signalID, trace => trace with
        {
            ObservedOutcome = outcome,
            SentFeedbackObserved = sentFeedbackObserved
        });
    }

    void UpdateTrace(Guid signalID, Func<TriggerTrace, TriggerTrace> mutate)
    {
        int index = traces.FindLastIndex(trace => trace.Id == signalID);
        if (index >= 0) traces[index] = mutate(traces[index]);
    }
}
