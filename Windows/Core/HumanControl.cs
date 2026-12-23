namespace DoomsMagic;

abstract record PrivacyPauseReason
{
    public sealed record SecureInputActive : PrivacyPauseReason;
    public sealed record SignInPrompt(string Cue) : PrivacyPauseReason;
    public sealed record UserRequested : PrivacyPauseReason;

    public string Message => this switch
    {
        SecureInputActive => "Paused while Windows secure input is active. Resume when finished.",
        SignInPrompt => "Paused for private sign-in. Sign in yourself, then resume.",
        _ => "Paused for privacy. Resume when ready."
    };
}

abstract record StopSource
{
    public sealed record DedicatedStopControl : StopSource;
    public sealed record SpokenCommand(string Phrase) : StopSource;
    public sealed record KeyboardShortcut : StopSource;
}

abstract record ContentionReason
{
    public sealed record HumanPointerMoved(double Distance) : ContentionReason;
    public sealed record HumanMouseClick : ContentionReason;
    public sealed record HumanKeyInput : ContentionReason;
    public sealed record FrontmostAppChanged(int ExpectedPID, int ActualPID) : ContentionReason;
    public sealed record HumanRequestedRelease(string Phrase) : ContentionReason;

    public string Message => this switch
    {
        HumanPointerMoved => "Yielded pointer because you moved the mouse.",
        HumanMouseClick => "Yielded pointer because you clicked.",
        HumanKeyInput => "Yielded control because you are typing.",
        FrontmostAppChanged => "Yielded control because the active app changed.",
        _ => "Released pointer control."
    };
}

abstract record ControlOwner
{
    public sealed record Idle : ControlOwner;
    public sealed record Human(uint? DisplayID) : ControlOwner;
    public sealed record Assistant(Guid WorkerID, int? TargetPID, uint DisplayID) : ControlOwner;
    public sealed record PausedForPrivacy(PrivacyPauseReason Reason) : ControlOwner;
    public sealed record Stopped(StopSource Source) : ControlOwner;
}

abstract record ControlReleaseIntent(string Phrase)
{
    public sealed record StopTask(string Phrase) : ControlReleaseIntent(Phrase);
    public sealed record ReleasePointer(string Phrase) : ControlReleaseIntent(Phrase);
    public sealed record PrivateSignIn(string Phrase) : ControlReleaseIntent(Phrase);
}

abstract record ControlDecision
{
    public sealed record Allowed : ControlDecision;
    public sealed record YieldToHuman(ContentionReason Reason) : ControlDecision;
    public sealed record PausedForPrivacy(PrivacyPauseReason Reason) : ControlDecision;
    public sealed record Stopped(StopSource Source) : ControlDecision;
    public sealed record BusyWithAnotherAssistant(Guid OwnerWorkerID) : ControlDecision;
    /// Whether a password field has the keyboard could not be read in time, so this attempt waits.
    public sealed record SecureInputUnknown : ControlDecision;

    public bool IsAllowed => this is Allowed;

    public UserIssue? Issue => this switch
    {
        Allowed => null,
        YieldToHuman yielded => new UserIssue(yielded.Reason.Message),
        PausedForPrivacy paused => new UserIssue(paused.Reason.Message),
        Stopped => new UserIssue("Stopped. Send a new request to continue."),
        SecureInputUnknown => new UserIssue("Couldn’t confirm that no password field has the keyboard. Try again."),
        _ => new UserIssue("Another assistant currently owns desktop input.")
    };
}

sealed record PointerContentionEvent(
    ContentionReason Reason, uint? DisplayID, Guid? WorkerID, DateTimeOffset Timestamp, string ReleaseNotice);

sealed record ControlTimelineEvent(
    ControlTimelineEvent.EventKind Kind, DateTimeOffset At, Guid? WorkerID, uint? DisplayID, string Detail)
{
    public enum EventKind
    {
        AssistantStarted,
        HostChangeCommitted,
        ReleaseRequested,
        ContentionDetected,
        TargetChanged,
        PrivacyPaused,
        PrivacyResumed,
        DedicatedStopPressed,
        StopCompleted
    }
}

sealed record ControlHandoffComparison(
    DateTimeOffset? LastHostChangeAt,
    DateTimeOffset? ReleaseRequestAt,
    DateTimeOffset? TargetChangedAt,
    DateTimeOffset? StopPressedAt,
    DateTimeOffset? StopCompletedAt)
{
    public TimeSpan? SpokenHandoffDelay =>
        ReleaseRequestAt is { } request && TargetChangedAt is { } changed && changed >= request ? changed - request : null;

    public TimeSpan? PostRequestHostDrift
    {
        get
        {
            if (ReleaseRequestAt is not { } request || LastHostChangeAt is not { } host) return null;
            return host > request ? host - request : TimeSpan.Zero;
        }
    }

    public TimeSpan? PostStopHostDrift
    {
        get
        {
            if (StopPressedAt is not { } pressed || LastHostChangeAt is not { } host) return null;
            return host > pressed ? host - pressed : TimeSpan.Zero;
        }
    }

    public TimeSpan? DedicatedStopLatency =>
        StopPressedAt is { } pressed && StopCompletedAt is { } completed && completed >= pressed ? completed - pressed : null;

    public bool? DedicatedStopWasFaster =>
        DedicatedStopLatency is { } stop && SpokenHandoffDelay is { } handoff ? stop < handoff : null;
}

/// One owner for the shared pointer and keyboard. Two pointers on screen never mean two
/// independent hardware keyboards: shared input has a single lane and the person wins it.
sealed class HumanControlCoordinator
{
    /// Tells whether a password field or the secure desktop has the keyboard, or null when that could not be
    /// read in time. The Windows half installs it.
    public static Func<bool?>? SystemSecureInputCheck { get; set; }

    public ControlOwner Owner { get; private set; } = new ControlOwner.Idle();
    public PointerContentionEvent? LastContention { get; private set; }
    public string? ReleasePrompt { get; private set; }
    public IReadOnlyList<ControlTimelineEvent> Timeline => timeline;
    public event Action? Changed;

    public double PointerMoveThreshold { get; }
    public TimeSpan HumanCooldown { get; }

    readonly List<ControlTimelineEvent> timeline = new();
    readonly Func<DateTimeOffset> clock;
    readonly Func<bool?> secureInputCheck;
    DateTimeOffset? lastHumanActivityAt;
    ContentionReason lastHumanReason = new ContentionReason.HumanPointerMoved(0);
    CGPoint? lastAssistantPoint;
    uint? lastAssistantDisplayID;
    readonly Dictionary<Guid, uint> sideDeskWorkers = new();

    public HumanControlCoordinator(
        double pointerMoveThreshold = 24.0,
        TimeSpan? humanCooldown = null,
        Func<DateTimeOffset>? clock = null,
        Func<bool>? secureInputCheck = null,
        Func<bool?>? secureInputReading = null)
    {
        PointerMoveThreshold = pointerMoveThreshold;
        HumanCooldown = humanCooldown ?? TimeSpan.FromSeconds(1.5);
        this.clock = clock ?? SteadyClock.Now;
        this.secureInputCheck = secureInputReading ?? (secureInputCheck is { } check ? () => check()
            : () => SystemSecureInputCheck is { } system ? system() : false);
    }

    public void RegisterSideDeskWorker(Guid workerID, uint on) => sideDeskWorkers[workerID] = on;

    public void UnregisterSideDeskWorker(Guid workerID) => sideDeskWorkers.Remove(workerID);

    public ControlDecision BeginAssistantControl(
        Guid workerID, int? targetPID, uint displayID, bool usesSharedInput, CGPoint? initialPoint = null)
    {
        var decision = CanAssistantAct(workerID, displayID, usesSharedInput, targetPID, targetPID);
        if (!decision.IsAllowed) return decision;

        if (usesSharedInput)
        {
            Owner = new ControlOwner.Assistant(workerID, targetPID, displayID);
            lastAssistantPoint = initialPoint;
            lastAssistantDisplayID = displayID;
            ReleasePrompt = null;
            AppendEvent(ControlTimelineEvent.EventKind.AssistantStarted, workerID, displayID, "Shared pointer acquired");
        }
        else
        {
            RegisterSideDeskWorker(workerID, displayID);
            AppendEvent(ControlTimelineEvent.EventKind.AssistantStarted, workerID, displayID, "Secondary SideDesk surface");
        }
        return new ControlDecision.Allowed();
    }

    public void FinishAssistantControl(Guid workerID)
    {
        sideDeskWorkers.Remove(workerID);
        if (Owner is ControlOwner.Assistant current && current.WorkerID == workerID)
        {
            Owner = new ControlOwner.Idle();
            lastAssistantPoint = null;
            lastAssistantDisplayID = null;
            Changed?.Invoke();
        }
    }

    public void UpdateAssistantPointer(CGPoint point, uint on)
    {
        lastAssistantPoint = point;
        lastAssistantDisplayID = on;
    }

    public ControlDecision CanAssistantAct(
        Guid workerID, uint displayID, bool usesSharedInput, int? expectedPID = null, int? currentFrontPID = null)
    {
        if (Owner is ControlOwner.Stopped stopped) return new ControlDecision.Stopped(stopped.Source);
        if (Owner is ControlOwner.PausedForPrivacy paused) return new ControlDecision.PausedForPrivacy(paused.Reason);
        if (usesSharedInput)
        {
            // An answer that did not come in time refuses this attempt only. Pausing on it would never clear.
            switch (secureInputCheck())
            {
                case true:
                    var reason = new PrivacyPauseReason.SecureInputActive();
                    PauseForPrivacy(reason);
                    return new ControlDecision.PausedForPrivacy(reason);
                case null:
                    return new ControlDecision.SecureInputUnknown();
            }
        }
        // Non-disruptive SideDesk work does not inject input events or compete for the shared pointer.
        if (!usesSharedInput) return new ControlDecision.Allowed();
        if (Owner is ControlOwner.Assistant other && other.WorkerID != workerID)
            return new ControlDecision.BusyWithAnotherAssistant(other.WorkerID);
        if (Owner is ControlOwner.Human && lastHumanActivityAt is { } last && clock() - last < HumanCooldown)
            return new ControlDecision.YieldToHuman(lastHumanReason);
        if (expectedPID is { } expected && currentFrontPID is { } front && expected != front)
        {
            var reason = new ContentionReason.FrontmostAppChanged(expected, front);
            RecordContention(reason, displayID, workerID);
            return new ControlDecision.YieldToHuman(reason);
        }
        return new ControlDecision.Allowed();
    }

    public void RecordHostChange(Guid workerID, uint displayID, string detail = "") =>
        AppendEvent(ControlTimelineEvent.EventKind.HostChangeCommitted, workerID, displayID, detail);

    public PointerContentionEvent? ObserveHumanPointer(CGPoint at, uint? on, bool buttonDown = false)
    {
        if (Owner is not ControlOwner.Assistant assistant) return null;
        double distance = lastAssistantPoint is { } last && lastAssistantDisplayID == on
            ? Math.Sqrt(Math.Pow(at.X - last.X, 2) + Math.Pow(at.Y - last.Y, 2))
            : PointerMoveThreshold;
        if (!buttonDown && distance < PointerMoveThreshold) return null;
        ContentionReason reason = buttonDown ? new ContentionReason.HumanMouseClick() : new ContentionReason.HumanPointerMoved(distance);
        return RecordContention(reason, on ?? assistant.DisplayID, assistant.WorkerID);
    }

    public PointerContentionEvent? ObserveHumanTyping(uint? on, int? activePID = null)
    {
        // Primary display typing while workers only draw into SideDesk is not contention.
        if (Owner is not ControlOwner.Assistant assistant) return null;
        return RecordContention(new ContentionReason.HumanKeyInput(), on ?? assistant.DisplayID, assistant.WorkerID);
    }

    public void RequestRelease(string phrase, uint? displayID = null)
    {
        var now = clock();
        Guid? activeWorker = Owner is ControlOwner.Assistant assistant ? assistant.WorkerID : null;
        AppendEvent(ControlTimelineEvent.EventKind.ReleaseRequested, activeWorker, displayID, phrase);
        var reason = new ContentionReason.HumanRequestedRelease(phrase);
        lastHumanActivityAt = now;
        lastHumanReason = reason;
        Owner = new ControlOwner.Human(displayID);
        var released = new PointerContentionEvent(reason, displayID, activeWorker, now, "Released pointer control. You have the mouse.");
        LastContention = released;
        ReleasePrompt = released.ReleaseNotice;
        Changed?.Invoke();
    }

    public void PauseForPrivacy(PrivacyPauseReason reason)
    {
        Owner = new ControlOwner.PausedForPrivacy(reason);
        ReleasePrompt = reason.Message;
        AppendEvent(ControlTimelineEvent.EventKind.PrivacyPaused, null, null, reason.Message);
    }

    public void ResumeAfterPrivacyPause()
    {
        if (Owner is not ControlOwner.PausedForPrivacy) return;
        Owner = new ControlOwner.Idle();
        ReleasePrompt = null;
        AppendEvent(ControlTimelineEvent.EventKind.PrivacyResumed, null, null, "Resumed by user");
    }

    public void RecordTargetChange(string detail, uint? displayID = null) =>
        AppendEvent(ControlTimelineEvent.EventKind.TargetChanged, null, displayID, detail);

    public void PressDedicatedStop(StopSource? source = null, Action? onHalt = null)
    {
        AppendEvent(ControlTimelineEvent.EventKind.DedicatedStopPressed, null, null, "Dedicated Stop pressed");
        Owner = new ControlOwner.Stopped(source ?? new StopSource.DedicatedStopControl());
        sideDeskWorkers.Clear();
        lastAssistantPoint = null;
        lastAssistantDisplayID = null;
        ReleasePrompt = null;
        onHalt?.Invoke();
        AppendEvent(ControlTimelineEvent.EventKind.StopCompleted, null, null, "Assistant halted");
    }

    public void ResetAfterStop()
    {
        if (Owner is not ControlOwner.Stopped) return;
        Owner = new ControlOwner.Idle();
        ReleasePrompt = null;
        Changed?.Invoke();
    }

    public ControlHandoffComparison HandoffComparison()
    {
        DateTimeOffset? Last(ControlTimelineEvent.EventKind kind) => timeline.LastOrDefault(e => e.Kind == kind)?.At;
        return new ControlHandoffComparison(
            Last(ControlTimelineEvent.EventKind.HostChangeCommitted),
            Last(ControlTimelineEvent.EventKind.ReleaseRequested),
            Last(ControlTimelineEvent.EventKind.TargetChanged),
            Last(ControlTimelineEvent.EventKind.DedicatedStopPressed),
            Last(ControlTimelineEvent.EventKind.StopCompleted));
    }

    public static ControlReleaseIntent? DetectReleaseIntent(string input)
    {
        string trimmed = input.Trim();
        if (trimmed.Length == 0) return null;
        string lower = trimmed.ToLowerInvariant();

        string[] privacyPatterns =
        {
            @"\bsign[\s-]?in privately\b",
            @"\bpause for (?:sign[\s-]?in|login|password)\b",
            @"\bsign[\s-]?in required\b"
        };
        if (privacyPatterns.Any(pattern => Regex.IsMatch(lower, pattern)))
            return new ControlReleaseIntent.PrivateSignIn(trimmed);

        string[] releasePatterns =
        {
            @"\blet go of (?:the )?(?:mouse|pointer|cursor)\b",
            @"\bgive me (?:back )?(?:the )?(?:mouse|pointer|cursor|control)\b",
            @"\b(?:i(?:'ll| will) take over|my turn|hands off)\b",
            @"\brelease (?:the )?(?:mouse|pointer|cursor|control)\b"
        };
        if (releasePatterns.Any(pattern => Regex.IsMatch(lower, pattern)))
            return new ControlReleaseIntent.ReleasePointer(trimmed);

        string[] stopPatterns =
        {
            @"\bstop playing(?: the game)?\b",
            @"\bstop moving (?:the )?(?:mouse|pointer|cursor)\b",
            @"\bstop controlling\b"
        };
        if (stopPatterns.Any(pattern => Regex.IsMatch(lower, pattern)))
            return new ControlReleaseIntent.StopTask(trimmed);
        return null;
    }

    public static PrivacyPauseReason? DetectPrivacyCue(string screenText)
    {
        string lower = screenText.ToLowerInvariant();
        string[] cues =
        {
            "sign-in required",
            "sign in privately",
            "please sign in privately",
            "enter your password",
            "two-factor authentication",
            "passkey required"
        };
        foreach (string cue in cues)
            if (lower.Contains(cue, StringComparison.Ordinal)) return new PrivacyPauseReason.SignInPrompt(cue);
        return null;
    }

    PointerContentionEvent RecordContention(ContentionReason reason, uint? displayID, Guid? workerID)
    {
        var now = clock();
        lastHumanActivityAt = now;
        lastHumanReason = reason;
        Owner = new ControlOwner.Human(displayID);
        string notice = $"{reason.Message} Press Stop to cancel or let go of the mouse to hand back control.";
        var contention = new PointerContentionEvent(reason, displayID, workerID, now, notice);
        LastContention = contention;
        ReleasePrompt = notice;
        AppendEvent(ControlTimelineEvent.EventKind.ContentionDetected, workerID, displayID, reason.Message);
        return contention;
    }

    void AppendEvent(ControlTimelineEvent.EventKind kind, Guid? workerID, uint? displayID, string detail)
    {
        timeline.Add(new ControlTimelineEvent(kind, clock(), workerID, displayID, detail));
        Changed?.Invoke();
    }
}

/// Reads whether a password field has the keyboard without holding the caller up: a quick check first, then
/// a slower read that gets a short time limit. A read that runs over the limit keeps going in the background,
/// and a later call uses its answer while it is fresh.
sealed class SecureInputReader
{
    readonly Func<bool> quick;
    readonly Func<bool> slow;
    readonly TimeSpan limit, freshFor;
    readonly Func<double> now;
    Task<bool>? reading;
    sealed record Known(bool Value, double At);
    Known? last;

    public SecureInputReader(Func<bool> quick, Func<bool> slow, TimeSpan? limit = null, TimeSpan? freshFor = null, Func<double>? now = null)
    {
        (this.quick, this.slow) = (quick, slow);
        this.limit = limit ?? TimeSpan.FromMilliseconds(150);
        this.freshFor = freshFor ?? TimeSpan.FromMilliseconds(300);
        this.now = now ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    /// True or false when known, null when the answer could not be read in time.
    public bool? Read()
    {
        if (quick()) return true;
        if (Volatile.Read(ref last) is { } known && now() - known.At < freshFor.TotalSeconds) return known.Value;
        var running = Volatile.Read(ref reading);
        if (running == null)
        {
            var started = new Task<bool>(slow);
            running = Interlocked.CompareExchange(ref reading, started, null) ?? started;
            if (running == started)
            {
                started.ContinueWith(done =>
                {
                    if (done.Status == TaskStatus.RanToCompletion) Volatile.Write(ref last, new Known(done.Result, now()));
                    Volatile.Write(ref reading, null);
                }, TaskScheduler.Default);
                started.Start(TaskScheduler.Default);
            }
        }
        try { if (!running.Wait(limit)) return null; }
        catch (AggregateException) { return null; }
        return running.Status == TaskStatus.RanToCompletion ? running.Result : null;
    }
}
