namespace DoomsMagic;

readonly struct Assignment
{
    public readonly string Prompt;
    public readonly bool Parallel;
    public readonly bool KeepExistingRunning;

    const string KeepPattern = @"(?i)^(?:(?:please|hey|okay|ok|and)[,.\s]+)*(?:keep\s+[a-z]+ing|don['’]t\s+stop(?:\s+[a-z]+ing)?|do\s+not\s+stop(?:\s+[a-z]+ing)?)(?:\s+(?:that|this|it))?(?:\s+though)?\b[,.\s:–—-]*(?:(?:and|but)\s+)?";
    const string Cue = @"(?i)^(?:(?:hey|okay|ok|and)[,.\s]+)*(?:while (?:you(?:['’]re| are) (?:doing|working on)|you do|you work on) (?:that|this)|in parallel|meanwhile|also|at the same time|another task|new task|second task|on the side|separately|in the background|/parallel)\b[,.\s:–—-]*(?:(?:can|could|would) (?:you|u) (?:also )?)?";

    public Assignment(string input)
    {
        string text = input.Trim();
        var keepPrefix = Regex.Match(text, KeepPattern, RegexOptions.CultureInvariant);
        if (keepPrefix.Success)
        {
            string remainder = text[(keepPrefix.Index + keepPrefix.Length)..].Trim();
            KeepExistingRunning = true;
            if (remainder.Length == 0)
            {
                Prompt = text;
                Parallel = false;
            }
            else
            {
                Prompt = remainder;
                Parallel = true;
            }
            return;
        }

        var prefix = Regex.Match(text, Cue, RegexOptions.CultureInvariant);
        if (!prefix.Success)
        {
            Prompt = text;
            Parallel = false;
            KeepExistingRunning = false;
            return;
        }
        string task = Regex.Replace(text[(prefix.Index + prefix.Length)..], @"(?i)[, ]+too[?!.]*$", "",
            RegexOptions.CultureInvariant).Trim();
        Prompt = task.Length == 0 ? text : task;
        Parallel = task.Length != 0;
        KeepExistingRunning = task.Length != 0;
    }
}

/// The running work of one worker: something to await and something to cancel.
sealed class WorkerTask
{
    readonly CancellationTokenSource source;
    public Task Value { get; }
    public CancellationToken Token => source.Token;
    public bool IsCancelled => source.IsCancellationRequested;

    WorkerTask(CancellationTokenSource source, Task value)
    {
        this.source = source;
        Value = value;
    }

    /// Starts the work on the calling thread. Stopping it never throws; any other failure, a timeout's
    /// cancellation included, ends the value with that failure so it is never mistaken for a stop.
    public static WorkerTask Run(Func<CancellationToken, Task> operation)
    {
        var source = new CancellationTokenSource();
        return new WorkerTask(source, Guard(operation, source.Token));
    }

    static async Task Guard(Func<CancellationToken, Task> operation, CancellationToken token)
    {
        try { await operation(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Cancel() => source.Cancel();
}

/// A request waiting for a busy assistant.
sealed record WaitingRequest(string Input, bool Spoken, Rule? SourceRule);

sealed partial class Worker
{
    public Guid Id { get; } = Guid.NewGuid();
    public double Phase { get; } = Random.Shared.NextDouble() * 2.5;

    /// Raised after any state the interface shows has changed.
    public event Action? Changed;
    /// How the pointer waits before it leaves. Tests replace it so they never sleep.
    public Func<TimeSpan, CancellationToken, Task> Sleep = System.Threading.Tasks.Task.Delay;

    string draft = "";
    CGSize availableSize = new(1200, 800);
    string title = "";
    string progress = "";
    Reply? result;
    string? error;
    WorkerTask? task;
    CorrectionTarget? correctionTarget;
    CancellationTokenSource? expiry;
    readonly List<WorkerCorrection> pendingCorrections = new();
    readonly List<WorkerHistoryEntry> history = new();
    readonly List<FocusObservation> focusObservations = new();

    public string Draft { get => draft; set { draft = value; Publish(); } }
    public CGSize AvailableSize { get => availableSize; set { availableSize = value; Publish(); } }
    public CGPoint CursorHome = new(0, 74);
    public Flight? Flight { get; private set; }
    public string Title { get => title; set { title = value; Publish(); } }
    public string Progress { get => progress; set { progress = value; Publish(); } }
    public Reply? Result { get => result; set { result = value; Publish(); } }
    public bool LocalOnlyReply { get; set; }
    public string? Error { get => error; set { error = value; Publish(); } }
    public WorkerTask? Task { get => task; set { task = value; Publish(); } }
    public bool Running => task != null;
    public List<string> Previous = new();
    public bool Editing { get; set; }
    public List<string> FollowUps = new();
    /// The rule that started the current task, so editing or removing it stops the task.
    public Rule? SourceRule;
    /// How much of the provider's allowance this worker has seen used.
    public UsageAllowanceTracker Allowance { get; } = new();
    /// Set while the worker waits for the person to continue after a usage warning.
    public TaskCompletionSource<UsageRecoveryAction>? UsageResume;
    /// What the planner remembers between this worker's requests.
    public PlanContext Plan = new();
    /// The local tools and what they made last, for follow-ups such as a chart revision.
    public Tools Tools = new();
    // The other tool packages are made when a request first needs them.
    ProductivityTools? productivity;
    VisualTools? visual;
    PlaybackTools? media;
    EditingTools? editor;
    public ProductivityTools Productivity { get => productivity ??= new(); set => productivity = value; }
    public VisualTools Visual { get => visual ??= new(); set => visual = value; }
    /// The media this assistant opens and plays. Tests may give it a player of their own.
    public PlaybackTools Media { get => media ??= new(); set => media = value; }
    public EditingTools Editor => editor ??= new();
    /// True once the editor exists, so a worker that never edited is never asked about it.
    public bool HasEditor => editor != null;
    public LiveTranslationState Translation = new();
    /// Requests made while this assistant was busy, started in order when it is free.
    public List<WaitingRequest> Waiting = new();
    /// True for the assistant that shows the task list, which the next task list reuses.
    public bool IsTaskList { get; set; }
    /// The pointer is over this assistant's bar.
    public bool Hovered { get; set; }
    public RecapDeck Recap = new();

    public WorkerStatus Status { get; private set; } = WorkerStatus.Idle;
    public CorrectionTarget? CorrectionTarget { get => correctionTarget; set { correctionTarget = value; Publish(); } }
    public IReadOnlyList<WorkerCorrection> PendingCorrections => pendingCorrections;
    public IReadOnlyList<WorkerHistoryEntry> History => history;
    public string? LastConfirmedChange { get; private set; }
    public DateTimeOffset? LastConfirmedAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public int RetryCount { get; private set; }
    public Guid? ActiveTaskID { get; private set; }
    public ulong Generation { get; private set; }
    public FocusMode FocusMode = FocusMode.Automatic;
    public IReadOnlyList<FocusObservation> FocusObservations => focusObservations;

    // The tool packages one worker owns live in the platform half of this class.
    partial void ForkPackages(Worker source);
    partial void StopPackages();
    partial void CloseSide();
    partial void SideOpen(ref bool open);

    /// True while something this assistant opened or started still shows or plays outside its bar:
    /// a panel on the other screen, the movie editor or an export it runs, media it plays, or live
    /// translation. Closing the assistant would take these away, so it never closes by itself while
    /// one lasts, and it is never reused for another request.
    public bool HasLiveOutput
    {
        get
        {
            bool side = false;
            SideOpen(ref side);
            return side || editor?.Studio.IsLive == true || media?.Playing == true || Translation.Active;
        }
    }

    /// Readies a finished assistant for an unrelated request, as a new one starts: it closes what it had
    /// open and takes fresh tools, conversation and plan. Its history stays, so the task list still shows
    /// what it did. Only an assistant without live output is reused, so nothing it shows is cut off.
    public void StartOver(FocusMode focusMode)
    {
        ClearCursor();
        editor?.Close();
        editor = null;
        CloseSide();
        FocusMode = focusMode;
        Tools = new();
        visual = null;
        media = null;
        productivity = null;
        Translation = new();
        Plan = new();
        Previous = new();
        Recap = new();
        draft = "";
        result = null;
        LocalOnlyReply = false;
        correctionTarget = null;
        SourceRule = null;
        Editing = false;
        IsTaskList = false;
        FollowUps.Clear();
        pendingCorrections.Clear();
        LastConfirmedChange = null;
        LastConfirmedAt = null;
        focusObservations.Clear();
        Publish();
    }

    void Publish() => Changed?.Invoke();

    int ActiveIndex() => ActiveTaskID is { } id ? history.FindIndex(entry => entry.Id == id) : -1;

    /// Starts this worker from another one's memory, as a parallel request does.
    public void Fork(Worker source)
    {
        ForkPackages(source);
        Tools = source.Tools.Fork();
        if (source.visual != null) visual = source.visual.Fork();
        if (source.productivity != null) productivity = source.productivity.Fork();
        Translation = source.Translation;
        Plan = source.Plan.Forked();
        Previous = new(source.Previous);
    }

    public bool IsCurrent(ulong generation) => Generation == generation;

    public ulong BeginTask(string prompt, CorrectionTarget? target = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        int idx = ActiveIndex();
        if (idx >= 0 && history[idx].Kind != TaskEntryKind.Historical)
        {
            var entry = history[idx];
            history[idx] = entry with
            {
                Kind = TaskEntryKind.Historical,
                Status = WorkerStatusText.IsActive(entry.Status) ? WorkerStatus.Completed : entry.Status,
                FinishedAt = entry.FinishedAt ?? now
            };
        }
        Generation = unchecked(Generation + 1);
        title = prompt;
        progress = "Working";
        error = null;
        result = null;
        Status = WorkerStatus.Running;
        StartedAt = now;
        UpdatedAt = now;
        FinishedAt = null;
        RetryCount = 0;
        if (target != null) correctionTarget = target;
        else if (correctionTarget == null) correctionTarget = new CorrectionTarget(Objective: prompt);
        else correctionTarget = correctionTarget with { Objective = prompt };
        var started = new WorkerHistoryEntry(Id, prompt, WorkerStatus.Running, TaskEntryKind.Current)
        {
            Target = correctionTarget,
            StartedAt = now
        };
        history.Add(started);
        ActiveTaskID = started.Id;
        Publish();
        return Generation;
    }

    public void SetStatus(WorkerStatus newStatus, string? progress = null, DateTimeOffset? at = null)
    {
        Status = newStatus;
        if (progress != null) this.progress = progress;
        UpdatedAt = at ?? DateTimeOffset.Now;
        int idx = ActiveIndex();
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                Status = newStatus,
                Kind = WorkerStatusText.IsPending(newStatus) ? TaskEntryKind.Pending
                    : WorkerStatusText.IsActive(newStatus) ? TaskEntryKind.Current : TaskEntryKind.Historical
            };
        }
        Publish();
    }

    public void RecordConfirmedChange(string summary, CorrectionTarget? target = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        string cleaned = summary.Trim();
        if (cleaned.Length == 0) return;
        LastConfirmedChange = cleaned;
        LastConfirmedAt = now;
        UpdatedAt = now;
        if (target != null) correctionTarget = target;
        int idx = ActiveIndex();
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                LastConfirmedChange = cleaned,
                LastConfirmedAt = now,
                Target = correctionTarget
            };
        }
        Publish();
    }

    public void MarkHostTaskActive(
        string? mode = null,
        string? objective = null,
        string? appName = null,
        string? bundleIdentifier = null,
        DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        var target = correctionTarget ?? new CorrectionTarget(Objective: objective ?? title);
        if (mode != null) target = target with { Mode = mode };
        if (objective != null) target = target with { Objective = objective };
        if (appName != null) target = target with { AppName = appName };
        if (bundleIdentifier != null) target = target with { BundleIdentifier = bundleIdentifier };
        target = target with { HostTaskActive = true, HostTaskStartedAt = target.HostTaskStartedAt ?? now };
        correctionTarget = target;
        UpdatedAt = now;
        int idx = ActiveIndex();
        if (idx >= 0) history[idx] = history[idx] with { Target = target };
        Publish();
    }

    public WorkerCorrection? EnqueueCorrection(
        string text,
        CorrectionSource source = CorrectionSource.Typed,
        string? targetWindow = null,
        DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        string cleaned = text.Trim();
        if (cleaned.Length == 0) return null;
        var correction = new WorkerCorrection(cleaned, source,
            targetWindow ?? correctionTarget?.WindowTitle ?? correctionTarget?.AppName) { CreatedAt = now };
        pendingCorrections.Add(correction);
        UpdatedAt = now;
        Publish();
        return correction;
    }

    public WorkerCorrection? ConsumeNextCorrection()
    {
        if (pendingCorrections.Count == 0) return null;
        var next = pendingCorrections[0];
        pendingCorrections.RemoveAt(0);
        Publish();
        return next;
    }

    public ulong Redirect(string prompt, CorrectionTarget? target = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        ClearCursor();
        task?.Cancel();
        task = null;
        int idx = ActiveIndex();
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                Kind = TaskEntryKind.Historical,
                Status = WorkerStatus.Cancelled,
                CancellationReason = "Redirected",
                FinishedAt = now,
                HostTaskNote = correctionTarget?.HostTaskActive == true
                    ? $"Host task in {correctionTarget.AppName ?? "target app"} may still be running."
                    : history[idx].HostTaskNote
            };
            ActiveTaskID = null;
        }
        return BeginTask(prompt, target, now);
    }

    public FocusObservation RecordFocusObservation(
        string intendedTarget,
        string? activeWindowBefore,
        string? activeWindowAfter,
        string? charactersLandedIn,
        DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        bool foregroundChanged = activeWindowBefore != activeWindowAfter;
        bool missedTarget = charactersLandedIn != null && charactersLandedIn != intendedTarget;
        bool interfered = (FocusMode == FocusMode.KeepFocusInDoomsMagic && foregroundChanged) || missedTarget;
        var observation = new FocusObservation(FocusMode, intendedTarget, activeWindowBefore, activeWindowAfter,
            charactersLandedIn, foregroundChanged, interfered) { Timestamp = now };
        focusObservations.Add(observation);
        UpdatedAt = now;
        Publish();
        return observation;
    }

    public bool Complete(Reply? result, ulong generation, string? confirmedChange = null, DateTimeOffset? at = null)
    {
        if (Generation != generation) return false;
        var now = at ?? DateTimeOffset.Now;
        task = null;
        this.result = result;
        error = null;
        progress = "";
        Status = WorkerStatus.Completed;
        FinishedAt = now;
        UpdatedAt = now;
        if ((confirmedChange ?? result?.Text) is { Length: > 0 } summary) RecordConfirmedChange(summary, null, now);
        int idx = ActiveIndex();
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                Kind = TaskEntryKind.Historical,
                Status = WorkerStatus.Completed,
                FinishedAt = now
            };
        }
        ActiveTaskID = null;
        Publish();
        return true;
    }

    public bool Fail(string message, ulong generation, DateTimeOffset? at = null)
    {
        if (Generation != generation) return false;
        var now = at ?? DateTimeOffset.Now;
        ClearCursor();
        FollowUps.Clear();
        task = null;
        error = message;
        Status = WorkerStatus.Failed;
        FinishedAt = now;
        UpdatedAt = now;
        int idx = ActiveIndex();
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                Kind = TaskEntryKind.Historical,
                Status = WorkerStatus.Failed,
                FinishedAt = now
            };
        }
        ActiveTaskID = null;
        Publish();
        return true;
    }

    public ulong? Retry(ulong generation, DateTimeOffset? at = null)
    {
        if (Generation != generation) return null;
        RetryCount += 1;
        Generation = unchecked(Generation + 1);
        error = null;
        Status = WorkerStatus.Running;
        progress = $"Retrying ({RetryCount})";
        UpdatedAt = at ?? DateTimeOffset.Now;
        FinishedAt = null;
        int idx = ActiveIndex();
        if (idx < 0 && history.Count != 0)
        {
            idx = history.Count - 1;
            ActiveTaskID = history[idx].Id;
        }
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                Status = WorkerStatus.Running,
                Kind = TaskEntryKind.Current,
                FinishedAt = null
            };
        }
        Publish();
        return Generation;
    }

    public double Elapsed(DateTimeOffset? at = null)
    {
        if (StartedAt is not { } started) return 0;
        var end = FinishedAt ?? at ?? DateTimeOffset.Now;
        return Math.Max(0, (end - started).TotalSeconds);
    }

    public double? HostTaskElapsed(DateTimeOffset? at = null)
    {
        if (correctionTarget is not { HostTaskActive: true, HostTaskStartedAt: { } start }) return null;
        return Math.Max(0, ((at ?? DateTimeOffset.Now) - start).TotalSeconds);
    }

    public void Fly(Step step, CGSize size, double? duration = null)
    {
        expiry?.Cancel();
        var target = new CGPoint(Math.Min(size.Width - 1, (step.X ?? 0) * size.Width),
            Math.Min(size.Height - 1, (step.Y ?? 0) * size.Height));
        var move = new Flight(Flight?.Target ?? CursorHome, target) { Click = step.Action == "click" };
        if (step.Action == "point") move = move with { Callout = step.Message.Length == 0 ? null : step.Message };
        if (step.Action == "highlight" && step.Width is { } width && step.Height is { } height)
            move = move with { Highlight = new CGRect(target, new CGSize(width * size.Width, height * size.Height)) };
        Flight = move;
        Publish();
        if (duration is { } seconds) ExpireCursor(seconds);
    }

    public void ExpireCursor(double after)
    {
        expiry?.Cancel();
        var pending = expiry = new CancellationTokenSource();
        _ = Expire(after, pending);
    }

    async Task Expire(double after, CancellationTokenSource pending)
    {
        try { await Sleep(TimeSpan.FromSeconds(after), pending.Token); }
        catch (OperationCanceledException) { return; }
        if (pending.IsCancellationRequested) return;
        Flight = null;
        Publish();
    }

    public void ClearCursor()
    {
        expiry?.Cancel();
        expiry = null;
        Flight = null;
        Publish();
    }

    public void Cancel() => CancelInternal(null, DateTimeOffset.Now);

    public void Cancel(string reason, DateTimeOffset? at = null) => CancelInternal(reason, at ?? DateTimeOffset.Now);

    void CancelInternal(string? reason, DateTimeOffset now)
    {
        UsageResume?.TrySetCanceled();
        UsageResume = null;
        Allowance.Recover(UsageRecoveryAction.ContinueWork);
        media?.StopAssistantOnly();
        editor?.Studio.CancelExport();
        StopPackages();
        Generation = unchecked(Generation + 1);
        ClearCursor();
        CloseSide();
        bool hadWork = task != null || ActiveTaskID != null || WorkerStatusText.IsActive(Status);
        task?.Cancel();
        task = null;
        FollowUps.Clear();
        pendingCorrections.Clear();
        int idx = ActiveIndex();
        if (idx >= 0)
        {
            history[idx] = history[idx] with
            {
                Kind = TaskEntryKind.Historical,
                Status = WorkerStatus.Cancelled,
                CancellationReason = reason ?? "Cancelled",
                FinishedAt = now,
                HostTaskNote = correctionTarget?.HostTaskActive == true
                    ? $"Stopped Doom's Magic worker; host task in {correctionTarget.AppName ?? "target app"} may still be running."
                    : history[idx].HostTaskNote
            };
        }
        ActiveTaskID = null;
        if (hadWork)
        {
            progress = "";
            Status = WorkerStatus.Cancelled;
            FinishedAt = now;
            UpdatedAt = now;
        }
        Publish();
    }
}

// Only the portion that changes the shared desktop is exclusive.
// Model inference, screen reading and independent answers never wait here.
sealed class WorkLane
{
    sealed record Waiter(Guid Id, Guid? WorkerID, TaskCompletionSource Entered);

    // Cancellation can arrive from any thread, so the queue keeps its own gate.
    readonly object gate = new();
    readonly List<Waiter> waiters = new();
    bool occupied;
    int revision;
    Guid? activeWorkerID;
    Guid? lastChangedByWorkerID;
    // The entry that holds the lane, as seen by the flow inside it, so a step inside can use the
    // desktop again. Work started inside and still running after the entry left holds nothing.
    readonly AsyncLocal<long> held = new();
    long entries, holder;

    public bool Occupied { get { lock (gate) return occupied; } }
    public int Revision => Volatile.Read(ref revision);
    public Guid? ActiveWorkerID { get { lock (gate) return activeWorkerID; } }
    public Guid? LastChangedByWorkerID { get { lock (gate) return lastChangedByWorkerID; } }

    public int WaiterCount { get { lock (gate) return waiters.Count; } }
    public IReadOnlyList<Guid> WaitingWorkerIDs
    {
        get { lock (gate) return waiters.Where(waiter => waiter.WorkerID != null).Select(waiter => waiter.WorkerID!.Value).ToList(); }
    }

    public Task Run(Func<Task> operation, CancellationToken token = default) => Run(null, operation, token);

    public Task<T> Run<T>(Func<Task<T>> operation, CancellationToken token = default) => Run(null, operation, token);

    public Task Run(Guid? workerID, Func<Task> operation, CancellationToken token = default) =>
        Run(workerID, async () => { await operation(); return true; }, token);

    public async Task<T> Run<T>(Guid? workerID, Func<Task<T>> operation, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (held.Value != 0 && held.Value == Interlocked.Read(ref holder)) return await operation();
        Waiter? waiter = null;
        lock (gate)
        {
            if (occupied)
            {
                waiter = new Waiter(Guid.NewGuid(), workerID,
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                waiters.Add(waiter);
            }
            else
            {
                occupied = true;
                activeWorkerID = workerID;
            }
        }
        if (waiter != null)
        {
            using var cancelled = token.Register(() => Abandon(waiter));
            // Leaving hands the lane straight to the next waiter, so it is already ours here.
            await waiter.Entered.Task;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            long entry = Interlocked.Increment(ref entries);
            Interlocked.Exchange(ref holder, entry);
            held.Value = entry;
            return await operation();
        }
        finally
        {
            Interlocked.Exchange(ref holder, 0);
            Leave();
        }
    }

    void Abandon(Waiter waiter)
    {
        lock (gate)
        {
            if (!waiters.Remove(waiter)) return;
        }
        waiter.Entered.TrySetCanceled();
    }

    void Leave()
    {
        Waiter? next = null;
        lock (gate)
        {
            if (waiters.Count == 0)
            {
                occupied = false;
                activeWorkerID = null;
            }
            else
            {
                next = waiters[0];
                waiters.RemoveAt(0);
                activeWorkerID = next.WorkerID;
            }
        }
        next?.Entered.TrySetResult();
    }

    public int CancelWaiters(Guid workerID)
    {
        List<Waiter> cancelled;
        lock (gate)
        {
            cancelled = waiters.Where(waiter => waiter.WorkerID == workerID).ToList();
            waiters.RemoveAll(waiter => waiter.WorkerID == workerID);
        }
        foreach (var waiter in cancelled) waiter.Entered.TrySetCanceled();
        return cancelled.Count;
    }

    public void DidChangeDesktop() => Interlocked.Increment(ref revision);

    public void DidChangeDesktop(Guid by)
    {
        lock (gate)
        {
            revision += 1;
            lastChangedByWorkerID = by;
        }
    }

    public bool IsCurrent(int revision) => Revision == revision;
}
