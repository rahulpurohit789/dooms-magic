using System.Text.Json.Serialization;

namespace DoomsMagic;

enum WorkerStatus
{
    Idle,
    Queued,
    Running,
    WaitingForApproval,
    WaitingForInput,
    Paused,
    Completed,
    Cancelled,
    Failed
}

enum TaskEntryKind
{
    Current,
    Pending,
    Historical
}

enum FocusMode
{
    Automatic,
    KeepFocusInDoomsMagic
}

enum CorrectionSource
{
    Typed,
    Spoken,
    System
}

static class WorkerStatusText
{
    public static bool IsActive(WorkerStatus status) => status is WorkerStatus.Queued or WorkerStatus.Running
        or WorkerStatus.WaitingForApproval or WorkerStatus.WaitingForInput or WorkerStatus.Paused;

    public static bool IsPending(WorkerStatus status) => status is WorkerStatus.Queued
        or WorkerStatus.WaitingForApproval or WorkerStatus.WaitingForInput;

    public static string DisplayLabel(WorkerStatus status) => status switch
    {
        WorkerStatus.Idle => "Idle",
        WorkerStatus.Queued => "Queued",
        WorkerStatus.Running => "Running",
        WorkerStatus.WaitingForApproval => "Waiting for approval",
        WorkerStatus.WaitingForInput => "Waiting for input",
        WorkerStatus.Paused => "Paused",
        WorkerStatus.Completed => "Completed",
        WorkerStatus.Cancelled => "Cancelled",
        _ => "Failed"
    };
}

sealed record CorrectionTarget(
    string? AppName = null,
    string? BundleIdentifier = null,
    string? WindowTitle = null,
    uint? DisplayID = null,
    string Objective = "",
    string? Mode = null,
    bool HostTaskActive = false,
    DateTimeOffset? HostTaskStartedAt = null)
{
    [JsonIgnore]
    public string Label
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(AppName)) parts.Add(AppName);
            if (!string.IsNullOrEmpty(WindowTitle)) parts.Add(WindowTitle);
            if (!string.IsNullOrEmpty(Mode)) parts.Add(Mode);
            return parts.Count == 0 ? "Current workspace" : string.Join(" · ", parts);
        }
    }
}

sealed record WorkerCorrection(
    string Text,
    CorrectionSource Source = CorrectionSource.Typed,
    string? TargetWindow = null)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
}

sealed record FocusObservation(
    FocusMode Mode,
    string IntendedTarget,
    string? ActiveWindowBefore,
    string? ActiveWindowAfter,
    string? CharactersLandedIn,
    bool ForegroundChanged,
    bool Interfered)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
}

sealed record WorkerHistoryEntry(
    Guid WorkerID,
    string Prompt,
    WorkerStatus Status,
    TaskEntryKind Kind)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public CorrectionTarget? Target { get; init; }
    public string? LastConfirmedChange { get; init; }
    public DateTimeOffset? LastConfirmedAt { get; init; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; init; }
    public string? CancellationReason { get; init; }
    public string? HostTaskNote { get; init; }
}

sealed class TaskListQuery
{
    public static readonly TaskListQuery CurrentTasks = new("currentTasks");
    public static readonly TaskListQuery FullHistory = new("fullHistory");

    readonly string name;
    TaskListQuery(string name) { this.name = name; }
    public override string ToString() => name;

    static readonly string[] historyPatterns =
    {
        @"\b(?:everything|all tasks|what have (?:we|you) done)\b.*\b(?:so far|today|this session)\b",
        @"\b(?:show|list|give me|reconstruct)\b.*\b(?:task history|history of tasks|everything so far|today on stream)\b",
        @"^(?:task history|history list|what did (?:we|you) do so far|today on stream)$"
    };

    static readonly string[] currentPatterns =
    {
        @"\b(?:list|show|give me)\b.*\b(?:current|active|running|open|outstanding)\s+tasks?\b",
        @"\b(?:list|show)\s+(?:the\s+)?tasks\b",
        @"\bwhat\s+(?:are\s+you|is\s+doom'?s? ?magic)\s+(?:currently\s+)?(?:working on|doing right now)\b",
        @"^(?:current tasks|active tasks|tasks)$"
    };

    public static TaskListQuery? Parse(string input)
    {
        string normalized = Regex.Replace(input.Trim().ToLowerInvariant(), @"[?!.]+$", "",
            RegexOptions.CultureInvariant);
        if (normalized.Length == 0) return null;
        foreach (string pattern in historyPatterns)
            if (Regex.IsMatch(normalized, pattern, RegexOptions.CultureInvariant)) return FullHistory;
        foreach (string pattern in currentPatterns)
            if (Regex.IsMatch(normalized, pattern, RegexOptions.CultureInvariant)) return CurrentTasks;
        return null;
    }
}

sealed record TaskOverviewSnapshot(
    DateTimeOffset GeneratedAt,
    IReadOnlyList<WorkerHistoryEntry> Current,
    IReadOnlyList<WorkerHistoryEntry> Pending,
    IReadOnlyList<WorkerHistoryEntry> Historical,
    bool HistoryPending)
{
    // Equal by value, like the Mac struct: the same entries in the same order at the same moment.
    public bool Equals(TaskOverviewSnapshot? other) =>
        other != null && GeneratedAt == other.GeneratedAt && HistoryPending == other.HistoryPending &&
        Current.SequenceEqual(other.Current) && Pending.SequenceEqual(other.Pending) && Historical.SequenceEqual(other.Historical);

    public override int GetHashCode() => HashCode.Combine(GeneratedAt, HistoryPending, Current.Count, Pending.Count, Historical.Count);

    public string FormattedReport(bool includeHistory)
    {
        var lines = new List<string> { "CURRENT TASKS" };
        if (Current.Count == 0) lines.Add("- None");
        else lines.AddRange(Current.Select(Format));

        if (Pending.Count != 0 || (includeHistory && HistoryPending))
        {
            lines.Add("");
            lines.Add("PENDING");
            lines.AddRange(Pending.Select(Format));
            if (includeHistory && HistoryPending) lines.Add("- History list pending");
        }

        if (includeHistory)
        {
            lines.Add("");
            lines.Add("HISTORY");
            if (Historical.Count == 0) lines.Add("- None");
            else lines.AddRange(Historical.Select(Format));
        }

        return string.Join("\n", lines);
    }

    static string Format(WorkerHistoryEntry entry)
    {
        var parts = new List<string> { $"[{WorkerStatusText.DisplayLabel(entry.Status)}] {entry.Prompt}" };
        parts.Add(string.IsNullOrEmpty(entry.LastConfirmedChange)
            ? "confirmed: none yet" : $"confirmed: {entry.LastConfirmedChange}");
        if (!string.IsNullOrEmpty(entry.CancellationReason)) parts.Add($"reason: {entry.CancellationReason}");
        if (!string.IsNullOrEmpty(entry.HostTaskNote)) parts.Add($"note: {entry.HostTaskNote}");
        return "- " + string.Join(" | ", parts);
    }
}

abstract record WorkerRouteDecision
{
    public sealed record QueryTasks(TaskListQuery Query, bool KeepRunning) : WorkerRouteDecision;
    public sealed record CorrectWorker(Worker Worker, WorkerCorrection Correction) : WorkerRouteDecision;
    public sealed record RunOnWorker(Worker Worker, string Prompt, bool Spawned) : WorkerRouteDecision;
    /// The selected assistant is busy: the request waits its turn there.
    public sealed record Wait(Worker Worker, string Prompt) : WorkerRouteDecision;
    /// The request was not taken, with the reason to show.
    public sealed record Refuse(string Reason) : WorkerRouteDecision;
}

sealed class WorkerCoordinator
{
    /// At most this many assistants at once: the first and two more.
    public const int MaxAssistants = 3;
    /// At most this many requests wait for one busy assistant.
    public const int MaxWaiting = 3;
    public const string AtCapacity = "Three assistants are already working. Wait for one to finish or stop one.";
    public const string QueueFull = "Already 3 requests waiting. Wait or say stop.";

    readonly List<Worker> workers = new();
    readonly List<WorkerHistoryEntry> archive = new();
    FocusMode focusMode = FocusMode.Automatic;

    /// Raised after the team, the selection or the overview changes.
    public event Action? Changed;

    public IReadOnlyList<Worker> Workers => workers;
    public Guid? SelectedID { get; private set; }
    public FocusMode FocusMode
    {
        get => focusMode;
        set { focusMode = value; Changed?.Invoke(); }
    }
    public IReadOnlyList<WorkerHistoryEntry> Archive => archive;
    public string? OverviewNote { get; private set; }
    public bool HistoryReconstructionPending { get; private set; }
    public Worker Standby { get; private set; } = new();

    public Worker? Selected => SelectedID is { } id ? workers.FirstOrDefault(worker => worker.Id == id) : null;

    public Worker Current => Selected ?? Standby;

    public IReadOnlyList<Worker> Assistants => workers.Count == 0 ? new[] { Standby } : workers;

    public bool HasRunningWorkers => workers.Any(worker => worker.Running || WorkerStatusText.IsActive(worker.Status));

    public Worker? Worker(Guid id) => workers.FirstOrDefault(worker => worker.Id == id);

    public Worker SpawnWorker(Worker? forking = null, bool select = true)
    {
        Worker worker;
        if (workers.Count == 0)
        {
            worker = Standby;
            Standby = new Worker();
        }
        else worker = new Worker();
        worker.FocusMode = FocusMode;
        if (forking != null) worker.Fork(forking);
        workers.Add(worker);
        if (select) SelectedID = worker.Id;
        Changed?.Invoke();
        return worker;
    }

    public void Select(Worker worker)
    {
        if (!workers.Any(item => item.Id == worker.Id)) return;
        SelectedID = worker.Id;
        Changed?.Invoke();
    }

    public WorkerRouteDecision Route(
        string input,
        Guid? targetWorkerID = null,
        CorrectionSource source = CorrectionSource.Typed,
        bool asCorrection = false,
        string? activeWindow = null,
        DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        var assignment = new Assignment(input);

        if (TaskListQuery.Parse(assignment.Prompt) is { } query)
            return new WorkerRouteDecision.QueryTasks(query, assignment.KeepExistingRunning || HasRunningWorkers);

        if (targetWorkerID is { } targetID && Worker(targetID) is { } target)
        {
            if (asCorrection || target.Running || WorkerStatusText.IsActive(target.Status))
            {
                if (target.EnqueueCorrection(assignment.Prompt, source, activeWindow, now) is { } correction)
                    return new WorkerRouteDecision.CorrectWorker(target, correction);
            }
            SelectedID = target.Id;
            Changed?.Invoke();
            return new WorkerRouteDecision.RunOnWorker(target, assignment.Prompt, false);
        }

        if (asCorrection && Selected is { } active && (active.Running || WorkerStatusText.IsActive(active.Status)))
        {
            if (active.EnqueueCorrection(assignment.Prompt, source, activeWindow, now) is { } correction)
                return new WorkerRouteDecision.CorrectWorker(active, correction);
        }

        if (!assignment.Parallel && Selected is { } selected)
        {
            if (!selected.Running && !WorkerStatusText.IsActive(selected.Status))
                return new WorkerRouteDecision.RunOnWorker(selected, assignment.Prompt, false);
            if (selected.Waiting.Count >= MaxWaiting) return new WorkerRouteDecision.Refuse(QueueFull);
            selected.Waiting.Add(new WaitingRequest(input, false, null));
            return new WorkerRouteDecision.Wait(selected, assignment.Prompt);
        }

        if (Workers.Count >= MaxAssistants)
        {
            if (Workers.Skip(1).LastOrDefault(worker => !worker.Running && !WorkerStatusText.IsActive(worker.Status)) is not { } free)
                return new WorkerRouteDecision.Refuse(AtCapacity);
            SelectedID = free.Id;
            Changed?.Invoke();
            return new WorkerRouteDecision.RunOnWorker(free, assignment.Prompt, false);
        }
        var spawned = SpawnWorker(Selected, true);
        return new WorkerRouteDecision.RunOnWorker(spawned, assignment.Prompt, true);
    }

    public void CancelWorker(
        Guid workerID,
        string? reason = null,
        WorkLane? inputLane = null,
        WorkLane? editorLane = null,
        DateTimeOffset? at = null)
    {
        inputLane?.CancelWaiters(workerID);
        editorLane?.CancelWaiters(workerID);
        if (Worker(workerID) is not { } target) return;
        if (reason != null) target.Cancel(reason, at);
        else target.Cancel();
    }

    public void RemoveWorker(
        Guid workerID,
        string? reason = null,
        WorkLane? inputLane = null,
        WorkLane? editorLane = null,
        DateTimeOffset? at = null)
    {
        CancelWorker(workerID, reason, inputLane, editorLane, at);
        if (Worker(workerID) is { } target) ArchiveEntries(target);
        workers.RemoveAll(worker => worker.Id == workerID);
        if (SelectedID == workerID) SelectedID = workers.LastOrDefault()?.Id;
        Changed?.Invoke();
    }

    public void StopAll(
        string? reason = null,
        WorkLane? inputLane = null,
        WorkLane? editorLane = null,
        DateTimeOffset? at = null)
    {
        foreach (var worker in workers)
        {
            worker.Waiting.Clear();
            inputLane?.CancelWaiters(worker.Id);
            editorLane?.CancelWaiters(worker.Id);
            if (reason != null) worker.Cancel(reason, at);
            else worker.Cancel();
            ArchiveEntries(worker);
        }
        workers.Clear();
        SelectedID = null;
        Changed?.Invoke();
    }

    public void SetHistoryReconstructionPending(bool pending)
    {
        HistoryReconstructionPending = pending;
        Changed?.Invoke();
    }

    public void SetOverviewNote(string? note)
    {
        OverviewNote = note;
        Changed?.Invoke();
    }

    // Clearing the on-screen overview note never cancels or stops active workers.
    public void ClearOverviewNote()
    {
        OverviewNote = null;
        Changed?.Invoke();
    }

    public TaskOverviewSnapshot Snapshot(DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        var currentEntries = new List<WorkerHistoryEntry>();
        var pendingEntries = new List<WorkerHistoryEntry>();
        var historicalEntries = new List<WorkerHistoryEntry>(archive);

        foreach (var worker in workers)
        {
            foreach (var entry in worker.History)
            {
                switch (entry.Kind)
                {
                    case TaskEntryKind.Current:
                        if (WorkerStatusText.IsPending(entry.Status)) pendingEntries.Add(entry);
                        else currentEntries.Add(entry);
                        break;
                    case TaskEntryKind.Pending:
                        pendingEntries.Add(entry);
                        break;
                    default:
                        historicalEntries.Add(entry);
                        break;
                }
            }
            foreach (var correction in worker.PendingCorrections)
            {
                pendingEntries.Add(new WorkerHistoryEntry(worker.Id, $"Correction: {correction.Text}",
                    WorkerStatus.Queued, TaskEntryKind.Pending)
                {
                    Id = correction.Id,
                    Target = worker.CorrectionTarget,
                    LastConfirmedChange = worker.LastConfirmedChange,
                    LastConfirmedAt = worker.LastConfirmedAt,
                    StartedAt = correction.CreatedAt
                });
            }
            foreach (string followUp in worker.FollowUps)
            {
                pendingEntries.Add(new WorkerHistoryEntry(worker.Id, $"Follow-up: {followUp}",
                    WorkerStatus.Queued, TaskEntryKind.Pending)
                {
                    Target = worker.CorrectionTarget,
                    LastConfirmedChange = worker.LastConfirmedChange,
                    LastConfirmedAt = worker.LastConfirmedAt,
                    StartedAt = worker.UpdatedAt ?? now
                });
            }
        }

        return new TaskOverviewSnapshot(
            now,
            currentEntries.OrderBy(entry => entry.StartedAt).ToList(),
            pendingEntries.OrderBy(entry => entry.StartedAt).ToList(),
            historicalEntries.OrderBy(entry => entry.FinishedAt ?? entry.StartedAt).ToList(),
            HistoryReconstructionPending);
    }

    void ArchiveEntries(Worker worker)
    {
        var existingIDs = archive.Select(entry => entry.Id).ToHashSet();
        foreach (var entry in worker.History)
        {
            if (existingIDs.Contains(entry.Id)) continue;
            archive.Add(entry.Kind == TaskEntryKind.Historical ? entry : entry with { Kind = TaskEntryKind.Historical });
        }
    }
}
