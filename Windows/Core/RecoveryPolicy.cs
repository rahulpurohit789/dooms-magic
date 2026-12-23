using System.Net;
using System.Net.Sockets;

namespace DoomsMagic;

// Connection loss and stalled feedback

enum ConnectionPlacement
{
    None,
    SecondaryRowBelowTask,
    ReplacesPrimaryField
}

abstract record ConnectionState
{
    public sealed record Connected : ConnectionState;
    public sealed record Slow(double Since, double Elapsed, string TaskLabel) : ConnectionState;
    public sealed record Reconnecting(int Attempt, double Since, double Elapsed) : ConnectionState;
    public sealed record Offline(string Reason, double Since) : ConnectionState;
    ConnectionState() { }
}

sealed record ConnectionFeedback(
    ConnectionState State,
    ConnectionPlacement Placement,
    string PrimaryLabel,
    string? SecondaryAlert,
    bool StopControlVisible,
    bool Stalled,
    bool RequiresHostStateInspection);

sealed record LocalStopOutcome(
    bool StoppedLocally,
    bool WasOffline,
    bool RemoteCancellationUnverified,
    string FieldLabel);

/// Turns the time since the last sign of life from a request into what the bar shows:
/// nothing, a slow connection row, Reconnecting… or Offline.
sealed class ConnectionMonitor
{
    public double SlowThreshold { get; }
    public double StallTimeout { get; }

    public ConnectionState State { get; private set; } = new ConnectionState.Connected();
    public string ActiveTaskLabel { get; private set; } = "";
    double? requestStartedAt;
    double? lastActivityAt;
    /// When the provider last answered, if it has.
    public double? LastActivityAt => lastActivityAt;
    bool hadInterruptionSinceStart;

    public ConnectionMonitor(double slowThreshold = 4.0, double stallTimeout = 20.0)
    {
        SlowThreshold = Math.Max(0.1, slowThreshold);
        StallTimeout = Math.Max(SlowThreshold, stallTimeout);
    }

    public ConnectionFeedback BeginRequest(string taskLabel, double now)
    {
        ActiveTaskLabel = taskLabel;
        requestStartedAt = now;
        lastActivityAt = now;
        hadInterruptionSinceStart = false;
        State = new ConnectionState.Connected();
        return Feedback(stalled: false, requiresHostInspection: false);
    }

    public ConnectionFeedback Tick(double now)
    {
        switch (State)
        {
            case ConnectionState.Connected:
            {
                if (lastActivityAt is not double last)
                    return Feedback(stalled: false, requiresHostInspection: false);
                double elapsed = Math.Max(0, now - last);
                if (elapsed >= SlowThreshold)
                {
                    hadInterruptionSinceStart = true;
                    State = new ConnectionState.Slow(last + SlowThreshold, elapsed, ActiveTaskLabel);
                    return Feedback(stalled: elapsed >= StallTimeout, requiresHostInspection: true);
                }
                return Feedback(stalled: false, requiresHostInspection: false);
            }
            case ConnectionState.Slow slow:
            {
                double elapsed = Math.Max(0, now - (lastActivityAt ?? slow.Since));
                State = slow with { Elapsed = elapsed };
                return Feedback(stalled: elapsed >= StallTimeout, requiresHostInspection: true);
            }
            case ConnectionState.Reconnecting reconnecting:
            {
                double elapsed = Math.Max(0, now - reconnecting.Since);
                State = reconnecting with { Elapsed = elapsed };
                return Feedback(stalled: elapsed >= StallTimeout, requiresHostInspection: true);
            }
            default:
                return Feedback(stalled: true, requiresHostInspection: true);
        }
    }

    public ConnectionFeedback ReportConnectionDrop(double now, int attempt = 1)
    {
        hadInterruptionSinceStart = true;
        double since = State is ConnectionState.Reconnecting existing ? existing.Since : now;
        State = new ConnectionState.Reconnecting(Math.Max(1, attempt), since, Math.Max(0, now - since));
        return Feedback(stalled: false, requiresHostInspection: true);
    }

    public ConnectionFeedback ReportOffline(string reason, double now)
    {
        hadInterruptionSinceStart = true;
        State = new ConnectionState.Offline(reason, now);
        return Feedback(stalled: true, requiresHostInspection: true);
    }

    public ConnectionFeedback ReportActivity(double now)
    {
        bool needsInspection = hadInterruptionSinceStart || State is not ConnectionState.Connected;
        lastActivityAt = now;
        State = new ConnectionState.Connected();
        return Feedback(stalled: false, requiresHostInspection: needsInspection);
    }

    public LocalStopOutcome LocalStop(double now)
    {
        bool offline = State is ConnectionState.Offline or ConnectionState.Reconnecting;
        ActiveTaskLabel = "";
        requestStartedAt = null;
        lastActivityAt = now;
        hadInterruptionSinceStart = false;
        if (!offline) State = new ConnectionState.Connected();
        return new LocalStopOutcome(
            StoppedLocally: true,
            WasOffline: offline,
            RemoteCancellationUnverified: offline,
            FieldLabel: "Control computer");
    }

    ConnectionFeedback Feedback(bool stalled, bool requiresHostInspection) => State switch
    {
        ConnectionState.Slow slow => new(
            State,
            ConnectionPlacement.SecondaryRowBelowTask,
            PrimaryLabel: slow.TaskLabel,
            SecondaryAlert: "Slow connection",
            StopControlVisible: true,
            Stalled: stalled,
            RequiresHostStateInspection: requiresHostInspection),
        ConnectionState.Reconnecting => new(
            State,
            ConnectionPlacement.ReplacesPrimaryField,
            PrimaryLabel: "Reconnecting…",
            SecondaryAlert: null,
            StopControlVisible: true,
            Stalled: stalled,
            RequiresHostStateInspection: requiresHostInspection),
        ConnectionState.Offline offline => new(
            State,
            ConnectionPlacement.ReplacesPrimaryField,
            PrimaryLabel: offline.Reason.Length == 0 ? "Offline" : $"Offline · {offline.Reason}",
            SecondaryAlert: null,
            StopControlVisible: true,
            Stalled: stalled,
            RequiresHostStateInspection: requiresHostInspection),
        _ => new(
            State,
            ConnectionPlacement.None,
            PrimaryLabel: ActiveTaskLabel,
            SecondaryAlert: null,
            StopControlVisible: ActiveTaskLabel.Length != 0,
            Stalled: stalled,
            RequiresHostStateInspection: requiresHostInspection)
    };
}

/// Where the system's own view of the network comes from. The Windows app answers
/// from the network change notifications. Tests answer from a script.
interface IConnectivitySource
{
    bool IsOnline { get; }
    /// Raised with the new answer whenever the system gains or loses its network.
    event Action<bool>? Changed;
}

/// Feeds the system's network changes into a ConnectionMonitor, so the bar shows Offline
/// the moment the network goes and Reconnecting… when it returns during a task.
sealed class ConnectivityWatcher : IDisposable
{
    readonly ConnectionMonitor monitor;
    readonly IConnectivitySource source;
    readonly Func<double> now;
    readonly Func<Uri?>? endpoint;
    bool started;
    double? lossAt;

    public ConnectionFeedback? Latest { get; private set; }
    /// Raised after the feedback for the bar changes.
    public event Action<ConnectionFeedback>? Changed;

    /// The endpoint is the active provider's. A model on this computer keeps answering without a network,
    /// so the system's network state is ignored for it.
    public ConnectivityWatcher(ConnectionMonitor monitor, IConnectivitySource source, Func<double> now, Func<Uri?>? endpoint = null)
    {
        this.monitor = monitor;
        this.source = source;
        this.now = now;
        this.endpoint = endpoint;
    }

    bool Local => endpoint?.Invoke() is { IsAbsoluteUri: true } url && url.IsLoopback;

    public void Start()
    {
        if (started) return;
        started = true;
        source.Changed += Apply;
        if (!source.IsOnline) Apply(false);
    }

    /// Call on a timer while a request runs, so slow and stalled connections are noticed.
    public ConnectionFeedback Tick()
    {
        // A provider that answered after the last loss was announced is still reachable, whatever the system says.
        bool answeredSince = lossAt is double loss && monitor.LastActivityAt is double last && last > loss;
        if (started && !source.IsOnline && monitor.State is not ConnectionState.Offline && !answeredSince) Apply(false);
        return Publish(monitor.Tick(now()));
    }

    public void Dispose()
    {
        if (started) source.Changed -= Apply;
        started = false;
    }

    void Apply(bool online)
    {
        if (Local) return;
        double time = now();
        if (!online)
        {
            lossAt = time;
            if (monitor.State is not ConnectionState.Offline) Publish(monitor.ReportOffline("", time));
            return;
        }
        lossAt = null;
        if (monitor.State is not ConnectionState.Offline) return;
        // The network is back. A running request still has to prove the provider answers.
        Publish(monitor.ActiveTaskLabel.Length != 0
            ? monitor.ReportConnectionDrop(time)
            : monitor.ReportActivity(time));
    }

    ConnectionFeedback Publish(ConnectionFeedback feedback)
    {
        if (feedback == Latest) return feedback;
        Latest = feedback;
        Changed?.Invoke(feedback);
        return feedback;
    }
}

// Host state inspection and duplicate-edit suppression

sealed record HostStateSnapshot(
    string? AppBundle,
    string WindowTitle,
    string ContentDigest,
    double CapturedAt);

sealed record HostEditFingerprint(
    Guid TaskID,
    string? AppBundle,
    string ActionSummary,
    string BeforeDigest,
    string? AfterDigest);

abstract record RetryHostDecision
{
    public sealed record SafeToExecute : RetryHostDecision;
    public sealed record SkipAlreadyApplied(string Reason) : RetryHostDecision;
    public sealed record InspectBeforeActing(string Reason) : RetryHostDecision;
    RetryHostDecision() { }
}

/// Remembers the edits that reached the host, so a retry after a reconnect does not
/// apply the same edit twice.
sealed class DuplicateActionGuard
{
    readonly List<HostEditFingerprint> committed = new();

    public void RecordCommitted(HostEditFingerprint fingerprint)
    {
        committed.Add(fingerprint);
        if (committed.Count > 128) committed.RemoveRange(0, committed.Count - 128);
    }

    public void Clear(Guid taskID)
    {
        committed.RemoveAll(item => item.TaskID == taskID);
    }

    public void ClearAll()
    {
        committed.Clear();
    }

    public RetryHostDecision EvaluateRetry(HostEditFingerprint candidate, HostStateSnapshot currentHost)
    {
        var prior = committed.LastOrDefault(item =>
            item.AppBundle == candidate.AppBundle &&
            item.ActionSummary == candidate.ActionSummary);
        if (prior != null)
        {
            if (prior.AfterDigest is string after && after == currentHost.ContentDigest)
                return new RetryHostDecision.SkipAlreadyApplied(
                    $"Host already reflects “{candidate.ActionSummary}”; skipping duplicate edit.");
            if (prior.BeforeDigest == candidate.BeforeDigest && currentHost.ContentDigest != candidate.BeforeDigest)
                return new RetryHostDecision.SkipAlreadyApplied(
                    $"Host changed after “{candidate.ActionSummary}” was sent; skipping duplicate edit.");
        }

        if (currentHost.AppBundle != candidate.AppBundle)
            return new RetryHostDecision.InspectBeforeActing(
                "Active host app changed before retry; inspect foreground app first.");

        if (currentHost.ContentDigest != candidate.BeforeDigest)
            return new RetryHostDecision.InspectBeforeActing(
                "Host state changed since last observation; inspect partial edits before retrying.");

        return new RetryHostDecision.SafeToExecute();
    }
}

// Reconnection and context repair

sealed record ContextCheckReply(
    string Text,
    bool IsUncertain,
    IReadOnlyList<string> PreservedTaskList,
    IReadOnlyList<string> PreservedOverlays,
    bool NeedsRestatement)
{
    public bool Equals(ContextCheckReply? other) =>
        other != null && Text == other.Text && IsUncertain == other.IsUncertain &&
        NeedsRestatement == other.NeedsRestatement &&
        PreservedTaskList.SequenceEqual(other.PreservedTaskList) &&
        PreservedOverlays.SequenceEqual(other.PreservedOverlays);
    public override int GetHashCode() => HashCode.Combine(Text, IsUncertain, NeedsRestatement, PreservedTaskList.Count);
}

sealed record StopVerification(
    bool FieldCleared,
    bool HostOperationActive,
    bool FullyStopped,
    string Summary);

/// Keeps track of whether Doom's Magic still knows what the conversation was about, and
/// says so plainly when it does not.
sealed class ContextRepairTracker
{
    public abstract record ContinuityState
    {
        public sealed record Intact : ContinuityState;

        public sealed record Uncertain(
            string Reason,
            IReadOnlyList<string> PreservedTaskList,
            IReadOnlyList<string> PreservedOverlays) : ContinuityState
        {
            public bool Equals(Uncertain? other) =>
                other != null && Reason == other.Reason &&
                PreservedTaskList.SequenceEqual(other.PreservedTaskList) &&
                PreservedOverlays.SequenceEqual(other.PreservedOverlays);
            public override int GetHashCode() => HashCode.Combine(Reason, PreservedTaskList.Count, PreservedOverlays.Count);
        }

        public sealed record Repaired(
            string SuppliedContext,
            IReadOnlyList<string> RestoredTasks,
            bool DuplicateCheckRequired) : ContinuityState
        {
            public bool Equals(Repaired? other) =>
                other != null && SuppliedContext == other.SuppliedContext &&
                DuplicateCheckRequired == other.DuplicateCheckRequired &&
                RestoredTasks.SequenceEqual(other.RestoredTasks);
            public override int GetHashCode() => HashCode.Combine(SuppliedContext, DuplicateCheckRequired, RestoredTasks.Count);
        }

        ContinuityState() { }
    }

    public const string UncertaintyPrefix = "I missed the context—I’m not sure";

    public ContinuityState State { get; private set; } = new ContinuityState.Intact();
    public IReadOnlyList<string> ActiveTaskSummaries { get; private set; } = Array.Empty<string>();
    public string? LastRecordedUncertainty { get; private set; }

    public void RecordActiveTasks(IEnumerable<string> tasks)
    {
        ActiveTaskSummaries = tasks.ToArray();
    }

    public void MarkContextLost(
        string reason,
        IEnumerable<string> visibleTaskList,
        IEnumerable<string>? visibleOverlays = null)
    {
        string[] visible = visibleTaskList.ToArray();
        State = new ContinuityState.Uncertain(
            reason,
            visible.Length == 0 ? ActiveTaskSummaries : visible,
            visibleOverlays?.ToArray() ?? Array.Empty<string>());
    }

    public ContextCheckReply AnswerContextCheck()
    {
        switch (State)
        {
            case ContinuityState.Uncertain uncertain:
            {
                string text = $"{UncertaintyPrefix} what we were just talking about.";
                LastRecordedUncertainty = text;
                return new ContextCheckReply(
                    text,
                    IsUncertain: true,
                    PreservedTaskList: uncertain.PreservedTaskList,
                    PreservedOverlays: uncertain.PreservedOverlays,
                    NeedsRestatement: true);
            }
            case ContinuityState.Repaired repaired:
                return new ContextCheckReply(
                    $"Context updated: {repaired.SuppliedContext}",
                    IsUncertain: false,
                    PreservedTaskList: repaired.RestoredTasks,
                    PreservedOverlays: Array.Empty<string>(),
                    NeedsRestatement: false);
            default:
            {
                string summary = ActiveTaskSummaries.Count == 0
                    ? "No prior tasks are active."
                    : $"Active context: {string.Join(", ", ActiveTaskSummaries)}.";
                return new ContextCheckReply(
                    summary,
                    IsUncertain: false,
                    PreservedTaskList: ActiveTaskSummaries,
                    PreservedOverlays: Array.Empty<string>(),
                    NeedsRestatement: false);
            }
        }
    }

    public ContinuityState ApplyRestatement(string restatement, IEnumerable<string>? tasks = null)
    {
        string trimmed = restatement.Trim();
        var merged = (State is ContinuityState.Uncertain uncertain ? uncertain.PreservedTaskList : ActiveTaskSummaries).ToList();
        foreach (string task in tasks ?? Array.Empty<string>())
            if (!merged.Contains(task)) merged.Add(task);
        ActiveTaskSummaries = merged;
        State = new ContinuityState.Repaired(trimmed, merged, DuplicateCheckRequired: true);
        return State;
    }

    public void AcknowledgeDuplicateCheckComplete()
    {
        if (State is ContinuityState.Repaired repaired)
            State = repaired with { DuplicateCheckRequired = false };
    }

    public StopVerification VerifyStopSeparately(bool fieldCleared, bool hostOperationActive)
    {
        bool fullyStopped = fieldCleared && !hostOperationActive;
        string summary;
        if (fullyStopped)
            summary = "Controller field cleared and host operation is no longer active.";
        else if (fieldCleared && hostOperationActive)
            summary = "Controller field cleared, but host operation is still running.";
        else if (!fieldCleared && !hostOperationActive)
            summary = "Host operation ended, but controller field is still active.";
        else
            summary = "Both controller field and host operation remain active.";
        return new StopVerification(fieldCleared, hostOperationActive, fullyStopped, summary);
    }
}

// Distinguishing aborted, blocked and timed-out outcomes

enum OutcomeSource
{
    User,
    Controller,
    Host,
    System,
    Network
}

abstract record OperationOutcome
{
    public sealed record Succeeded(string VerifiedHostState) : OperationOutcome;
    public sealed record Aborted(OutcomeSource Source, string Reason, bool CommittedHostChanges) : OperationOutcome;
    public sealed record Blocked(OutcomeSource Source, string Reason, bool Dismissible) : OperationOutcome;
    public sealed record TimedOut(OutcomeSource Source, double Elapsed, double? Remaining, bool HostClockExpired) : OperationOutcome;
    public sealed record TargetChanged(string Expected, string Observed) : OperationOutcome;
    public sealed record Failed(OutcomeSource Source, string Reason, bool Retryable) : OperationOutcome;
    OperationOutcome() { }

    public string CategoryLabel => this switch
    {
        Succeeded => "Succeeded",
        Aborted => "Aborted",
        Blocked => "Blocked",
        TimedOut => "Timed out",
        TargetChanged => "Target changed",
        _ => "Failed"
    };
}

sealed record FeedbackNotice
{
    /// The Mac sources call this type Layer. A C# type cannot share a name with the
    /// Layer property beside it, so the type carries the longer name.
    public enum LayerKind
    {
        HostAbort,
        AutoReviewBlock,
        HostDialog,
        SafetyCheck,
        ConnectionBanner,
        Timeout
    }

    public Guid Id { get; }
    public LayerKind Layer { get; }
    public string Message { get; }
    public bool Dismissible { get; }
    public bool Dismissed { get; init; }
    public bool VerifiesHostStateOnDismiss { get; }

    public FeedbackNotice(
        LayerKind layer,
        string message,
        bool dismissible = true,
        bool dismissed = false,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Layer = layer;
        Message = message;
        Dismissible = dismissible;
        Dismissed = dismissed;
        VerifiesHostStateOnDismiss = false;
    }
}

sealed record DismissResult(bool NoticeDismissed, bool HostStateVerified);

/// The notices stacked above the bar. Dismissing one only closes the notice. It never
/// claims anything about the host.
sealed class LayeredFeedbackState : IEquatable<LayeredFeedbackState>
{
    readonly List<FeedbackNotice> notices = new();

    public IReadOnlyList<FeedbackNotice> Notices => notices;
    public IReadOnlyList<FeedbackNotice> ActiveNotices => notices.Where(notice => !notice.Dismissed).ToList();

    public void Add(FeedbackNotice notice)
    {
        notices.Add(notice);
    }

    public DismissResult Dismiss(Guid id)
    {
        int index = notices.FindIndex(notice => notice.Id == id && notice.Dismissible);
        if (index < 0) return new DismissResult(NoticeDismissed: false, HostStateVerified: false);
        notices[index] = notices[index] with { Dismissed = true };
        return new DismissResult(
            NoticeDismissed: true,
            HostStateVerified: notices[index].VerifiesHostStateOnDismiss);
    }

    public void ClearAll()
    {
        notices.Clear();
    }

    public bool Equals(LayeredFeedbackState? other) => other != null && notices.SequenceEqual(other.notices);
    public override bool Equals(object? other) => Equals(other as LayeredFeedbackState);
    public override int GetHashCode() => notices.Count;
}

sealed record OutcomeReport(
    string? HostAbort,
    string? BlockMessage,
    string? HostStateDetail,
    string? TimeRemaining,
    string FinalResult)
{
    public IReadOnlyList<string> Lines
    {
        get
        {
            var result = new List<string>();
            if (HostAbort != null) result.Add($"Host abort: {HostAbort}");
            if (BlockMessage != null) result.Add($"Block message: {BlockMessage}");
            if (HostStateDetail != null) result.Add($"Host state: {HostStateDetail}");
            if (TimeRemaining != null) result.Add($"Time remaining: {TimeRemaining}");
            result.Add($"Final result: {FinalResult}");
            return result;
        }
    }

    public string Formatted => string.Join("\n", Lines);
}

// Explicit recovery policy

sealed record RecoveryPolicy
{
    public sealed record ClassificationContext(
        double Elapsed = 0,
        double? Remaining = null,
        bool CommittedHostChanges = false,
        string? ExpectedTarget = null,
        string? ObservedTarget = null);

    public abstract record Decision
    {
        public sealed record Stop(OperationOutcome Outcome, string UserMessage, bool PreserveOverlays) : Decision;
        public sealed record Retry(double Delay, int Attempt, bool InspectHostFirst) : Decision;
        public sealed record ReplanOnFreshSnapshot(string Reason, int Attempt) : Decision;
        public sealed record SurfaceNotice(FeedbackNotice Notice, OperationOutcome Outcome) : Decision;
        public sealed record RequestContextRepair(string Prompt) : Decision;
        Decision() { }
    }

    public int MaxRetries { get; }
    public double BaseBackoff { get; }
    public double MaxBackoff { get; }
    public double RequestTimeout { get; }
    public double SlowConnectionThreshold { get; }

    public RecoveryPolicy(
        int maxRetries = 2,
        double baseBackoff = 0.5,
        double maxBackoff = 4.0,
        double requestTimeout = 30.0,
        double slowConnectionThreshold = 4.0)
    {
        MaxRetries = Math.Max(0, maxRetries);
        BaseBackoff = Math.Max(0.05, baseBackoff);
        MaxBackoff = Math.Max(BaseBackoff, maxBackoff);
        RequestTimeout = Math.Max(1.0, requestTimeout);
        SlowConnectionThreshold = Math.Max(0.5, slowConnectionThreshold);
    }

    public double BackoffDelay(int attempt)
    {
        int exponent = Math.Max(0, attempt - 1);
        double raw = BaseBackoff * Math.Pow(2.0, exponent);
        return Math.Min(MaxBackoff, raw);
    }

    public OperationOutcome Classify(Exception error, ClassificationContext? context = null)
    {
        context ??= new ClassificationContext();
        if (error is AggregateException { InnerExceptions.Count: 1 } aggregate)
            return Classify(aggregate.InnerExceptions[0], context);

        if (error is StaleResultError stale)
            return new OperationOutcome.Aborted(
                stale.Reason == InvalidationReason.TimedOut ? OutcomeSource.Controller : OutcomeSource.User,
                stale.Message,
                context.CommittedHostChanges);

        // A request that ran out of time arrives as a cancellation that wraps a timeout,
        // so timeouts are recognized before cancellations.
        if (IsNetworkTimeout(error))
            return new OperationOutcome.TimedOut(
                OutcomeSource.Network,
                context.Elapsed,
                context.Remaining,
                HostClockExpired: false);

        if (error is OperationCanceledException)
            return new OperationOutcome.Aborted(
                OutcomeSource.User,
                "Operation cancelled.",
                context.CommittedHostChanges);

        if (error is HttpRequestException request)
        {
            if (request.InnerException is OperationCanceledException)
                return new OperationOutcome.Aborted(
                    OutcomeSource.User,
                    "Request cancelled.",
                    context.CommittedHostChanges);
            if (request.StatusCode is HttpStatusCode status)
                return (int)status switch
                {
                    401 or 403 => new OperationOutcome.Blocked(OutcomeSource.Controller, request.Message, Dismissible: true),
                    429 or 500 or 502 or 503 or 504 => new OperationOutcome.Failed(OutcomeSource.Network, request.Message, Retryable: true),
                    _ => new OperationOutcome.Failed(OutcomeSource.Network, request.Message, Retryable: false)
                };
            bool lostConnection =
                request.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError ||
                Inner<SocketException>(request) != null || Inner<IOException>(request) != null;
            return new OperationOutcome.Failed(OutcomeSource.Network, request.Message, Retryable: lostConnection);
        }

        if (error is SocketException || (error is IOException && Inner<SocketException>(error) != null))
            return new OperationOutcome.Failed(OutcomeSource.Network, error.Message, Retryable: true);

        string message = error.Message;
        string lowered = message.ToLowerInvariant();

        if (error is UnauthorizedAccessException
            || lowered.Contains("accessibility")
            || lowered.Contains("ui automation")
            || lowered.Contains("screen recording")
            || lowered.Contains("microphone")
            || lowered.Contains("permissions")
            || lowered.Contains("permission denied")
            || lowered.Contains("access is denied")
            || lowered.Contains("windows blocked"))
            return new OperationOutcome.Blocked(OutcomeSource.System, message, Dismissible: true);

        if (lowered.Contains("auto-review")
            || lowered.Contains("action blocked")
            || lowered.Contains("blocked by")
            || lowered.Contains("safety check")
            || lowered.Contains("http 401")
            || lowered.Contains("http 403"))
            return new OperationOutcome.Blocked(OutcomeSource.Controller, message, Dismissible: true);

        if (lowered.Contains("aborted"))
        {
            var source = lowered.Contains("white aborted") || lowered.Contains("black aborted") || lowered.Contains("host aborted")
                ? OutcomeSource.Host
                : OutcomeSource.User;
            return new OperationOutcome.Aborted(source, message, context.CommittedHostChanges);
        }

        if (lowered.Contains("timed out") || lowered.Contains("timeout") || lowered.Contains("lost on time") || lowered.Contains("clock expired"))
        {
            bool hostClock = lowered.Contains("lost on time") || lowered.Contains("clock expired") || lowered.Contains("host clock");
            return new OperationOutcome.TimedOut(
                hostClock ? OutcomeSource.Host : OutcomeSource.Controller,
                context.Elapsed,
                context.Remaining,
                hostClock);
        }

        if (lowered.Contains("target window changed")
            // Desktop.Verify's own sentence on Windows; the Mac's display and playback messages say more and stay failures.
            || lowered.StartsWith("target changed.", StringComparison.Ordinal)
            || lowered.Contains("active app or display changed")
            || lowered.Contains("display changed")
            || lowered.Contains("bring the intended window forward"))
            return new OperationOutcome.TargetChanged(
                context.ExpectedTarget ?? "Expected target",
                context.ObservedTarget ?? message);

        if (lowered.Contains("http 429")
            || lowered.Contains("http 500")
            || lowered.Contains("http 502")
            || lowered.Contains("http 503")
            || lowered.Contains("http 504")
            || lowered.Contains("no http response"))
            return new OperationOutcome.Failed(OutcomeSource.Network, message, Retryable: true);

        return new OperationOutcome.Failed(OutcomeSource.Controller, message, Retryable: false);
    }

    static bool IsNetworkTimeout(Exception error) =>
        error is TimeoutException ||
        error is SocketException { SocketErrorCode: SocketError.TimedOut } ||
        (error is OperationCanceledException or HttpRequestException or IOException &&
            error.InnerException is Exception inner && IsNetworkTimeout(inner));

    static T? Inner<T>(Exception error) where T : Exception
    {
        for (var inner = error.InnerException; inner != null; inner = inner.InnerException)
            if (inner is T found) return found;
        return null;
    }

    public Decision Decide(
        OperationOutcome outcome,
        int attempt,
        bool cancelled = false,
        bool contextLost = false)
    {
        if (cancelled)
        {
            var aborted = new OperationOutcome.Aborted(
                OutcomeSource.User,
                "Stopped by user.",
                CommittedHostChanges: false);
            return new Decision.Stop(aborted, "Stopped.", PreserveOverlays: true);
        }

        if (contextLost)
            return new Decision.RequestContextRepair(
                $"{ContextRepairTracker.UncertaintyPrefix} what we were just talking about.");

        switch (outcome)
        {
            case OperationOutcome.Succeeded succeeded:
                return new Decision.Stop(outcome, succeeded.VerifiedHostState, PreserveOverlays: true);

            case OperationOutcome.Aborted aborted:
                if (aborted.Source == OutcomeSource.Host)
                    return new Decision.SurfaceNotice(
                        new FeedbackNotice(FeedbackNotice.LayerKind.HostAbort, aborted.Reason, dismissible: true),
                        outcome);
                return new Decision.Stop(outcome, aborted.Reason, PreserveOverlays: true);

            case OperationOutcome.Blocked blocked:
                return new Decision.SurfaceNotice(
                    new FeedbackNotice(FeedbackNotice.LayerKind.AutoReviewBlock, blocked.Reason, blocked.Dismissible),
                    outcome);

            case OperationOutcome.TimedOut timedOut:
            {
                if (timedOut.HostClockExpired || timedOut.Source == OutcomeSource.Host)
                    return new Decision.SurfaceNotice(
                        new FeedbackNotice(
                            FeedbackNotice.LayerKind.Timeout,
                            "Host clock expired independently of controller state.",
                            dismissible: true),
                        outcome);
                int nextAttempt = attempt + 1;
                if (nextAttempt <= MaxRetries)
                    return new Decision.Retry(BackoffDelay(nextAttempt), nextAttempt, InspectHostFirst: true);
                return new Decision.Stop(
                    outcome,
                    $"Request timed out after {attempt} retries. Inspect host state before retrying.",
                    PreserveOverlays: true);
            }

            case OperationOutcome.TargetChanged targetChanged:
            {
                int nextAttempt = attempt + 1;
                if (nextAttempt <= MaxRetries)
                    return new Decision.ReplanOnFreshSnapshot(
                        $"Target changed from {targetChanged.Expected} to {targetChanged.Observed}; re-reading screen.",
                        nextAttempt);
                return new Decision.Stop(
                    outcome,
                    $"Target window changed repeatedly ({targetChanged.Observed}). Paused.",
                    PreserveOverlays: true);
            }

            case OperationOutcome.Failed failed:
            {
                int nextAttempt = attempt + 1;
                if (failed.Retryable && nextAttempt <= MaxRetries)
                    return new Decision.Retry(BackoffDelay(nextAttempt), nextAttempt, InspectHostFirst: true);
                return new Decision.Stop(outcome, failed.Reason, PreserveOverlays: true);
            }
        }
        throw new ArgumentException("Unknown outcome.", nameof(outcome));
    }
}
