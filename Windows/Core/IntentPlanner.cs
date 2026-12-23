using System.Globalization;
using ToolSurface = DoomsMagic.PlannerCapabilities.ToolSurface;

namespace DoomsMagic;

// Value comparison for the collections the planning records carry, so two
// decisions with the same content compare equal as they do on the Mac.
file static class Same
{
    public static bool Seq<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        ReferenceEquals(a, b) || (a != null && b != null && a.SequenceEqual(b));

    public static bool Set<T>(IReadOnlyCollection<T>? a, IReadOnlyCollection<T>? b) =>
        ReferenceEquals(a, b) || (a != null && b != null && a.Count == b.Count && a.All(b.Contains));

    public static bool Dict<TKey, TValue>(IReadOnlyDictionary<TKey, TValue>? a, IReadOnlyDictionary<TKey, TValue>? b)
        where TKey : notnull
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        foreach (var pair in a)
            if (!b.TryGetValue(pair.Key, out var value) || !EqualityComparer<TValue>.Default.Equals(pair.Value, value))
                return false;
        return true;
    }

    public static string Raw<T>(T value) where T : struct, Enum
    {
        string name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}

// MARK: - Capabilities & Tool Selection

sealed record PlannerCapabilities
{
    public enum ToolSurface
    {
        DirectApp,
        NamedControl,
        Tools,
        MovieEdit,
        Vision,
        BrowserSearch,
        DraftComposer,
        CanvasPaint,
        ChartEdit
    }

    public bool HasModel { get; init; }
    public bool UsesScreen { get; init; }
    public bool AllowActions { get; init; }
    public bool ScreenPermissionGranted { get; init; }
    public bool AccessibilityGranted { get; init; }
    public IReadOnlySet<ToolSurface> AvailableTools { get; init; }

    public PlannerCapabilities(
        bool hasModel = true,
        bool usesScreen = true,
        bool allowActions = true,
        bool screenPermissionGranted = true,
        bool accessibilityGranted = true,
        IEnumerable<ToolSurface>? availableTools = null)
    {
        HasModel = hasModel;
        UsesScreen = usesScreen;
        AllowActions = allowActions;
        ScreenPermissionGranted = screenPermissionGranted;
        AccessibilityGranted = accessibilityGranted;
        AvailableTools = new HashSet<ToolSurface>(availableTools ?? Enum.GetValues<ToolSurface>());
    }

    /// A missing profile is the offline preview.
    public static PlannerCapabilities From(
        Profile? settings,
        bool screenPermissionGranted,
        bool accessibilityGranted,
        IEnumerable<ToolSurface>? extraTools = null)
    {
        settings ??= Profile.Offline;
        bool demo = settings.Kind == Profile.Demo;
        bool local = demo || settings.Kind == Profile.Tools;
        bool usesScreen = settings.UsesScreen;
        bool allowActions = settings.AllowActions;
        var tools = new HashSet<ToolSurface> { ToolSurface.DirectApp };
        if (local || (usesScreen && allowActions && accessibilityGranted))
        {
            tools.Add(ToolSurface.NamedControl);
            tools.Add(ToolSurface.Tools);
            tools.Add(ToolSurface.ChartEdit);
        }
        if (local) tools.Add(ToolSurface.MovieEdit);
        if (!demo && usesScreen && screenPermissionGranted)
        {
            tools.Add(ToolSurface.Vision);
            tools.Add(ToolSurface.BrowserSearch);
            tools.Add(ToolSurface.DraftComposer);
            tools.Add(ToolSurface.CanvasPaint);
        }
        if (extraTools != null) tools.UnionWith(extraTools);
        return new PlannerCapabilities(
            hasModel: !demo,
            usesScreen: usesScreen,
            allowActions: allowActions,
            screenPermissionGranted: screenPermissionGranted,
            accessibilityGranted: accessibilityGranted,
            availableTools: tools);
    }

    public bool CanExecuteDesktopActions => AllowActions && AccessibilityGranted;

    public bool CanObserveScreen => UsesScreen && ScreenPermissionGranted;

    public bool Equals(PlannerCapabilities? other) =>
        other != null && HasModel == other.HasModel && UsesScreen == other.UsesScreen
        && AllowActions == other.AllowActions && ScreenPermissionGranted == other.ScreenPermissionGranted
        && AccessibilityGranted == other.AccessibilityGranted && Same.Set(AvailableTools, other.AvailableTools);

    public override int GetHashCode() =>
        HashCode.Combine(HasModel, UsesScreen, AllowActions, ScreenPermissionGranted, AccessibilityGranted, AvailableTools.Count);
}

// MARK: - Candidates, Sources & Selection Trail

enum CandidateKind
{
    Contact,
    Source,
    Control,
    Window,
    Document,
    Other
}

sealed record CandidateOption(string Id, string Label, string? Detail = null, CandidateKind Kind = CandidateKind.Other)
{
    public string ResolvedValue => Detail is { Length: > 0 } ? $"{Label} <{Detail}>" : Label;

    public static string PluralLabel(CandidateKind kind) => kind switch
    {
        CandidateKind.Contact => "contacts",
        CandidateKind.Source => "sources",
        CandidateKind.Control => "controls",
        CandidateKind.Window => "windows",
        CandidateKind.Document => "documents",
        _ => "options"
    };
}

abstract record SelectionEvent
{
    public sealed record Populated(CandidateOption Option) : SelectionEvent;
    public sealed record Removed(CandidateOption Option) : SelectionEvent;
    public sealed record Clarified(string Question, IReadOnlyList<string> CandidateIDs) : SelectionEvent
    {
        public bool Equals(Clarified? other) =>
            other != null && Question == other.Question && Same.Seq(CandidateIDs, other.CandidateIDs);
        public override int GetHashCode() => HashCode.Combine(Question, CandidateIDs.Count);
    }
    public sealed record Selected(CandidateOption Option) : SelectionEvent;
    public sealed record Rejected(CandidateOption Option) : SelectionEvent;
    public sealed record StoppedWithDraft(string Recipient) : SelectionEvent;
}

sealed record ClarificationRequest(
    CandidateKind Kind,
    string Query,
    string Question,
    IReadOnlyList<CandidateOption> Candidates,
    CandidateOption? Preliminary,
    bool RemovedPreliminary)
{
    public bool Equals(ClarificationRequest? other) =>
        other != null && Kind == other.Kind && Query == other.Query && Question == other.Question
        && Same.Seq(Candidates, other.Candidates) && Preliminary == other.Preliminary
        && RemovedPreliminary == other.RemovedPreliminary;

    public override int GetHashCode() => HashCode.Combine(Kind, Query, Question, Candidates.Count, Preliminary, RemovedPreliminary);
}

sealed record SourceCandidate
{
    public string Id { get; }
    public string Title { get; }
    public string Url { get; }
    public IReadOnlyList<string> Sections { get; }

    public SourceCandidate(string id, string title, string url = "", IReadOnlyList<string>? sections = null)
    {
        Id = id;
        Title = title;
        Url = url;
        Sections = sections ?? Array.Empty<string>();
    }

    public bool Equals(SourceCandidate? other) =>
        other != null && Id == other.Id && Title == other.Title && Url == other.Url && Same.Seq(Sections, other.Sections);

    public override int GetHashCode() => HashCode.Combine(Id, Title, Url, Sections.Count);
}

sealed record SourceExtraction(string Title, string Url, string RelevantParagraph, IReadOnlyList<string> Distinctions)
{
    public bool Equals(SourceExtraction? other) =>
        other != null && Title == other.Title && Url == other.Url && RelevantParagraph == other.RelevantParagraph
        && Same.Seq(Distinctions, other.Distinctions);

    public override int GetHashCode() => HashCode.Combine(Title, Url, RelevantParagraph, Distinctions.Count);
}

// MARK: - Planning Context & Incremental State

enum ExecutionMode
{
    Guidance,
    Execution
}

enum ReferentKind
{
    Recipient,
    TargetApp,
    TargetObject,
    Property,
    StoppingCriterion,
    SourceQuery,
    LastAnswer,
    DraftState
}

sealed record PendingWait(string App, string Reason, string? ResumeGoal = null, bool Ready = false);

/// The Mac's `PlanStage.Status`. A record cannot hold a type and a property with one name.
enum PlanStageStatus
{
    Pending,
    Active,
    Interrupted,
    Completed
}

sealed record PlanStage(
    string Id,
    string Title,
    PlanStageStatus Status = PlanStageStatus.Pending,
    string? InterruptionReason = null);

/// Stages change in place. Copy with `with { }` to keep an independent plan.
sealed record IncrementalPlan
{
    public string Goal { get; }
    public ToolSurface Surface { get; }
    public List<PlanStage> Stages { get; set; }

    public IncrementalPlan(string goal, ToolSurface surface, IEnumerable<PlanStage> stages)
    {
        Goal = goal;
        Surface = surface;
        Stages = stages.ToList();
    }

    IncrementalPlan(IncrementalPlan other)
    {
        Goal = other.Goal;
        Surface = other.Surface;
        Stages = other.Stages.ToList();
    }

    public PlanStage? CurrentStage =>
        Stages.FirstOrDefault(s => s.Status is PlanStageStatus.Active or PlanStageStatus.Interrupted)
        ?? Stages.FirstOrDefault(s => s.Status == PlanStageStatus.Pending);

    public int CompletedCount => Stages.Count(s => s.Status == PlanStageStatus.Completed);

    public bool IsComplete => Stages.Count != 0 && Stages.All(s => s.Status == PlanStageStatus.Completed);

    public PlanStage? BeginNextStage()
    {
        int activeIndex = Stages.FindIndex(s => s.Status == PlanStageStatus.Active);
        if (activeIndex >= 0) return Stages[activeIndex];
        int nextIndex = Stages.FindIndex(s => s.Status == PlanStageStatus.Pending);
        if (nextIndex < 0) return null;
        Stages[nextIndex] = Stages[nextIndex] with { Status = PlanStageStatus.Active };
        return Stages[nextIndex];
    }

    public PlanStage? CompleteCurrentStage()
    {
        int index = Stages.FindIndex(s => s.Status == PlanStageStatus.Active);
        if (index < 0) return null;
        Stages[index] = Stages[index] with { Status = PlanStageStatus.Completed, InterruptionReason = null };
        return BeginNextStage();
    }

    public void InterruptCurrentStage(string reason)
    {
        int index = Stages.FindIndex(s => s.Status == PlanStageStatus.Active);
        if (index < 0) return;
        Stages[index] = Stages[index] with { Status = PlanStageStatus.Interrupted, InterruptionReason = reason };
    }

    public PlanStage? ResumeInterruptedStage()
    {
        int index = Stages.FindIndex(s => s.Status == PlanStageStatus.Interrupted);
        if (index < 0) return CurrentStage;
        Stages[index] = Stages[index] with { Status = PlanStageStatus.Active, InterruptionReason = null };
        return Stages[index];
    }

    public bool Equals(IncrementalPlan? other) =>
        other != null && Goal == other.Goal && Surface == other.Surface && Same.Seq(Stages, other.Stages);

    public override int GetHashCode() => HashCode.Combine(Goal, Surface, Stages.Count);
}

/// What one worker remembers between turns. The planner changes it in place;
/// `Forked()` and `with { }` give an independent copy.
sealed record PlanContext
{
    public string? ActiveGoal { get; set; }
    public ExecutionMode Mode { get; set; } = ExecutionMode.Execution;
    public Dictionary<string, string> Constraints { get; set; } = new();
    public Dictionary<ReferentKind, string> Referents { get; set; } = new();
    public ClarificationRequest? PendingClarification { get; set; }
    public List<CandidateOption> LastCandidates { get; set; } = new();
    public CandidateOption? LastSelectedCandidate { get; set; }
    public HashSet<string> RejectedCandidateIDs { get; set; } = new();
    public HashSet<string> RejectedLabels { get; set; } = new();
    public List<SelectionEvent> SelectionTrail { get; set; } = new();
    public PendingWait? WaitingOn { get; set; }
    public IncrementalPlan? IncrementalPlan { get; set; }
    public bool ReadOnlySourceLookup { get; set; }
    public bool DraftOnly { get; set; }
    public int TurnCount { get; set; }

    public PlanContext() { }

    PlanContext(PlanContext other)
    {
        ActiveGoal = other.ActiveGoal;
        Mode = other.Mode;
        Constraints = new(other.Constraints);
        Referents = new(other.Referents);
        PendingClarification = other.PendingClarification;
        LastCandidates = new(other.LastCandidates);
        LastSelectedCandidate = other.LastSelectedCandidate;
        RejectedCandidateIDs = new(other.RejectedCandidateIDs);
        RejectedLabels = new(other.RejectedLabels);
        SelectionTrail = new(other.SelectionTrail);
        WaitingOn = other.WaitingOn;
        IncrementalPlan = other.IncrementalPlan is { } plan ? plan with { } : null;
        ReadOnlySourceLookup = other.ReadOnlySourceLookup;
        DraftOnly = other.DraftOnly;
        TurnCount = other.TurnCount;
    }

    public PlanContext Forked() => this with { PendingClarification = null };

    public bool Equals(PlanContext? other) =>
        other != null && ActiveGoal == other.ActiveGoal && Mode == other.Mode
        && Same.Dict(Constraints, other.Constraints) && Same.Dict(Referents, other.Referents)
        && PendingClarification == other.PendingClarification && Same.Seq(LastCandidates, other.LastCandidates)
        && LastSelectedCandidate == other.LastSelectedCandidate
        && Same.Set(RejectedCandidateIDs, other.RejectedCandidateIDs) && Same.Set(RejectedLabels, other.RejectedLabels)
        && Same.Seq(SelectionTrail, other.SelectionTrail) && WaitingOn == other.WaitingOn
        && IncrementalPlan == other.IncrementalPlan && ReadOnlySourceLookup == other.ReadOnlySourceLookup
        && DraftOnly == other.DraftOnly && TurnCount == other.TurnCount;

    public override int GetHashCode() => HashCode.Combine(ActiveGoal, Mode, Constraints.Count, Referents.Count, TurnCount);
}

// MARK: - Typed Decisions for Session

/// The Mac's `Plan.ModeShift`.
enum PlanModeShift
{
    None,
    GuidanceToExecution,
    ExecutionToGuidance
}

sealed record Plan(
    string Prompt,
    bool Parallel,
    ExecutionMode Mode,
    PlanModeShift ModeShift,
    bool ClearGuidanceOverlay,
    ToolSurface Tool,
    IReadOnlyDictionary<string, string> Constraints,
    IReadOnlyDictionary<ReferentKind, string> Referents,
    bool DraftOnly,
    bool ReadOnlyLookup,
    IncrementalPlan? IncrementalPlan,
    SourceExtraction? SourceExtraction)
{
    public bool Equals(Plan? other) =>
        other != null && Prompt == other.Prompt && Parallel == other.Parallel && Mode == other.Mode
        && ModeShift == other.ModeShift && ClearGuidanceOverlay == other.ClearGuidanceOverlay && Tool == other.Tool
        && Same.Dict(Constraints, other.Constraints) && Same.Dict(Referents, other.Referents)
        && DraftOnly == other.DraftOnly && ReadOnlyLookup == other.ReadOnlyLookup
        && IncrementalPlan == other.IncrementalPlan && SourceExtraction == other.SourceExtraction;

    public override int GetHashCode() => HashCode.Combine(Prompt, Parallel, Mode, ModeShift, Tool, Constraints.Count, Referents.Count);
}

/// The Mac's `PlanRevision.Kind`.
enum PlanRevisionKind
{
    ConstraintChange,
    WrongTargetCorrection,
    RelativeFollowUp,
    CriterionNarrowing
}

sealed record PlanRevision(
    PlanRevisionKind Kind,
    string Prompt,
    IReadOnlyDictionary<string, string> PreservedConstraints,
    IReadOnlyDictionary<string, string> UpdatedConstraints,
    IReadOnlyList<string> RemovedConstraints,
    CandidateOption? SelectedCandidate,
    CandidateOption? RejectedCandidate,
    string? ResolvedReferent,
    Plan Plan)
{
    public bool Equals(PlanRevision? other) =>
        other != null && Kind == other.Kind && Prompt == other.Prompt
        && Same.Dict(PreservedConstraints, other.PreservedConstraints)
        && Same.Dict(UpdatedConstraints, other.UpdatedConstraints)
        && Same.Seq(RemovedConstraints, other.RemovedConstraints)
        && SelectedCandidate == other.SelectedCandidate && RejectedCandidate == other.RejectedCandidate
        && ResolvedReferent == other.ResolvedReferent && Plan == other.Plan;

    public override int GetHashCode() => HashCode.Combine(Kind, Prompt, ResolvedReferent, Plan);
}

sealed record MishearingRecovery(
    string Acknowledgement,
    string OriginalReply,
    string Query,
    ToolSurface Tool,
    bool AllowWorkspaceEdits,
    SourceExtraction? SourceExtraction);

sealed record WaitRedirect(
    PendingWait WaitingOn,
    string AlternateGoal,
    ToolSurface Tool,
    IncrementalPlan? IncrementalPlan,
    bool BackgroundRemainsIndependent);

sealed record FallbackHint(ExecutionMode Mode, string Suggestion);

abstract record PlanDecision
{
    public sealed record Execute(Plan Plan) : PlanDecision;
    public sealed record Guide(Plan Plan) : PlanDecision;
    public sealed record Clarify(ClarificationRequest Request) : PlanDecision;
    public sealed record Revise(PlanRevision Revision) : PlanDecision;
    public sealed record RecoverMishearing(MishearingRecovery Recovery) : PlanDecision;
    public sealed record RedirectAroundWait(WaitRedirect Redirect) : PlanDecision;
    public sealed record HoldForReview(string Reason, string DraftSummary, Plan Plan) : PlanDecision;
    public sealed record DenyAccess(string Requirement, FallbackHint? Fallback) : PlanDecision;
    public sealed record DeferCancellation(string RawInput) : PlanDecision;
}

// MARK: - IntentPlanner

static class IntentPlanner
{
    public static readonly IReadOnlySet<string> CancellationCommands = new HashSet<string>
    {
        "stop", "cancel", "abort", "disconnect", "never mind", "nevermind", "stop listening", "quit"
    };

    // The Mac grammars run on ICU. These come close to its whitespace class, its dot, its end of text and its
    // word boundary: .NET's \s and these line ends cover what ICU's do for spoken and typed requests, though the
    // two engines are not identical for every code point.
    const string S = @"\s";
    const string Dot = @"[^\n\v\f\r\u0085\u2028\u2029]";
    const string End = @"(?=(?:\r\n|[\n\v\f\r\u0085\u2028\u2029])?\z)";
    const string Sep = @"[,.\s]";
    const string W = @"[\p{L}\p{M}\p{Nd}\p{Nl}\p{Pc}‌‍]";
    const string B = "(?:(?<=" + W + ")(?!" + W + ")|(?<!" + W + ")(?=" + W + "))";
    const RegexOptions Options = RegexOptions.CultureInvariant;

    static readonly Regex criterionPattern = new(
        "(?i)^(?:no" + Sep + "+)?(?:pause|stop|find|seek)(?:" + S + "+it)?" + S + "+(when " + Dot + "+|where " + Dot + "+)" + End,
        Options);
    static readonly Regex relativePattern = new(
        "(?i)^(?:go" + S + @"+)?(\d+|ten|five|twenty|one|two|three|four)" + S + "+(more|less|higher|lower|bigger|smaller)" + End,
        Options);
    static readonly Regex recipientPattern = new(
        "(?i)^(?:please" + S + "+)?(?:write|email|mail|draft|address|send)" + S + "+(?:it|this|an email|a draft|a message)?"
        + S + "*to" + S + "+([A-Za-z][A-Za-z0-9._ -]{0,40})[.!?]*" + End,
        Options);
    static readonly Regex[] sourcePrefixes =
    {
        new("(?i)^no" + Sep + "+i" + S + "+asked" + S + "+(?:about|you" + S + "+to" + S + "+check)" + S + "+", Options),
        new("(?i)^you" + S + "+misheard(?:" + S + @"+me)?[,.\s—–-]*(?:check|please" + S + "+check)?" + S + "*", Options),
        new("(?i)^i" + S + "+meant" + S + "+(?:check|look" + S + "+up)" + S + "+", Options),
        new("(?i)^(?:please" + S + "+)?(?:check|look" + S + "+up|verify)" + S + "+", Options)
    };

    public static PlanDecision Plan(
        string input,
        PlanContext context,
        PlannerCapabilities capabilities,
        IReadOnlyList<CandidateOption>? candidates = null,
        string workspaceSummary = "",
        IReadOnlyList<SourceCandidate>? availableSources = null,
        string? lastReply = null)
    {
        candidates ??= Array.Empty<CandidateOption>();
        availableSources ??= Array.Empty<SourceCandidate>();
        string trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            return new PlanDecision.Clarify(new ClarificationRequest(
                Kind: CandidateKind.Other,
                Query: "",
                Question: "What would you like me to do?",
                Candidates: Array.Empty<CandidateOption>(),
                Preliminary: null,
                RemovedPreliminary: false));
        }

        // Leave cancellation strictly to the interruption handling.
        string bareNormalized = NormalizedPhrase(trimmed);
        if (CancellationCommands.Contains(bareNormalized))
            return new PlanDecision.DeferCancellation(trimmed);

        var assignment = new Assignment(trimmed);
        string prompt = assignment.Prompt;
        string normalized = NormalizedPhrase(prompt);
        if (CancellationCommands.Contains(normalized))
            return new PlanDecision.DeferCancellation(trimmed);

        if (lastReply is { Length: > 0 })
            context.Referents[ReferentKind.LastAnswer] = lastReply;
        context.TurnCount += 1;

        // 1. Resolve an active clarification if one is pending.
        if (context.PendingClarification is { } pending
            && ResolveClarification(prompt, normalized, pending, assignment.Parallel, context, capabilities) is { } resolved)
            return resolved;

        // 2. Handle post-selection wrong-target correction ("no, the other one", "wrong chart").
        if (IsWrongTargetCorrection(normalized))
            return HandleWrongTargetCorrection(prompt, normalized, assignment.Parallel, context, capabilities, candidates);

        // 3. Detect mishearing recovery & source consultation.
        if (EvaluateMishearingOrSourceLookup(prompt, normalized, assignment.Parallel, context, capabilities,
                workspaceSummary, availableSources) is { } recovery)
            return recovery;

        // 4. Redirect around a pending wait / update and plan incremental painting.
        if (EvaluateWaitRedirect(prompt, normalized, context, capabilities) is { } redirect)
            return redirect;

        // 5. Handle draft / recipient requests with ambiguity detection.
        if (EvaluateRecipientDraft(prompt, normalized, assignment.Parallel, context, capabilities, candidates) is { } draftDecision)
            return draftDecision;

        // 6. Narrowing a stopping criterion ("No, pause it when he's on stage").
        if (EvaluateCriterionNarrowing(prompt, normalized, assignment.Parallel, context, capabilities) is { } narrowing)
            return narrowing;

        // 7. Relative follow-up reusing retained referents ("Go ten more").
        if (EvaluateRelativeFollowUp(prompt, normalized, assignment.Parallel, context, capabilities) is { } relative)
            return relative;

        // 8. Partial constraint revision ("Keep the bar chart, but put the legend on the right").
        if (EvaluateConstraintRevision(prompt, normalized, assignment.Parallel, context, capabilities) is { } revision)
            return revision;

        // 9. Guidance vs execution requests.
        if (IsGuidanceRequest(normalized))
            return BuildGuidanceDecision(prompt, normalized, assignment.Parallel, context, capabilities);

        // 10. General execution with mode-shift detection, constraint extraction & tool selection.
        return BuildExecutionDecision(prompt, normalized, assignment.Parallel, context, capabilities, candidates);
    }

    // MARK: - Wait Readiness

    public static PendingWait? MarkWaitReady(PlanContext context)
    {
        if (context.WaitingOn is not { } wait) return null;
        wait = wait with { Ready = true };
        context.WaitingOn = wait;
        return wait;
    }

    // MARK: - Mishearing & Source Extraction Helpers

    public static bool IsLikelyMishearing(string query, string reply)
    {
        string q = NormalizedPhrase(query);
        string r = NormalizedPhrase(reply);
        if (q.Length == 0 || r.Length == 0) return false;

        string[] drawingTerms = { "shade", "fill", "undo", "undid", "brush", "canvas", "sample", "sampled", "color", "stroke", "paint" };
        string[] lookupTerms = { "availability", "available", "eu", "europe", "region", "access", "launch", "plan", "seat", "pro", "business", "price", "eligible", "eligibility" };

        bool queryIsLookup = lookupTerms.Any(term => ContainsWord(q, term));
        bool replyMentionsDrawing = drawingTerms.Any(term => ContainsWord(r, term));
        bool replyMentionsLookup = lookupTerms.Any(term => ContainsWord(r, term));

        if (queryIsLookup && replyMentionsDrawing && !replyMentionsLookup) return true;

        var queryTokens = ContentTokens(q);
        var replyTokens = ContentTokens(r);
        if (queryTokens.Count == 0) return false;
        return !queryTokens.Overlaps(replyTokens) && replyMentionsDrawing;
    }

    public static SourceExtraction? ExtractSourceAnswer(string query, SourceCandidate source)
    {
        var tokens = ContentTokens(NormalizedPhrase(query));
        if (source.Sections.Count == 0) return null;

        string? bestSection = null;
        int bestScore = 0;
        foreach (string section in source.Sections)
        {
            var sectionTokens = ContentTokens(NormalizedPhrase(section));
            int overlap = tokens.Count(sectionTokens.Contains);
            int bonus = (ContainsIgnoringCase(section, "availability") ? 2 : 0)
                + (ContainsIgnoringCase(section, "EU") || ContainsIgnoringCase(section, "Europe") ? 2 : 0);
            int score = overlap + bonus;
            if (bestSection == null || score > bestScore)
            {
                bestSection = section;
                bestScore = score;
            }
        }

        if (bestSection == null || bestScore <= 0) return null;

        return new SourceExtraction(
            Title: source.Title,
            Url: source.Url,
            RelevantParagraph: bestSection,
            Distinctions: ExtractDistinctions(bestSection));
    }

    // MARK: - Prompt Directive for Weak Models

    public static string PromptDirective(PlanContext context, PlanDecision decision)
    {
        var lines = new List<string>
        {
            "Mode: " + (context.Mode == ExecutionMode.Guidance
                ? "GUIDE ONLY (point/highlight only, never click or type)"
                : "EXECUTE")
        };
        if (context.ActiveGoal is { } goal)
            lines.Add($"Active goal: {goal}");
        if (context.Constraints.Count != 0)
        {
            var pairs = context.Constraints.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => $"{k}={context.Constraints[k]}");
            lines.Add($"Constraints (preserve unless changed): {string.Join(", ", pairs)}");
        }
        if (context.Referents.Count != 0)
        {
            var refs = context.Referents.Keys
                .OrderBy(Same.Raw, StringComparer.Ordinal)
                .Where(key => key != ReferentKind.LastAnswer)
                .Select(key => $"{Same.Raw(key)}={context.Referents[key]}")
                .ToList();
            if (refs.Count != 0)
                lines.Add($"Referents: {string.Join(", ", refs)}");
        }
        if (context.RejectedLabels.Count != 0)
            lines.Add($"Rejected targets (do not select): {string.Join(", ", context.RejectedLabels.OrderBy(l => l, StringComparer.Ordinal))}");
        if (context.DraftOnly)
            lines.Add("Safety: Stop with a draft. Do not send or submit.");
        if (context.ReadOnlySourceLookup)
            lines.Add("Safety: Source lookup only. Do not edit any active canvas or document.");
        if (decision is PlanDecision.RedirectAroundWait { Redirect: var redirect })
            lines.Add($"Background wait: {redirect.WaitingOn.App} ({redirect.WaitingOn.Reason}). Focus on {redirect.AlternateGoal}.");
        return string.Join("\n", lines);
    }

    // MARK: - Internal Planning Stages

    static PlanDecision? ResolveClarification(
        string prompt,
        string normalized,
        ClarificationRequest pending,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        var candidates = pending.Candidates;
        if (candidates.Count == 0) return null;

        // Rejection / "the other one" while clarifying
        if (IsWrongTargetCorrection(normalized) || normalized.Contains("other one", StringComparison.Ordinal)
            || normalized.StartsWith("the other", StringComparison.Ordinal))
        {
            var excluded = pending.Preliminary ?? context.LastSelectedCandidate;
            if (excluded != null)
            {
                context.RejectedCandidateIDs.Add(excluded.Id);
                context.RejectedLabels.Add(Lower(excluded.Label));
                context.SelectionTrail.Add(new SelectionEvent.Rejected(excluded));
            }
            var remaining = candidates.Where(c => !context.RejectedCandidateIDs.Contains(c.Id)).ToList();
            if (remaining.Count == 1)
                return FinalizeClarificationSelection(remaining[0], pending, prompt, parallel, context, capabilities);
            if (remaining.Count != 0)
            {
                var narrowed = new ClarificationRequest(
                    Kind: pending.Kind,
                    Query: pending.Query,
                    Question: $"Which {pending.Query}? {remaining.Count} {CandidateOption.PluralLabel(pending.Kind)} remain.",
                    Candidates: remaining,
                    Preliminary: null,
                    RemovedPreliminary: pending.RemovedPreliminary);
                context.PendingClarification = narrowed;
                return new PlanDecision.Clarify(narrowed);
            }
        }

        // Ordinal selection ("the first one", "second", "2", "last one")
        if (ParseOrdinalIndex(normalized, candidates.Count) is int ordinalIndex)
            return FinalizeClarificationSelection(candidates[ordinalIndex], pending, prompt, parallel, context, capabilities);

        // Direct label or detail match ("Hanly", "ahanly@example.com")
        var tokens = ContentTokens(normalized);
        var directMatches = candidates.Where(option =>
        {
            string label = Lower(option.Label);
            string detail = Lower(option.Detail ?? "");
            return (normalized.Length != 0 && (label.Contains(normalized, StringComparison.Ordinal)
                    || detail.Contains(normalized, StringComparison.Ordinal)))
                || tokens.Any(token => Count(token) >= 3 && (label.Contains(token, StringComparison.Ordinal)
                    || detail.Contains(token, StringComparison.Ordinal)));
        }).ToList();
        if (directMatches.Count == 1)
            return FinalizeClarificationSelection(directMatches[0], pending, prompt, parallel, context, capabilities);

        return null;
    }

    static PlanDecision FinalizeClarificationSelection(
        CandidateOption chosen,
        ClarificationRequest pending,
        string prompt,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        context.PendingClarification = null;
        context.LastCandidates = pending.Candidates.ToList();
        context.LastSelectedCandidate = chosen;
        context.SelectionTrail.Add(new SelectionEvent.Selected(chosen));

        switch (pending.Kind)
        {
            case CandidateKind.Contact:
            {
                context.Referents[ReferentKind.Recipient] = chosen.ResolvedValue;
                context.DraftOnly = true;
                context.Referents[ReferentKind.DraftState] = "draft awaiting content";
                context.SelectionTrail.Add(new SelectionEvent.StoppedWithDraft(chosen.ResolvedValue));
                var tool = SelectTool(new[] { ToolSurface.DraftComposer, ToolSurface.Vision }, capabilities);
                var plan = new Plan(
                    Prompt: context.ActiveGoal ?? prompt,
                    Parallel: parallel,
                    Mode: ExecutionMode.Execution,
                    ModeShift: PlanModeShift.None,
                    ClearGuidanceOverlay: false,
                    Tool: tool,
                    Constraints: Copy(context.Constraints),
                    Referents: Copy(context.Referents),
                    DraftOnly: true,
                    ReadOnlyLookup: false,
                    IncrementalPlan: null,
                    SourceExtraction: null);
                return new PlanDecision.HoldForReview(
                    Reason: $"Selected {chosen.Label}. What should the message say? Stopping with a draft.",
                    DraftSummary: $"To: {chosen.ResolvedValue} (unsent draft)",
                    Plan: plan);
            }

            case CandidateKind.Source:
            {
                context.Referents[ReferentKind.SourceQuery] = chosen.Label;
                context.ReadOnlySourceLookup = true;
                var tool = SelectTool(new[] { ToolSurface.BrowserSearch, ToolSurface.Vision }, capabilities);
                var plan = new Plan(
                    Prompt: context.ActiveGoal ?? prompt,
                    Parallel: parallel,
                    Mode: ExecutionMode.Execution,
                    ModeShift: PlanModeShift.None,
                    ClearGuidanceOverlay: false,
                    Tool: tool,
                    Constraints: Copy(context.Constraints),
                    Referents: Copy(context.Referents),
                    DraftOnly: false,
                    ReadOnlyLookup: true,
                    IncrementalPlan: null,
                    SourceExtraction: null);
                return new PlanDecision.Execute(plan);
            }

            default:
            {
                context.Referents[ReferentKind.TargetObject] = chosen.Label;
                var tool = SelectTool(new[] { ToolSurface.NamedControl, ToolSurface.Vision }, capabilities);
                var plan = new Plan(
                    Prompt: context.ActiveGoal ?? prompt,
                    Parallel: parallel,
                    Mode: context.Mode,
                    ModeShift: PlanModeShift.None,
                    ClearGuidanceOverlay: false,
                    Tool: tool,
                    Constraints: Copy(context.Constraints),
                    Referents: Copy(context.Referents),
                    DraftOnly: context.DraftOnly,
                    ReadOnlyLookup: context.ReadOnlySourceLookup,
                    IncrementalPlan: Copy(context.IncrementalPlan),
                    SourceExtraction: null);
                return new PlanDecision.Revise(new PlanRevision(
                    Kind: PlanRevisionKind.WrongTargetCorrection,
                    Prompt: prompt,
                    PreservedConstraints: Copy(context.Constraints),
                    UpdatedConstraints: new Dictionary<string, string>(),
                    RemovedConstraints: Array.Empty<string>(),
                    SelectedCandidate: chosen,
                    RejectedCandidate: pending.Preliminary,
                    ResolvedReferent: chosen.ResolvedValue,
                    Plan: plan));
            }
        }
    }

    static PlanDecision HandleWrongTargetCorrection(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities,
        IReadOnlyList<CandidateOption> extraCandidates)
    {
        var pool = extraCandidates.Count == 0 ? context.LastCandidates.ToList() : extraCandidates.ToList();
        var rejected = context.LastSelectedCandidate;
        if (rejected != null)
        {
            context.RejectedCandidateIDs.Add(rejected.Id);
            context.RejectedLabels.Add(Lower(rejected.Label));
            context.SelectionTrail.Add(new SelectionEvent.Rejected(rejected));
        }
        else if (context.Referents.TryGetValue(ReferentKind.TargetObject, out var currentObj))
        {
            context.RejectedLabels.Add(Lower(currentObj));
        }

        var remaining = pool.Where(c => !context.RejectedCandidateIDs.Contains(c.Id)).ToList();
        if (remaining.Count == 1)
        {
            var replacement = remaining[0];
            context.LastCandidates = pool;
            context.LastSelectedCandidate = replacement;
            context.SelectionTrail.Add(new SelectionEvent.Selected(replacement));
            if (replacement.Kind == CandidateKind.Contact)
                context.Referents[ReferentKind.Recipient] = replacement.ResolvedValue;
            else
                context.Referents[ReferentKind.TargetObject] = replacement.Label;
            var tool = SelectTool(new[] { ToolSurface.NamedControl, ToolSurface.DraftComposer, ToolSurface.Vision }, capabilities);
            var plan = new Plan(
                Prompt: context.ActiveGoal ?? prompt,
                Parallel: parallel,
                Mode: context.Mode,
                ModeShift: PlanModeShift.None,
                ClearGuidanceOverlay: false,
                Tool: tool,
                Constraints: Copy(context.Constraints),
                Referents: Copy(context.Referents),
                DraftOnly: context.DraftOnly,
                ReadOnlyLookup: context.ReadOnlySourceLookup,
                IncrementalPlan: Copy(context.IncrementalPlan),
                SourceExtraction: null);
            return new PlanDecision.Revise(new PlanRevision(
                Kind: PlanRevisionKind.WrongTargetCorrection,
                Prompt: prompt,
                PreservedConstraints: Copy(context.Constraints),
                UpdatedConstraints: new Dictionary<string, string>(),
                RemovedConstraints: Array.Empty<string>(),
                SelectedCandidate: replacement,
                RejectedCandidate: rejected,
                ResolvedReferent: replacement.ResolvedValue,
                Plan: plan));
        }

        string query = context.Referents.GetValueOrDefault(ReferentKind.TargetObject) ?? "target";
        var clarification = new ClarificationRequest(
            Kind: remaining.Count != 0 ? remaining[0].Kind : CandidateKind.Other,
            Query: query,
            Question: remaining.Count == 0
                ? $"Which {query} did you want instead?"
                : $"Which {query}? {remaining.Count} {CandidateOption.PluralLabel(remaining[0].Kind)} remain.",
            Candidates: remaining,
            Preliminary: rejected,
            RemovedPreliminary: rejected != null);
        context.PendingClarification = clarification;
        context.SelectionTrail.Add(new SelectionEvent.Clarified(clarification.Question, remaining.Select(c => c.Id).ToList()));
        return new PlanDecision.Clarify(clarification);
    }

    static PlanDecision? EvaluateMishearingOrSourceLookup(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities,
        string workspaceSummary,
        IReadOnlyList<SourceCandidate> availableSources)
    {
        bool explicitMishearing = normalized.Contains("misheard", StringComparison.Ordinal)
            || normalized.StartsWith("no i asked", StringComparison.Ordinal)
            || normalized.StartsWith("no, i asked", StringComparison.Ordinal)
            || normalized.StartsWith("that s not what i asked", StringComparison.Ordinal)
            || normalized.StartsWith("thats not what i asked", StringComparison.Ordinal)
            || normalized.StartsWith("i meant check", StringComparison.Ordinal);

        bool isSourceQuery = normalized.StartsWith("check ", StringComparison.Ordinal)
            || normalized.Contains("availability", StringComparison.Ordinal)
            || normalized.Contains("look up", StringComparison.Ordinal)
            || normalized.Contains("verify ", StringComparison.Ordinal)
            || explicitMishearing;

        if (!isSourceQuery) return null;

        string cleanedQuery = CleanSourceQuery(prompt);
        string previousReply = context.Referents.GetValueOrDefault(ReferentKind.LastAnswer) ?? "";
        bool detectedMishearing = explicitMishearing || IsLikelyMishearing(cleanedQuery, previousReply);

        // Check ambiguous source lookup when multiple sources match and none uniquely wins.
        if (availableSources.Count > 1)
        {
            var matchingSources = availableSources.Where(source => ExtractSourceAnswer(cleanedQuery, source) != null).ToList();
            if (matchingSources.Count > 1)
            {
                var options = matchingSources
                    .Select(source => new CandidateOption(source.Id, source.Title, source.Url, CandidateKind.Source))
                    .ToList();
                var clarification = new ClarificationRequest(
                    Kind: CandidateKind.Source,
                    Query: cleanedQuery,
                    Question: $"Multiple sources match “{cleanedQuery}”. Which source should I consult?",
                    Candidates: options,
                    Preliminary: null,
                    RemovedPreliminary: false);
                context.ActiveGoal = cleanedQuery;
                context.Referents[ReferentKind.SourceQuery] = cleanedQuery;
                context.ReadOnlySourceLookup = true;
                context.PendingClarification = clarification;
                context.LastCandidates = options.ToList();
                context.SelectionTrail.Add(new SelectionEvent.Clarified(clarification.Question, options.Select(o => o.Id).ToList()));
                return new PlanDecision.Clarify(clarification);
            }
        }

        var extraction = availableSources.Select(source => ExtractSourceAnswer(cleanedQuery, source)).FirstOrDefault(e => e != null);

        if (!capabilities.AvailableTools.Contains(ToolSurface.BrowserSearch) && !capabilities.HasModel)
        {
            return new PlanDecision.DenyAccess(
                Requirement: "Enable a model or browser search access to consult sources.",
                Fallback: new FallbackHint(ExecutionMode.Guidance, $"Open the official launch article manually to check {cleanedQuery}."));
        }

        context.ActiveGoal = cleanedQuery;
        context.Referents[ReferentKind.SourceQuery] = cleanedQuery;
        context.ReadOnlySourceLookup = true;
        context.DraftOnly = false;
        var tool = SelectTool(new[] { ToolSurface.BrowserSearch, ToolSurface.Vision }, capabilities);

        if (detectedMishearing)
        {
            return new PlanDecision.RecoverMishearing(new MishearingRecovery(
                Acknowledgement: $"I misheard — checking {cleanedQuery}.",
                OriginalReply: previousReply,
                Query: cleanedQuery,
                Tool: tool,
                AllowWorkspaceEdits: false,
                SourceExtraction: extraction));
        }

        if (availableSources.Count != 0 || ContainsIgnoringCase(workspaceSummary, "paint") || ContainsIgnoringCase(workspaceSummary, "draw"))
        {
            var plan = new Plan(
                Prompt: cleanedQuery,
                Parallel: parallel,
                Mode: ExecutionMode.Execution,
                ModeShift: PlanModeShift.None,
                ClearGuidanceOverlay: false,
                Tool: tool,
                Constraints: Copy(context.Constraints),
                Referents: Copy(context.Referents),
                DraftOnly: false,
                ReadOnlyLookup: true,
                IncrementalPlan: null,
                SourceExtraction: extraction);
            return new PlanDecision.Execute(plan);
        }

        return null;
    }

    static PlanDecision? EvaluateWaitRedirect(
        string prompt,
        string normalized,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        bool isPaintRequest = normalized.Contains("paint ", StringComparison.Ordinal)
            || normalized.Contains("draw ", StringComparison.Ordinal)
            || normalized.Contains("starry night", StringComparison.Ordinal)
            || normalized.Contains("night sky", StringComparison.Ordinal);
        bool mentionsWait = normalized.Contains("while ", StringComparison.Ordinal)
            && (normalized.Contains("updat", StringComparison.Ordinal)
                || normalized.Contains("download", StringComparison.Ordinal)
                || normalized.Contains("wait", StringComparison.Ordinal));
        bool hasActiveWait = context.WaitingOn != null;

        if (!(hasActiveWait || (mentionsWait && isPaintRequest) || isPaintRequest)) return null;
        if (!(hasActiveWait || mentionsWait || normalized.Contains("in the browser", StringComparison.Ordinal)
              || normalized.Contains("starry night", StringComparison.Ordinal))) return null;

        if (!capabilities.CanObserveScreen && !capabilities.AvailableTools.Contains(ToolSurface.CanvasPaint))
        {
            return new PlanDecision.DenyAccess(
                Requirement: "Allow Screen Capture and enable a canvas or vision tool to paint.",
                Fallback: new FallbackHint(ExecutionMode.Guidance, "Open a browser paint canvas manually while waiting."));
        }
        if (!capabilities.CanExecuteDesktopActions && !capabilities.AvailableTools.Contains(ToolSurface.CanvasPaint))
        {
            return new PlanDecision.DenyAccess(
                Requirement: "Enable Desktop Control and allow actions to paint on the canvas.",
                Fallback: new FallbackHint(ExecutionMode.Guidance, "Guide-only mode cannot draw strokes."));
        }

        var wait = context.WaitingOn ?? new PendingWait("Background app", "update pending", context.ActiveGoal);
        context.WaitingOn = wait;
        var tool = SelectTool(new[] { ToolSurface.CanvasPaint, ToolSurface.Vision }, capabilities);

        IncrementalPlan? incremental = null;
        if (isPaintRequest)
        {
            var stages = new[]
            {
                new PlanStage("fill", "Fill dark background field", PlanStageStatus.Active),
                new PlanStage("palette", "Select palette colors"),
                new PlanStage("swirl", "Paint primary swirling strokes"),
                new PlanStage("stars", "Add stars and highlights"),
                new PlanStage("buildings", "Add foreground buildings")
            };
            incremental = new IncrementalPlan(prompt, tool, stages);
            context.IncrementalPlan = Copy(incremental);
        }

        context.ActiveGoal = prompt;
        context.Mode = ExecutionMode.Execution;
        context.ReadOnlySourceLookup = false;
        context.Referents[ReferentKind.TargetApp] = normalized.Contains("browser", StringComparison.Ordinal)
            ? "Browser"
            : context.Referents.GetValueOrDefault(ReferentKind.TargetApp) ?? "Browser";
        if (isPaintRequest) context.Referents[ReferentKind.TargetObject] = "canvas";

        return new PlanDecision.RedirectAroundWait(new WaitRedirect(
            WaitingOn: wait,
            AlternateGoal: prompt,
            Tool: tool,
            IncrementalPlan: incremental,
            BackgroundRemainsIndependent: true));
    }

    static PlanDecision? EvaluateRecipientDraft(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities,
        IReadOnlyList<CandidateOption> candidates)
    {
        if (ExtractRecipientQuery(prompt) is not { } query) return null;

        var matching = candidates
            .Where(c => c.Kind == CandidateKind.Contact)
            .Where(c => ContainsIgnoringCase(c.Label, query) || (c.Detail != null && ContainsIgnoringCase(c.Detail, query)))
            .ToList();

        context.ActiveGoal = prompt;
        context.DraftOnly = true;
        context.ReadOnlySourceLookup = false;
        context.Referents[ReferentKind.TargetObject] = "email draft";

        if (matching.Count > 1)
        {
            var preliminary = matching[0];
            context.SelectionTrail.Add(new SelectionEvent.Populated(preliminary));
            context.SelectionTrail.Add(new SelectionEvent.Removed(preliminary));
            string question = $"Which {query}? Several contacts match.";
            var clarification = new ClarificationRequest(
                Kind: CandidateKind.Contact,
                Query: query,
                Question: question,
                Candidates: matching,
                Preliminary: preliminary,
                RemovedPreliminary: true);
            context.PendingClarification = clarification;
            context.LastCandidates = matching.ToList();
            context.SelectionTrail.Add(new SelectionEvent.Clarified(question, matching.Select(c => c.Id).ToList()));
            return new PlanDecision.Clarify(clarification);
        }

        if (matching.Count == 1)
        {
            var single = matching[0];
            context.LastCandidates = matching.ToList();
            context.LastSelectedCandidate = single;
            context.Referents[ReferentKind.Recipient] = single.ResolvedValue;
            context.SelectionTrail.Add(new SelectionEvent.Selected(single));
            context.SelectionTrail.Add(new SelectionEvent.StoppedWithDraft(single.ResolvedValue));
            var tool = SelectTool(new[] { ToolSurface.DraftComposer, ToolSurface.Vision }, capabilities);
            var plan = new Plan(
                Prompt: prompt,
                Parallel: parallel,
                Mode: ExecutionMode.Execution,
                ModeShift: PlanModeShift.None,
                ClearGuidanceOverlay: false,
                Tool: tool,
                Constraints: Copy(context.Constraints),
                Referents: Copy(context.Referents),
                DraftOnly: true,
                ReadOnlyLookup: false,
                IncrementalPlan: null,
                SourceExtraction: null);
            return new PlanDecision.HoldForReview(
                Reason: $"Draft addressed to {single.Label}. Review or add content before sending.",
                DraftSummary: $"To: {single.ResolvedValue} (unsent draft)",
                Plan: plan);
        }

        return null;
    }

    static PlanDecision? EvaluateCriterionNarrowing(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        var match = criterionPattern.Match(prompt);
        if (!match.Success) return null;

        string criterion = match.Groups[1].Value.Trim('.', '!', '?', ' ');
        var preserved = Copy(context.Constraints);
        context.Constraints["stoppingCriterion"] = criterion;
        context.Referents[ReferentKind.StoppingCriterion] = criterion;
        context.ActiveGoal = prompt;
        context.ReadOnlySourceLookup = false;

        var tool = SelectTool(new[] { ToolSurface.MovieEdit, ToolSurface.Vision }, capabilities);
        var plan = new Plan(
            Prompt: prompt,
            Parallel: parallel,
            Mode: ExecutionMode.Execution,
            ModeShift: PlanModeShift.None,
            ClearGuidanceOverlay: false,
            Tool: tool,
            Constraints: Copy(context.Constraints),
            Referents: Copy(context.Referents),
            DraftOnly: false,
            ReadOnlyLookup: false,
            IncrementalPlan: null,
            SourceExtraction: null);
        return new PlanDecision.Revise(new PlanRevision(
            Kind: PlanRevisionKind.CriterionNarrowing,
            Prompt: prompt,
            PreservedConstraints: preserved.Where(p => p.Key != "stoppingCriterion").ToDictionary(p => p.Key, p => p.Value),
            UpdatedConstraints: new Dictionary<string, string> { ["stoppingCriterion"] = criterion },
            RemovedConstraints: preserved.ContainsKey("stoppingCriterion") ? new[] { "stoppingCriterion" } : Array.Empty<string>(),
            SelectedCandidate: null,
            RejectedCandidate: null,
            ResolvedReferent: criterion,
            Plan: plan));
    }

    static PlanDecision? EvaluateRelativeFollowUp(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        var match = relativePattern.Match(normalized);
        if (!match.Success) return null;

        string? property = context.Referents.GetValueOrDefault(ReferentKind.Property)
            ?? context.Referents.GetValueOrDefault(ReferentKind.TargetObject);
        if (property == null)
        {
            var clarification = new ClarificationRequest(
                Kind: CandidateKind.Other,
                Query: prompt,
                Question: $"Which property should I adjust by {normalized}?",
                Candidates: Array.Empty<CandidateOption>(),
                Preliminary: null,
                RemovedPreliminary: false);
            context.PendingClarification = clarification;
            return new PlanDecision.Clarify(clarification);
        }

        string amount = match.Groups[1].Value;
        string direction = match.Groups[2].Value;
        string delta = $"{direction} {amount}";
        var preserved = Copy(context.Constraints);
        context.Constraints["relativeDelta"] = delta;
        context.ActiveGoal = $"Adjust {property} {delta}";

        var tool = SelectTool(new[] { ToolSurface.MovieEdit, ToolSurface.NamedControl, ToolSurface.Vision }, capabilities);
        var plan = new Plan(
            Prompt: context.ActiveGoal ?? prompt,
            Parallel: parallel,
            Mode: ExecutionMode.Execution,
            ModeShift: PlanModeShift.None,
            ClearGuidanceOverlay: false,
            Tool: tool,
            Constraints: Copy(context.Constraints),
            Referents: Copy(context.Referents),
            DraftOnly: false,
            ReadOnlyLookup: false,
            IncrementalPlan: null,
            SourceExtraction: null);
        return new PlanDecision.Revise(new PlanRevision(
            Kind: PlanRevisionKind.RelativeFollowUp,
            Prompt: prompt,
            PreservedConstraints: preserved,
            UpdatedConstraints: new Dictionary<string, string> { ["relativeDelta"] = delta },
            RemovedConstraints: Array.Empty<string>(),
            SelectedCandidate: null,
            RejectedCandidate: null,
            ResolvedReferent: property,
            Plan: plan));
    }

    static PlanDecision? EvaluateConstraintRevision(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        bool hasRevisionCue = normalized.StartsWith("keep ", StringComparison.Ordinal)
            || normalized.Contains(" but ", StringComparison.Ordinal)
            || normalized.StartsWith("actually", StringComparison.Ordinal)
            || normalized.Contains("instead", StringComparison.Ordinal);
        if (!hasRevisionCue) return null;

        var extracted = ExtractConstraints(normalized);
        if (extracted.Count == 0) return null;

        if (!(capabilities.CanExecuteDesktopActions || capabilities.AvailableTools.Contains(ToolSurface.ChartEdit)
              || capabilities.AvailableTools.Contains(ToolSurface.Tools)))
        {
            return new PlanDecision.DenyAccess(
                Requirement: "Enable Desktop Control and allow actions to apply the revised constraints.",
                Fallback: new FallbackHint(ExecutionMode.Guidance, "I can point to the legend and chart controls instead."));
        }

        var previous = context.Constraints;
        var preserved = new Dictionary<string, string>();
        var updated = new Dictionary<string, string>();

        foreach (var (key, value) in previous)
        {
            if (extracted.TryGetValue(key, out var newValue) && newValue != value)
                updated[key] = newValue;
            else
                preserved[key] = value;
        }
        foreach (var (key, value) in extracted)
            if (!previous.ContainsKey(key))
                updated[key] = value;

        var merged = new Dictionary<string, string>(preserved);
        foreach (var (key, value) in updated) merged[key] = value;

        var modeShift = context.Mode == ExecutionMode.Guidance ? PlanModeShift.GuidanceToExecution : PlanModeShift.None;
        context.Mode = ExecutionMode.Execution;
        context.Constraints = new Dictionary<string, string>(merged);
        context.ActiveGoal = prompt;
        context.ReadOnlySourceLookup = false;

        var tool = SelectTool(new[] { ToolSurface.ChartEdit, ToolSurface.Tools, ToolSurface.Vision }, capabilities);
        var plan = new Plan(
            Prompt: prompt,
            Parallel: parallel,
            Mode: ExecutionMode.Execution,
            ModeShift: modeShift,
            ClearGuidanceOverlay: modeShift == PlanModeShift.GuidanceToExecution,
            Tool: tool,
            Constraints: merged,
            Referents: Copy(context.Referents),
            DraftOnly: false,
            ReadOnlyLookup: false,
            IncrementalPlan: null,
            SourceExtraction: null);
        return new PlanDecision.Revise(new PlanRevision(
            Kind: PlanRevisionKind.ConstraintChange,
            Prompt: prompt,
            PreservedConstraints: preserved,
            UpdatedConstraints: updated,
            RemovedConstraints: Array.Empty<string>(),
            SelectedCandidate: null,
            RejectedCandidate: null,
            ResolvedReferent: context.Referents.GetValueOrDefault(ReferentKind.TargetObject),
            Plan: plan));
    }

    static PlanDecision BuildGuidanceDecision(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        if (!capabilities.CanObserveScreen && !capabilities.HasModel)
        {
            return new PlanDecision.DenyAccess(
                Requirement: "Enable Screen Capture and screen context to show where controls are.",
                Fallback: null);
        }

        var modeShift = context.Mode == ExecutionMode.Execution && context.ActiveGoal != null
            ? PlanModeShift.ExecutionToGuidance
            : PlanModeShift.None;
        context.Mode = ExecutionMode.Guidance;
        context.ActiveGoal = prompt;
        context.ReadOnlySourceLookup = false;

        if (normalized.Contains("chart", StringComparison.Ordinal))
        {
            context.Referents[ReferentKind.TargetObject] = "chart";
            if (normalized.Contains("chart type", StringComparison.Ordinal))
                context.Referents[ReferentKind.Property] = "chart type";
        }

        var tool = SelectTool(new[] { ToolSurface.Vision, ToolSurface.NamedControl }, capabilities);
        var plan = new Plan(
            Prompt: prompt,
            Parallel: parallel,
            Mode: ExecutionMode.Guidance,
            ModeShift: modeShift,
            ClearGuidanceOverlay: false,
            Tool: tool,
            Constraints: Copy(context.Constraints),
            Referents: Copy(context.Referents),
            DraftOnly: false,
            ReadOnlyLookup: false,
            IncrementalPlan: null,
            SourceExtraction: null);
        return new PlanDecision.Guide(plan);
    }

    static PlanDecision BuildExecutionDecision(
        string prompt,
        string normalized,
        bool parallel,
        PlanContext context,
        PlannerCapabilities capabilities,
        IReadOnlyList<CandidateOption> candidates)
    {
        // Check ambiguous general candidates if supplied.
        if (candidates.Count > 1)
        {
            var clarification = new ClarificationRequest(
                Kind: candidates[0].Kind,
                Query: prompt,
                Question: $"Which option did you mean? Several {CandidateOption.PluralLabel(candidates[0].Kind)} match.",
                Candidates: candidates.ToList(),
                Preliminary: null,
                RemovedPreliminary: false);
            context.PendingClarification = clarification;
            context.LastCandidates = candidates.ToList();
            return new PlanDecision.Clarify(clarification);
        }

        var extracted = ExtractConstraints(normalized);
        bool isChartCommand = normalized.Contains("chart", StringComparison.Ordinal)
            || extracted.ContainsKey("chartType") || extracted.ContainsKey("legend");

        // Permission check for mutating desktop execution.
        if (!capabilities.CanExecuteDesktopActions)
        {
            bool hasLocalFallback = (isChartCommand && capabilities.AvailableTools.Contains(ToolSurface.Tools))
                || (capabilities.AvailableTools.Contains(ToolSurface.DirectApp) && normalized.StartsWith("open ", StringComparison.Ordinal));
            if (!hasLocalFallback)
            {
                return new PlanDecision.DenyAccess(
                    Requirement: "Enable Desktop Control and allow actions in Doom's Magic settings to perform this edit.",
                    Fallback: capabilities.CanObserveScreen
                        ? new FallbackHint(ExecutionMode.Guidance, "Switch to guidance mode to point at the control.")
                        : null);
            }
        }

        var modeShift = context.Mode == ExecutionMode.Guidance ? PlanModeShift.GuidanceToExecution : PlanModeShift.None;
        context.Mode = ExecutionMode.Execution;
        context.ActiveGoal = prompt;
        context.ReadOnlySourceLookup = false;
        foreach (var (key, value) in extracted)
            context.Constraints[key] = value;
        if (isChartCommand)
            context.Referents[ReferentKind.TargetObject] = "chart";

        var preferred = isChartCommand
            ? new[] { ToolSurface.ChartEdit, ToolSurface.Tools, ToolSurface.Vision }
            : new[] { ToolSurface.DirectApp, ToolSurface.NamedControl, ToolSurface.Tools, ToolSurface.Vision };
        var tool = SelectTool(preferred, capabilities);

        var plan = new Plan(
            Prompt: prompt,
            Parallel: parallel,
            Mode: ExecutionMode.Execution,
            ModeShift: modeShift,
            ClearGuidanceOverlay: modeShift == PlanModeShift.GuidanceToExecution,
            Tool: tool,
            Constraints: Copy(context.Constraints),
            Referents: Copy(context.Referents),
            DraftOnly: context.DraftOnly,
            ReadOnlyLookup: false,
            IncrementalPlan: Copy(context.IncrementalPlan),
            SourceExtraction: null);
        return new PlanDecision.Execute(plan);
    }

    // MARK: - Parsing Utilities

    static ToolSurface SelectTool(ToolSurface[] preferred, PlannerCapabilities capabilities)
    {
        foreach (var candidate in preferred)
            if (capabilities.AvailableTools.Contains(candidate))
                return candidate;
        // The Mac takes whichever tool its unordered set yields first. Here the choice is the first declared one.
        return capabilities.AvailableTools.Count != 0 ? capabilities.AvailableTools.Min() : ToolSurface.Vision;
    }

    static Dictionary<TKey, TValue> Copy<TKey, TValue>(Dictionary<TKey, TValue> source) where TKey : notnull => new(source);

    static IncrementalPlan? Copy(IncrementalPlan? plan) => plan == null ? null : plan with { };

    static string Lower(string text) => text.ToLowerInvariant();

    /// Characters as a person counts them, the way Swift counts a string.
    static int Count(string text) => new StringInfo(text).LengthInTextElements;

    static bool ContainsIgnoringCase(string text, string part) =>
        part.Length != 0 && text.Contains(part, StringComparison.OrdinalIgnoreCase);

    static string NormalizedPhrase(string input)
    {
        string text = Lower(input).Trim();
        int start = 0, end = text.Length;
        while (start < end && Rune.DecodeFromUtf16(text.AsSpan(start, end - start), out var first, out int used) == System.Buffers.OperationStatus.Done
               && IsPunctuation(first))
            start += used;
        while (end > start && Rune.DecodeLastFromUtf16(text.AsSpan(start, end - start), out var last, out int used) == System.Buffers.OperationStatus.Done
               && IsPunctuation(last))
            end -= used;
        return text[start..end];
    }

    static bool IsPunctuation(Rune rune) => Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
        or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
        or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation;

    static bool ContainsWord(string text, string word) =>
        Regex.IsMatch(text, B + Regex.Escape(word) + B, Options);

    static HashSet<string> ContentTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var current = new StringBuilder();
        void Flush()
        {
            if (current.Length == 0) return;
            string token = current.ToString();
            current.Clear();
            if (Count(token) >= 2 && !stopWords.Contains(token)) tokens.Add(token);
        }
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsAlphanumeric(rune)) current.Append(rune.ToString());
            else Flush();
        }
        Flush();
        return tokens;
    }

    static readonly HashSet<string> stopWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "in", "on", "at", "to", "for", "of", "is", "are", "was", "were",
        "it", "this", "that", "and", "or", "but", "can", "you", "me", "my", "check", "please",
        "i", "we", "too", "from", "with", "about", "what", "where", "how", "do", "does"
    };

    // Letters, marks and numbers of every kind, as the Mac's alphanumeric set has them.
    static bool IsAlphanumeric(Rune rune) => Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
        or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    static bool IsGuidanceRequest(string normalized)
    {
        string[] cues =
        {
            "show me where", "where is", "where do i", "where can i", "point to", "point at",
            "highlight where", "how do i find", "can you show me where", "could you show me where"
        };
        return cues.Any(cue => normalized.Contains(cue, StringComparison.Ordinal));
    }

    static bool IsWrongTargetCorrection(string normalized)
    {
        string[] cues =
        {
            "no, the other one", "no the other one", "the other one", "not that one",
            "wrong one", "wrong chart", "wrong window", "wrong contact", "wrong target",
            "no, not that", "no not that"
        };
        return cues.Any(cue => normalized.Contains(cue, StringComparison.Ordinal));
    }

    static string? ExtractRecipientQuery(string prompt)
    {
        var match = recipientPattern.Match(prompt);
        if (!match.Success) return null;
        string name = match.Groups[1].Value.Trim();
        return name.Length == 0 ? null : name;
    }

    static string CleanSourceQuery(string prompt)
    {
        string result = prompt.Trim();
        foreach (var pattern in sourcePrefixes)
        {
            var match = pattern.Match(result);
            if (match.Success)
            {
                result = result[(match.Index + match.Length)..];
                break;
            }
        }
        return result.Trim('.', '!', '?', ' ');
    }

    static int? ParseOrdinalIndex(string normalized, int count)
    {
        if (count <= 0) return null;
        (string Token, int Index)[] mapping =
        {
            ("first", 0), ("1st", 0), ("#1", 0), ("number 1", 0), ("option 1", 0),
            ("second", 1), ("2nd", 1), ("#2", 1), ("number 2", 1), ("option 2", 1),
            ("third", 2), ("3rd", 2), ("#3", 2), ("number 3", 2), ("option 3", 2),
            ("fourth", 3), ("4th", 3), ("#4", 3), ("number 4", 3), ("option 4", 3)
        };
        foreach (var (token, index) in mapping)
            if (normalized.Contains(token, StringComparison.Ordinal) && index < count)
                return index;
        if (normalized.Contains("last", StringComparison.Ordinal))
            return count - 1;
        if (normalized.Length != 0 && normalized.All(c => c is >= '0' and <= '9' or '+' or '-')
            && int.TryParse(normalized, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number)
            && number >= 1 && number <= count)
            return number - 1;
        return null;
    }

    static Dictionary<string, string> ExtractConstraints(string normalized)
    {
        var result = new Dictionary<string, string>();
        string[] chartTypes = { "bar", "line", "pie", "donut", "scatter", "area", "column" };
        foreach (string type in chartTypes)
        {
            if (normalized.Contains($"{type} chart", StringComparison.Ordinal) || normalized.Contains($"to {type}", StringComparison.Ordinal))
            {
                result["chartType"] = type;
                break;
            }
        }
        (string Phrase, string Position)[] legendPositions =
        {
            ("legend below", "below"),
            ("legend at the bottom", "below"),
            ("legend on the bottom", "below"),
            ("legend on the right", "right"),
            ("legend to the right", "right"),
            ("legend on the left", "left"),
            ("legend to the left", "left"),
            ("legend above", "above"),
            ("legend at the top", "above"),
            ("legend on top", "above"),
            ("hide the legend", "hidden"),
            ("no legend", "hidden")
        };
        foreach (var (phrase, position) in legendPositions)
        {
            if (normalized.Contains(phrase, StringComparison.Ordinal))
            {
                result["legend"] = position;
                break;
            }
        }
        return result;
    }

    static List<string> ExtractDistinctions(string paragraph)
    {
        string[] tiers = { "Business Premium", "Enterprise", "Team", "Pro", "Plus", "Free", "Edu" };
        return tiers.Where(tier => ContainsIgnoringCase(paragraph, tier)).ToList();
    }
}

// MARK: - Plan & Loop Guards

sealed record WorkspaceSnapshot
{
    public int FrontPID { get; }
    public string FrontApp { get; }
    /// The front app's identity that stays the same between launches: its process or package name.
    public string? FrontBundle { get; }
    public IReadOnlySet<int> ValidControlIDs { get; }
    public IReadOnlyDictionary<int, string> ControlLabels { get; }
    public byte[] Pixels { get; }

    public WorkspaceSnapshot(
        int frontPID,
        string frontApp,
        string? frontBundle = null,
        IEnumerable<int>? validControlIDs = null,
        IReadOnlyDictionary<int, string>? controlLabels = null,
        byte[]? pixels = null)
    {
        FrontPID = frontPID;
        FrontApp = frontApp;
        FrontBundle = frontBundle;
        ValidControlIDs = new HashSet<int>(validControlIDs ?? Array.Empty<int>());
        ControlLabels = controlLabels ?? new Dictionary<int, string>();
        Pixels = pixels ?? Array.Empty<byte>();
    }

    public bool Equals(WorkspaceSnapshot? other) =>
        other != null && FrontPID == other.FrontPID && FrontApp == other.FrontApp && FrontBundle == other.FrontBundle
        && Same.Set(ValidControlIDs, other.ValidControlIDs) && Same.Dict(ControlLabels, other.ControlLabels)
        && Pixels.AsSpan().SequenceEqual(other.Pixels);

    public override int GetHashCode() => HashCode.Combine(FrontPID, FrontApp, FrontBundle, ValidControlIDs.Count, Pixels.Length);
}

abstract record LoopGuardVerdict
{
    public sealed record Allow(Step Step) : LoopGuardVerdict;
    public sealed record DowngradeToGuidance(Step Step, string Reason) : LoopGuardVerdict;
    public sealed record Retry(string Reason, string PromptHint) : LoopGuardVerdict;
    public sealed record BlockUnrelatedEdit(string Reason) : LoopGuardVerdict;
    public sealed record Pause(string Reason) : LoopGuardVerdict;
}

sealed class PlanLoopGuard
{
    public int MaxSteps { get; }
    public int MaxRepeats { get; }
    public int MaxRetries { get; }
    public int? ExpectedFrontPID { get; set; }
    public string? ExpectedFrontBundle { get; set; }

    public int StepCount { get; private set; }
    public int ConsecutiveRetries { get; private set; }
    public IReadOnlyList<Step> History => history;
    public IReadOnlyList<Attempt> Attempts => attempts;

    readonly List<Step> history = new();
    readonly List<Attempt> attempts = new();

    public PlanLoopGuard(
        int maxSteps = 10,
        int maxRepeats = 2,
        int maxRetries = 3,
        int? expectedFrontPID = null,
        string? expectedFrontBundle = null)
    {
        MaxSteps = maxSteps;
        MaxRepeats = maxRepeats;
        MaxRetries = maxRetries;
        ExpectedFrontPID = expectedFrontPID;
        ExpectedFrontBundle = expectedFrontBundle;
    }

    public LoopGuardVerdict Evaluate(
        Step proposed,
        WorkspaceSnapshot snapshot,
        PlanContext context,
        PlannerCapabilities capabilities)
    {
        // 1. Validate baseline step schema first.
        if (Malformed(proposed) is { } issue)
        {
            return RegisterRetry(
                issue,
                "Emit one valid Action JSON with normalized coordinates or a listed control ID.");
        }

        // 2. Enforce total step budget.
        if (StepCount >= MaxSteps)
            return new LoopGuardVerdict.Pause($"Paused after {MaxSteps} actions. Send a new request to continue.");

        // 3. Block unrelated edits during a read-only source lookup.
        if (context.ReadOnlySourceLookup && proposed.Input)
        {
            string bundle = snapshot.FrontBundle?.ToLowerInvariant() ?? "";
            string app = snapshot.FrontApp.ToLowerInvariant();
            bool isBrowser = Has(bundle, "safari") || Has(bundle, "chrome") || Has(bundle, "firefox") || Has(bundle, "msedge")
                || Has(app, "safari") || Has(app, "chrome") || Has(app, "browser") || Has(app, "msedge")
                || Has(app, "microsoft edge");
            if (!isBrowser)
                return new LoopGuardVerdict.BlockUnrelatedEdit($"Blocked unrelated edit in {snapshot.FrontApp} during source lookup.");
        }

        // 4. Prevent off-topic mishearing answers from weak models during source lookup.
        if (context.ReadOnlySourceLookup && proposed.Action == "done"
            && context.ActiveGoal is { } goal && proposed.Message is { } message
            && IntentPlanner.IsLikelyMishearing(goal, message))
        {
            return RegisterRetry(
                $"Model reply did not address “{goal}”.",
                $"Acknowledge the mishearing and consult the source for “{goal}”.");
        }

        // 5. Enforce guidance-only mode or missing action permissions.
        if (proposed.Input && (context.Mode == ExecutionMode.Guidance || !capabilities.CanExecuteDesktopActions))
        {
            if (proposed.X is double x && proposed.Y is double y)
            {
                var guided = new Step("point", Message: $"Guide only · {Label(proposed)}", X: x, Y: y);
                ConsecutiveRetries = 0;
                return new LoopGuardVerdict.DowngradeToGuidance(
                    guided,
                    context.Mode == ExecutionMode.Guidance
                        ? "Guidance mode does not perform input actions."
                        : "Actions are disabled or Desktop Control is not available.");
            }
            return new LoopGuardVerdict.Pause($"Cannot execute “{Label(proposed)}” without action permission.");
        }

        // 6. Verify target app/window has not changed unexpectedly.
        if (proposed.Input)
        {
            if (ExpectedFrontPID is int expectedPID && snapshot.FrontPID != expectedPID)
                return new LoopGuardVerdict.Pause($"The target window changed to {snapshot.FrontApp}. Try again.");
            if (ExpectedFrontBundle is { } expectedBundle && snapshot.FrontBundle != expectedBundle)
                return new LoopGuardVerdict.Pause($"The active app changed to {snapshot.FrontApp}. Try again.");
        }

        // 7. Validate control ID against current snapshot.
        if (proposed.Control is int controlID && snapshot.ValidControlIDs.Count != 0
            && !snapshot.ValidControlIDs.Contains(controlID))
        {
            return RegisterRetry(
                $"Control #{controlID} is not in the current window.",
                "Choose a control ID from the current step only.");
        }

        // 8. Block targeting a candidate/label the user already rejected.
        if (proposed.Control is int labeledID && snapshot.ControlLabels.TryGetValue(labeledID, out var controlLabel)
            && context.RejectedLabels.Any(rejected => Has(controlLabel.ToLowerInvariant(), rejected)))
        {
            return RegisterRetry(
                $"Control “{controlLabel}” was rejected by the user.",
                "Select a different target than the rejected one.");
        }
        if (proposed.Text is { Length: > 0 } text
            && context.RejectedLabels.Any(rejected => Has(text.ToLowerInvariant(), rejected)))
        {
            return RegisterRetry(
                $"Input “{proposed.Text}” matches a rejected target.",
                "Use the corrected referent instead.");
        }

        // 9. Detect repeated unchanged attempts using baseline Attempt when pixels are available.
        if (proposed.Input)
        {
            var attempt = new Attempt(proposed, snapshot.Pixels, snapshot.FrontPID);
            if (snapshot.Pixels.Length != 0)
            {
                int priorRepeats = attempts.Count(previous => attempt.Repeats(previous));
                if (priorRepeats >= MaxRepeats)
                    return new LoopGuardVerdict.Pause($"The same action left the screen unchanged {priorRepeats} times. Paused.");
            }
            else
            {
                int identicalTail = Enumerable.Reverse(history).TakeWhile(step => step == proposed).Count();
                if (identicalTail >= MaxRepeats)
                    return new LoopGuardVerdict.Pause($"Repeated the same action {identicalTail + 1} times without progress. Paused.");
            }

            // 10. Detect A -> B -> A -> B oscillation loops.
            if (history.Count >= 3)
            {
                int n = history.Count;
                if (history[n - 2] == proposed && history[n - 1] == history[n - 3] && history[n - 1] != proposed)
                    return new LoopGuardVerdict.Pause("Detected alternating loop between two actions. Paused.");
            }

            attempts.Add(attempt);
            history.Add(proposed);
            StepCount += 1;
        }

        ConsecutiveRetries = 0;
        return new LoopGuardVerdict.Allow(proposed);
    }

    public void ResetTarget(int? pid, string? bundle)
    {
        ExpectedFrontPID = pid;
        ExpectedFrontBundle = bundle;
    }

    LoopGuardVerdict RegisterRetry(string reason, string hint)
    {
        ConsecutiveRetries += 1;
        if (ConsecutiveRetries > MaxRetries)
            return new LoopGuardVerdict.Pause($"{reason} Stopped after {MaxRetries} retries.");
        return new LoopGuardVerdict.Retry(reason, hint);
    }

    static bool Has(string text, string part) => text.Contains(part, StringComparison.Ordinal);

    /// The Mac's `Action.label`.
    static string Label(Step step) => step.Action switch
    {
        "click" => "Click at the pointer",
        "scroll" => Step.ScrollLabel(step.Pixels),
        "type" => $"Type “{step.Text}”",
        "key" => $"Press {step.Text}",
        "done" => step.Message is { Length: > 0 } done ? done : "Done",
        _ => step.Message is { Length: > 0 } here ? here : "Here"
    };

    /// The Mac's `Action.validated()`: the reason a step is malformed, or null when it is sound.
    /// A numbered control may also be pointed at, as the Windows step schema allows.
    static string? Malformed(Step step)
    {
        const string malformed = "Invalid action from model. Try again.";
        if (step.Message != null && new StringInfo(step.Message).LengthInTextElements > 2048) return malformed;
        if (step.Control is int control)
            return step.Action is "click" or "point" && control is >= 1 and <= 48 && step.X == null && step.Y == null
                ? null
                : malformed;
        switch (step.Action)
        {
            case "point":
            case "highlight":
            case "click":
            case "scroll":
                if (step.X is not double x || step.Y is not double y || !(x >= 0 && x <= 1) || !(y >= 0 && y <= 1))
                    return malformed;
                if (step.Action == "highlight"
                    && !(step.Width is double width && step.Height is double height && width > 0 && height > 0
                         && x + width <= 1 && y + height <= 1))
                    return malformed;
                if (step.Action == "scroll" && !(step.Pixels is int pixels && pixels != 0 && pixels >= -1200 && pixels <= 1200))
                    return malformed;
                return null;
            case "key":
                return step.Text != null && Step.Keys.ContainsKey(step.Text) ? null : malformed;
            case "type":
                return step.Text is { Length: > 0 and <= 240 } typed && !typed.EnumerateRunes().Any(rune =>
                    Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
                    ? null
                    : malformed;
            case "done":
                return null;
            default:
                return malformed;
        }
    }
}
