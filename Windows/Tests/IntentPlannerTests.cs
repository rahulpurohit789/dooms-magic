using ToolSurface = DoomsMagic.PlannerCapabilities.ToolSurface;

namespace DoomsMagic;

public class IntentPlannerTests
{
    // MARK: - Weak Model Fixture

    sealed class WeakModelFixture
    {
        readonly Queue<Step> queue;
        public int Calls { get; private set; }

        public WeakModelFixture(params Step[] scripted) => queue = new Queue<Step>(scripted);

        public Step NextStep()
        {
            Calls += 1;
            return queue.Count == 0 ? new Step("done", Message: "Done") : queue.Dequeue();
        }
    }

    static CandidateOption[] TwoAndrews => new[]
    {
        new CandidateOption("c1", "Andrew Hanly", "ahanly@example.com", CandidateKind.Contact),
        new CandidateOption("c2", "Andrew Park", "apark@example.com", CandidateKind.Contact)
    };

    // MARK: - Context, correction and ambiguity

    [Fact]
    public void AmbiguousRecipientTracksChipsClarifiesAndStopsWithDraft()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();
        var contacts = TwoAndrews;

        var first = IntentPlanner.Plan("Write it to Andrew", context, caps, candidates: contacts);
        var request = Assert.IsType<PlanDecision.Clarify>(first).Request;
        Assert.Equal("Which Andrew? Several contacts match.", request.Question);
        Assert.Equal(2, request.Candidates.Count);
        Assert.Equal("c1", request.Preliminary?.Id);
        Assert.True(request.RemovedPreliminary);
        Assert.Equal(new SelectionEvent[]
        {
            new SelectionEvent.Populated(contacts[0]),
            new SelectionEvent.Removed(contacts[0]),
            new SelectionEvent.Clarified("Which Andrew? Several contacts match.", new[] { "c1", "c2" })
        }, context.SelectionTrail.Take(3));

        var second = IntentPlanner.Plan("The first one", context, caps);
        var hold = Assert.IsType<PlanDecision.HoldForReview>(second);
        Assert.Contains("Andrew Hanly", hold.Reason);
        Assert.Contains("ahanly@example.com", hold.DraftSummary);
        Assert.True(hold.Plan.DraftOnly);
        Assert.Equal("Andrew Hanly <ahanly@example.com>", context.Referents[ReferentKind.Recipient]);
        Assert.Null(context.PendingClarification);
        Assert.Equal(new SelectionEvent.StoppedWithDraft("Andrew Hanly <ahanly@example.com>"), context.SelectionTrail.Last());
    }

    [Fact]
    public void NoTheOtherOneWrongTargetCorrectionAndWeakModelGuard()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();
        var contacts = TwoAndrews;

        IntentPlanner.Plan("Write it to Andrew", context, caps, candidates: contacts);
        IntentPlanner.Plan("The first one", context, caps);

        var correction = IntentPlanner.Plan("No, the other one", context, caps);
        var revision = Assert.IsType<PlanDecision.Revise>(correction).Revision;
        Assert.Equal(PlanRevisionKind.WrongTargetCorrection, revision.Kind);
        Assert.Equal("c1", revision.RejectedCandidate?.Id);
        Assert.Equal("c2", revision.SelectedCandidate?.Id);
        Assert.Equal("Andrew Park <apark@example.com>", context.Referents[ReferentKind.Recipient]);
        Assert.Contains("andrew hanly", context.RejectedLabels);

        // Weak model tries to type the rejected recipient anyway; loop guard must catch it.
        var model = new WeakModelFixture(
            new Step("type", Text: "Andrew Hanly"),
            new Step("type", Text: "Andrew Park"));
        var guardState = new PlanLoopGuard(expectedFrontPID: 42, expectedFrontBundle: "olk");
        var snapshot = new WorkspaceSnapshot(42, "Mail", "olk");

        var firstVerdict = guardState.Evaluate(model.NextStep(), snapshot, context, caps);
        var retry = Assert.IsType<LoopGuardVerdict.Retry>(firstVerdict);
        Assert.Contains("rejected", retry.Reason);

        var secondVerdict = guardState.Evaluate(model.NextStep(), snapshot, context, caps);
        Assert.Equal(new LoopGuardVerdict.Allow(new Step("type", Text: "Andrew Park")), secondVerdict);
    }

    [Fact]
    public void RelativeFollowUpAndStoppingCriterionNarrowing()
    {
        var context = new PlanContext();
        context.Referents[ReferentKind.TargetApp] = "Premiere";
        context.Referents[ReferentKind.Property] = "scale";
        var caps = new PlannerCapabilities();

        var relative = IntentPlanner.Plan("Go ten more", context, caps);
        var relRev = Assert.IsType<PlanDecision.Revise>(relative).Revision;
        Assert.Equal(PlanRevisionKind.RelativeFollowUp, relRev.Kind);
        Assert.Equal("scale", relRev.ResolvedReferent);
        Assert.Equal("more ten", relRev.UpdatedConstraints["relativeDelta"]);

        context.Constraints["stoppingCriterion"] = "when he appears";
        var narrowed = IntentPlanner.Plan("No, pause it when he’s on stage", context, caps);
        var narrowRev = Assert.IsType<PlanDecision.Revise>(narrowed).Revision;
        Assert.Equal(PlanRevisionKind.CriterionNarrowing, narrowRev.Kind);
        Assert.Equal("when he’s on stage", narrowRev.UpdatedConstraints["stoppingCriterion"]);
        Assert.Equal(new[] { "stoppingCriterion" }, narrowRev.RemovedConstraints);
        Assert.Equal("when he’s on stage", context.Referents[ReferentKind.StoppingCriterion]);
    }

    // MARK: - Redirect around waiting and paint incrementally

    [Fact]
    public void RedirectAroundWaitIncrementalStagesDialogInterruptAndIndependentResume()
    {
        var context = new PlanContext { WaitingOn = new PendingWait("Game Launcher", "update pending", "Launch game") };
        var caps = new PlannerCapabilities();

        var decision = IntentPlanner.Plan("I want you to paint Starry Night", context, caps);
        var redirect = Assert.IsType<PlanDecision.RedirectAroundWait>(decision).Redirect;
        Assert.Equal("Game Launcher", redirect.WaitingOn.App);
        Assert.True(redirect.BackgroundRemainsIndependent);
        Assert.Equal(ToolSurface.CanvasPaint, redirect.Tool);

        Assert.NotNull(context.IncrementalPlan);
        var plan = context.IncrementalPlan! with { };
        Assert.Equal(new[] { "fill", "palette", "swirl", "stars", "buildings" }, plan.Stages.Select(s => s.Id));
        Assert.Equal("fill", plan.CurrentStage?.Id);

        // Advance fill -> palette -> swirl
        plan.CompleteCurrentStage();
        Assert.Equal("palette", plan.CurrentStage?.Id);
        plan.CompleteCurrentStage();
        Assert.Equal("swirl", plan.CurrentStage?.Id);

        // Palette dialog interrupts brush work
        plan.InterruptCurrentStage("Palette dialog opened");
        Assert.Equal(PlanStageStatus.Interrupted, plan.CurrentStage?.Status);
        Assert.Equal(2, plan.CompletedCount);

        // Resume and finish remaining stages
        var resumed = plan.ResumeInterruptedStage();
        Assert.Equal("swirl", resumed?.Id);
        Assert.Equal(PlanStageStatus.Active, resumed?.Status);
        plan.CompleteCurrentStage();
        plan.CompleteCurrentStage();
        plan.CompleteCurrentStage();
        Assert.True(plan.IsComplete);

        // Background launcher becomes ready independently
        var ready = IntentPlanner.MarkWaitReady(context);
        Assert.True(ready?.Ready);
        Assert.Equal("Game Launcher", ready?.App);
    }

    [Fact]
    public void DeniedAccessWithoutScreenOrCanvasTool()
    {
        var context = new PlanContext { WaitingOn = new PendingWait("Launcher", "update pending") };
        var deniedCaps = new PlannerCapabilities(
            hasModel: true,
            usesScreen: false,
            allowActions: false,
            screenPermissionGranted: false,
            accessibilityGranted: false,
            availableTools: new[] { ToolSurface.DirectApp });

        var decision = IntentPlanner.Plan("Paint a night sky in the browser", context, deniedCaps);
        var denied = Assert.IsType<PlanDecision.DenyAccess>(decision);
        Assert.Contains("Screen Capture", denied.Requirement);
        Assert.NotNull(denied.Fallback);
    }

    // MARK: - From guidance to execution and constraint changes

    [Fact]
    public void GuidanceToExecutionAndPartialConstraintPreservation()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();

        // 1. Guidance
        var guideDecision = IntentPlanner.Plan("Can you show me where to change the chart type?", context, caps);
        var guidePlan = Assert.IsType<PlanDecision.Guide>(guideDecision).Plan;
        Assert.Equal(ExecutionMode.Guidance, guidePlan.Mode);
        Assert.Equal(ExecutionMode.Guidance, context.Mode);
        Assert.Equal("chart", context.Referents[ReferentKind.TargetObject]);

        // Weak model tries to click during guidance mode -> guard downgrades to point
        var loopGuard = new PlanLoopGuard(expectedFrontPID: 99, expectedFrontBundle: "POWERPNT");
        var snap = new WorkspaceSnapshot(99, "PowerPoint", "POWERPNT");
        var guidedVerdict = loopGuard.Evaluate(new Step("click", X: 0.72, Y: 0.34), snap, context, caps);
        var pointAction = Assert.IsType<LoopGuardVerdict.DowngradeToGuidance>(guidedVerdict).Step;
        Assert.Equal("point", pointAction.Action);

        // 2. Shift from guidance to execution
        var execDecision = IntentPlanner.Plan("Turn this into a bar chart and move the legend below it.", context, caps);
        var execPlan = Assert.IsType<PlanDecision.Execute>(execDecision).Plan;
        Assert.Equal(ExecutionMode.Execution, execPlan.Mode);
        Assert.Equal(PlanModeShift.GuidanceToExecution, execPlan.ModeShift);
        Assert.True(execPlan.ClearGuidanceOverlay);
        Assert.Equal(new Dictionary<string, string> { ["chartType"] = "bar", ["legend"] = "below" }, execPlan.Constraints);

        // 3. Revise one constraint while preserving the other
        var reviseDecision = IntentPlanner.Plan("Keep the bar chart, but put the legend on the right.", context, caps);
        var revision = Assert.IsType<PlanDecision.Revise>(reviseDecision).Revision;
        Assert.Equal(PlanRevisionKind.ConstraintChange, revision.Kind);
        Assert.Equal(new Dictionary<string, string> { ["chartType"] = "bar" }, revision.PreservedConstraints);
        Assert.Equal(new Dictionary<string, string> { ["legend"] = "right" }, revision.UpdatedConstraints);
        Assert.Equal(new Dictionary<string, string> { ["chartType"] = "bar", ["legend"] = "right" }, revision.Plan.Constraints);

        string directive = IntentPlanner.PromptDirective(context, reviseDecision);
        Assert.Contains("chartType=bar", directive);
        Assert.Contains("legend=right", directive);
    }

    [Fact]
    public void DeniedExecutionWhenAccessibilityRevoked()
    {
        var context = new PlanContext();
        var readOnlyCaps = new PlannerCapabilities(
            hasModel: true,
            usesScreen: true,
            allowActions: true,
            screenPermissionGranted: true,
            accessibilityGranted: false,
            availableTools: new[] { ToolSurface.Vision });

        var decision = IntentPlanner.Plan("Turn this into a bar chart and move the legend below it.", context, readOnlyCaps);
        var denied = Assert.IsType<PlanDecision.DenyAccess>(decision);
        Assert.Contains("Desktop Control", denied.Requirement);
        Assert.Equal(ExecutionMode.Guidance, denied.Fallback?.Mode);
    }

    // MARK: - Correct a mishearing and consult a source

    [Fact]
    public void MishearingRecoverySourceExtractionAndUnrelatedEditBlock()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();
        var launchArticle = new SourceCandidate(
            "s1",
            "Meet Skydive",
            "https://example.com/meet-skydive",
            new[]
            {
                "Overview: Skydive helps you operate desktop apps by voice or text.",
                "Availability: At launch in the EU, Skydive is available to Business Premium seats while Pro access rolls out later."
            });

        var decision = IntentPlanner.Plan(
            "Check Skydive availability in the EU.",
            context,
            caps,
            workspaceSummary: "Front app: Paint Canvas",
            availableSources: new[] { launchArticle },
            lastReply: "I sampled too dark a shade and undid the fill.");

        var recovery = Assert.IsType<PlanDecision.RecoverMishearing>(decision).Recovery;
        Assert.Contains("I misheard", recovery.Acknowledgement);
        Assert.False(recovery.AllowWorkspaceEdits);
        Assert.Equal(ToolSurface.BrowserSearch, recovery.Tool);
        Assert.Equal("Meet Skydive", recovery.SourceExtraction?.Title);
        Assert.Contains("EU", recovery.SourceExtraction!.RelevantParagraph);
        Assert.Equal(new[] { "Business Premium", "Pro" }, recovery.SourceExtraction.Distinctions);

        // Weak model tries to edit the active drawing during source lookup -> blocked!
        var loopGuard = new PlanLoopGuard();
        var canvasSnap = new WorkspaceSnapshot(77, "SketchPad", "sketchpad");
        var editVerdict = loopGuard.Evaluate(new Step("click", X: 0.5, Y: 0.5), canvasSnap, context, caps);
        var blocked = Assert.IsType<LoopGuardVerdict.BlockUnrelatedEdit>(editVerdict);
        Assert.Contains("SketchPad", blocked.Reason);

        // Weak model emits an off-topic done reply -> retry!
        var offTopicVerdict = loopGuard.Evaluate(
            new Step("done", Message: "Undid the dark fill on the canvas."), canvasSnap, context, caps);
        var retry = Assert.IsType<LoopGuardVerdict.Retry>(offTopicVerdict);
        Assert.Contains("Skydive availability in the EU", retry.Reason);
    }

    [Fact]
    public void AmbiguousSourceLookupClarifiesAndResolves()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();
        var sources = new[]
        {
            new SourceCandidate("blog", "Meet Skydive Launch Post", "https://example.com/launch",
                new[] { "Availability: EU launch covers Business Premium before Pro." }),
            new SourceCandidate("help", "Skydive EU Help Center", "https://example.com/help-eu",
                new[] { "Availability: Regional eligibility in Europe depends on Business Premium or Pro plan." })
        };

        var first = IntentPlanner.Plan("Check Skydive availability in the EU.", context, caps, availableSources: sources);
        var clarification = Assert.IsType<PlanDecision.Clarify>(first).Request;
        Assert.Equal(CandidateKind.Source, clarification.Kind);
        Assert.Equal(2, clarification.Candidates.Count);

        var second = IntentPlanner.Plan("The second one", context, caps);
        var plan = Assert.IsType<PlanDecision.Execute>(second).Plan;
        Assert.True(plan.ReadOnlyLookup);
        Assert.Equal("Skydive EU Help Center", plan.Referents[ReferentKind.SourceQuery]);
    }

    // MARK: - Loop Guards, Retries, Changed Target & Cancellation Deferral

    [Fact]
    public void LoopGuardDetectsRepeatedStepsOscillationRetriesAndChangedTarget()
    {
        var context = new PlanContext { Mode = ExecutionMode.Execution };
        var caps = new PlannerCapabilities();

        // 1. Repeated unchanged screen attempts (baseline Attempt)
        var repeatGuard = new PlanLoopGuard(maxSteps: 10, maxRepeats: 2, maxRetries: 2, expectedFrontPID: 10, expectedFrontBundle: "notepad");
        var pixels = Enumerable.Repeat((byte)40, 1024).ToArray();
        var snap = new WorkspaceSnapshot(10, "Notepad", "notepad", validControlIDs: new[] { 1, 2 }, pixels: pixels);
        var weak = new WeakModelFixture(
            new Step("click", X: 0.3, Y: 0.4),
            new Step("click", X: 0.301, Y: 0.4),
            new Step("click", X: 0.3, Y: 0.401));
        Assert.Equal(new LoopGuardVerdict.Allow(new Step("click", X: 0.3, Y: 0.4)), repeatGuard.Evaluate(weak.NextStep(), snap, context, caps));
        Assert.Equal(new LoopGuardVerdict.Allow(new Step("click", X: 0.301, Y: 0.4)), repeatGuard.Evaluate(weak.NextStep(), snap, context, caps));
        var repeatPause = Assert.IsType<LoopGuardVerdict.Pause>(repeatGuard.Evaluate(weak.NextStep(), snap, context, caps));
        Assert.Contains("unchanged", repeatPause.Reason);

        // 2. Oscillation A -> B -> A -> B
        var oscGuard = new PlanLoopGuard(maxSteps: 10, maxRepeats: 3, maxRetries: 2, expectedFrontPID: 10);
        var noPixelSnap = new WorkspaceSnapshot(10, "Notepad");
        var stepA = new Step("click", X: 0.2, Y: 0.2);
        var stepB = new Step("click", X: 0.8, Y: 0.8);
        Assert.Equal(new LoopGuardVerdict.Allow(stepA), oscGuard.Evaluate(stepA, noPixelSnap, context, caps));
        Assert.Equal(new LoopGuardVerdict.Allow(stepB), oscGuard.Evaluate(stepB, noPixelSnap, context, caps));
        Assert.Equal(new LoopGuardVerdict.Allow(stepA), oscGuard.Evaluate(stepA, noPixelSnap, context, caps));
        var oscPause = Assert.IsType<LoopGuardVerdict.Pause>(oscGuard.Evaluate(stepB, noPixelSnap, context, caps));
        Assert.Contains("alternating", oscPause.Reason);

        // 3. Invalid control ID retries then pauses
        var retryGuard = new PlanLoopGuard(maxSteps: 10, maxRepeats: 2, maxRetries: 2, expectedFrontPID: 10);
        var badControl = new Step("click", Control: 9);
        Assert.IsType<LoopGuardVerdict.Retry>(retryGuard.Evaluate(badControl, snap, context, caps));
        Assert.IsType<LoopGuardVerdict.Retry>(retryGuard.Evaluate(badControl, snap, context, caps));
        var retryPause = Assert.IsType<LoopGuardVerdict.Pause>(retryGuard.Evaluate(badControl, snap, context, caps));
        Assert.Contains("retries", retryPause.Reason);

        // 4. Changed target window mid-execution
        var movedSnap = new WorkspaceSnapshot(55, "Edge", "msedge");
        var movedPause = Assert.IsType<LoopGuardVerdict.Pause>(
            repeatGuard.Evaluate(new Step("click", X: 0.5, Y: 0.5), movedSnap, context, caps));
        Assert.Contains("Edge", movedPause.Reason);
    }

    [Fact]
    public void CancellationIsDeferredToN07AndParallelAssignmentIsPreserved()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();

        foreach (string command in new[] { "stop", "Cancel.", "disconnect", "stop listening", "never mind" })
        {
            var decision = IntentPlanner.Plan(command, context, caps);
            Assert.Equal(command, Assert.IsType<PlanDecision.DeferCancellation>(decision).RawInput);
        }

        var parallelDecision = IntentPlanner.Plan("While you're doing that, turn this into a bar chart", context, caps);
        var plan = Assert.IsType<PlanDecision.Execute>(parallelDecision).Plan;
        Assert.True(plan.Parallel);
        Assert.Equal("bar", plan.Constraints["chartType"]);
    }

    [Fact]
    public void ThreeWayWrongTargetClarificationMalformedActionRetryAndCapabilityMapping()
    {
        var context = new PlanContext();
        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.Endpoints[Profile.Chat], Model = "gpt-test", AllowActions = true, ScreenContext = true };
        var caps = PlannerCapabilities.From(settings, screenPermissionGranted: true, accessibilityGranted: true);
        Assert.True(caps.CanExecuteDesktopActions);
        Assert.Contains(ToolSurface.Vision, caps.AvailableTools);

        var denied = PlannerCapabilities.From(settings, screenPermissionGranted: false, accessibilityGranted: false);
        Assert.False(denied.CanExecuteDesktopActions);
        Assert.DoesNotContain(ToolSurface.Vision, denied.AvailableTools);

        var three = new[]
        {
            new CandidateOption("a1", "Andrew Hanly", "ahanly@example.com", CandidateKind.Contact),
            new CandidateOption("a2", "Andrew Park", "apark@example.com", CandidateKind.Contact),
            new CandidateOption("a3", "Andrew Patel", "apatel@example.com", CandidateKind.Contact)
        };
        IntentPlanner.Plan("Write it to Andrew", context, caps, candidates: three);
        var forked = context.Forked();
        Assert.Null(forked.PendingClarification);

        var narrowed = IntentPlanner.Plan("No, the other one", context, caps);
        var remaining = Assert.IsType<PlanDecision.Clarify>(narrowed).Request;
        Assert.Equal(new[] { "a2", "a3" }, remaining.Candidates.Select(c => c.Id));

        var chosen = IntentPlanner.Plan("Patel", context, caps);
        Assert.Contains("apatel@example.com", Assert.IsType<PlanDecision.HoldForReview>(chosen).DraftSummary);

        // Malformed action from weak model triggers retry then pause.
        var guardState = new PlanLoopGuard(maxSteps: 10, maxRepeats: 2, maxRetries: 1);
        var snap = new WorkspaceSnapshot(1, "Notepad");
        var malformed = new Step("click", X: 1.5, Y: 0.2);
        Assert.IsType<LoopGuardVerdict.Retry>(guardState.Evaluate(malformed, snap, context, caps));
        Assert.IsType<LoopGuardVerdict.Pause>(guardState.Evaluate(malformed, snap, context, caps));
    }

    // MARK: - Behavior the Windows port has to keep

    [Fact]
    public void CapabilitiesFollowTheProfileKind()
    {
        var offline = PlannerCapabilities.From(Profile.Offline, screenPermissionGranted: true, accessibilityGranted: true);
        Assert.False(offline.HasModel);
        Assert.Equal(
            new[] { ToolSurface.DirectApp, ToolSurface.NamedControl, ToolSurface.Tools, ToolSurface.MovieEdit, ToolSurface.ChartEdit },
            offline.AvailableTools.OrderBy(t => t));
        Assert.Equal(offline, PlannerCapabilities.From(null, screenPermissionGranted: true, accessibilityGranted: true));

        var local = PlannerCapabilities.From(Profile.Local, screenPermissionGranted: false, accessibilityGranted: false);
        Assert.True(local.HasModel);
        Assert.Contains(ToolSurface.MovieEdit, local.AvailableTools);
        Assert.Contains(ToolSurface.Tools, local.AvailableTools);
        Assert.DoesNotContain(ToolSurface.Vision, local.AvailableTools);

        var watching = PlannerCapabilities.From(new Profile { Model = "m", ScreenContext = true }, screenPermissionGranted: true, accessibilityGranted: true);
        Assert.False(watching.CanExecuteDesktopActions);
        Assert.Equal(
            new[] { ToolSurface.DirectApp, ToolSurface.Vision, ToolSurface.BrowserSearch, ToolSurface.DraftComposer, ToolSurface.CanvasPaint },
            watching.AvailableTools.OrderBy(t => t));

        // A profile without screen context sees nothing and gets no screen tools, as on the Mac.
        var blind = PlannerCapabilities.From(
            new Profile { Model = "m", ScreenContext = false, AllowActions = true }, screenPermissionGranted: true, accessibilityGranted: true);
        Assert.False(blind.UsesScreen);
        Assert.False(blind.CanObserveScreen);
        Assert.True(blind.CanExecuteDesktopActions);
        Assert.Equal(new[] { ToolSurface.DirectApp }, blind.AvailableTools);
        var seeing = PlannerCapabilities.From(
            new Profile { Model = "m", ScreenContext = true, AllowActions = true }, screenPermissionGranted: true, accessibilityGranted: true);
        Assert.Equal(Enum.GetValues<ToolSurface>().Where(t => t != ToolSurface.MovieEdit), seeing.AvailableTools.OrderBy(t => t));
        // A profile saved before the option existed keeps using the screen.
        Assert.True(PlannerCapabilities.From(new Profile { Model = "m", ScreenContext = null }, true, true).UsesScreen);
        Assert.False(PlannerCapabilities.From(new Profile { Model = "m" }, true, true).UsesScreen);

        var extra = PlannerCapabilities.From(new Profile { Model = "m" }, false, false, new[] { ToolSurface.MovieEdit });
        Assert.Contains(ToolSurface.MovieEdit, extra.AvailableTools);
        Assert.Equal("\"tools\"", Json.Encode(ToolSurface.Tools));
    }

    [Fact]
    public void DecisionsCompareByContentAndCopiesStayIndependent()
    {
        var a = new PlanContext();
        var b = new PlanContext();
        var caps = new PlannerCapabilities();
        var first = IntentPlanner.Plan("Turn this into a bar chart and move the legend below it.", a, caps);
        var second = IntentPlanner.Plan("Turn this into a bar chart and move the legend below it.", b, caps);
        Assert.Equal(first, second);
        Assert.Equal(a, b);
        Assert.Equal(new PlannerCapabilities(), caps);

        var fork = a.Forked();
        fork.Constraints["legend"] = "right";
        fork.Referents[ReferentKind.Property] = "legend";
        fork.RejectedLabels.Add("chart");
        Assert.Equal("below", a.Constraints["legend"]);
        Assert.False(a.Referents.ContainsKey(ReferentKind.Property));
        Assert.Empty(a.RejectedLabels);
        Assert.NotEqual(a, fork);

        // A decision keeps the constraints of its own turn.
        var plan = ((PlanDecision.Execute)first).Plan;
        IntentPlanner.Plan("Keep the bar chart, but put the legend on the right.", a, caps);
        Assert.Equal("below", plan.Constraints["legend"]);
        Assert.Equal("right", a.Constraints["legend"]);

        var waiting = new PlanContext { WaitingOn = new PendingWait("Launcher", "update pending") };
        var redirect = ((PlanDecision.RedirectAroundWait)IntentPlanner.Plan("Paint Starry Night", waiting, caps)).Redirect;
        waiting.IncrementalPlan!.CompleteCurrentStage();
        Assert.Equal("fill", redirect.IncrementalPlan?.CurrentStage?.Id);
        Assert.Equal("palette", waiting.IncrementalPlan.CurrentStage?.Id);
    }

    [Fact]
    public void DraftOnlyHoldsForTheWholePlanAndTheStepBudgetStopsALoop()
    {
        var context = new PlanContext();
        var caps = new PlannerCapabilities();
        var one = new[] { new CandidateOption("c1", "Andrew Hanly", "ahanly@example.com", CandidateKind.Contact) };

        var hold = Assert.IsType<PlanDecision.HoldForReview>(IntentPlanner.Plan("Email it to Andrew", context, caps, candidates: one));
        Assert.Equal("Draft addressed to Andrew Hanly. Review or add content before sending.", hold.Reason);
        Assert.Equal("To: Andrew Hanly <ahanly@example.com> (unsent draft)", hold.DraftSummary);
        Assert.Equal(ToolSurface.DraftComposer, hold.Plan.Tool);

        var next = Assert.IsType<PlanDecision.Execute>(IntentPlanner.Plan("Make the subject line shorter", context, caps)).Plan;
        Assert.True(next.DraftOnly);
        Assert.Contains("Safety: Stop with a draft. Do not send or submit.", IntentPlanner.PromptDirective(context, new PlanDecision.Execute(next)));

        // A source lookup ends the draft and allows input only in a browser.
        IntentPlanner.Plan("Look up Skydive availability", context, caps, availableSources: new[]
        {
            new SourceCandidate("s", "Launch", sections: new[] { "Availability: EU first." })
        });
        Assert.False(context.DraftOnly);
        Assert.True(context.ReadOnlySourceLookup);
        var guardrail = new PlanLoopGuard(maxSteps: 3);
        var browser = new WorkspaceSnapshot(5, "Microsoft Edge", "msedge");
        for (int i = 0; i < 3; i++)
            Assert.IsType<LoopGuardVerdict.Allow>(guardrail.Evaluate(new Step("scroll", X: 0.5, Y: 0.5, Pixels: 100 + i * 200), browser, context, caps));
        var pause = Assert.IsType<LoopGuardVerdict.Pause>(guardrail.Evaluate(new Step("click", X: 0.1, Y: 0.1), browser, context, caps));
        Assert.Equal("Paused after 3 actions. Send a new request to continue.", pause.Reason);
        Assert.Equal(3, guardrail.StepCount);
        Assert.Equal(3, guardrail.History.Count);

        // The same step with no pixels to compare stops after the allowed repeats.
        var blind = new PlanLoopGuard();
        var open = new PlanContext();
        var notes = new WorkspaceSnapshot(8, "Notepad");
        var press = new Step("key", Text: "down");
        Assert.IsType<LoopGuardVerdict.Allow>(blind.Evaluate(press, notes, open, caps));
        Assert.IsType<LoopGuardVerdict.Allow>(blind.Evaluate(press, notes, open, caps));
        Assert.Equal("Repeated the same action 3 times without progress. Paused.",
            Assert.IsType<LoopGuardVerdict.Pause>(blind.Evaluate(press, notes, open, caps)).Reason);
    }

    [Fact]
    public void GuardValidatesStepsAndGuidesWhenActionsAreOff()
    {
        var caps = new PlannerCapabilities();
        var context = new PlanContext();
        var snap = new WorkspaceSnapshot(3, "Notepad", controlLabels: new Dictionary<int, string> { [2] = "Send to Andrew Hanly" });

        foreach (var bad in new[]
        {
            new Step("type"),
            new Step("type", Text: "a​b"),
            new Step("type", Text: "line\nbreak"),
            new Step("type", Text: new string('a', 241)),
            new Step("key", Text: "space"),
            new Step("scroll", X: 0.5, Y: 0.5, Pixels: 0),
            new Step("scroll", X: 0.5, Y: 0.5, Pixels: 1201),
            new Step("highlight", X: 0.6, Y: 0.5, Width: 0.5, Height: 0.1),
            new Step("click", X: 0.5, Y: 0.5, Control: 2),
            new Step("click", Control: 49),
            new Step("scroll", Control: 2),
            new Step("done", Message: new string('m', 2049)),
            new Step("launch")
        })
        {
            var retry = Assert.IsType<LoopGuardVerdict.Retry>(new PlanLoopGuard().Evaluate(bad, snap, context, caps));
            Assert.Equal("Invalid action from model. Try again.", retry.Reason);
            Assert.Equal("Emit one valid Action JSON with normalized coordinates or a listed control ID.", retry.PromptHint);
        }
        foreach (var good in new[]
        {
            new Step("type", Text: new string('a', 240)),
            new Step("key", Text: "return"),
            new Step("highlight", X: 0.5, Y: 0.5, Width: 0.5, Height: 0.5),
            new Step("point", Control: 1),
            new Step("done")
        })
            Assert.IsType<LoopGuardVerdict.Allow>(new PlanLoopGuard().Evaluate(good, snap, context, caps));

        context.RejectedLabels.Add("andrew hanly");
        var rejected = Assert.IsType<LoopGuardVerdict.Retry>(new PlanLoopGuard().Evaluate(new Step("click", Control: 2), snap, context, caps));
        Assert.Equal("Control “Send to Andrew Hanly” was rejected by the user.", rejected.Reason);

        var noActions = new PlannerCapabilities(allowActions: false);
        var guided = Assert.IsType<LoopGuardVerdict.DowngradeToGuidance>(
            new PlanLoopGuard().Evaluate(new Step("click", X: 0.25, Y: 0.75), snap, new PlanContext(), noActions));
        Assert.Equal(new Step("point", Message: "Guide only · Click at the pointer", X: 0.25, Y: 0.75), guided.Step);
        Assert.Equal("Actions are disabled or Desktop Control is not available.", guided.Reason);
        var typed = Assert.IsType<LoopGuardVerdict.Pause>(
            new PlanLoopGuard().Evaluate(new Step("type", Text: "hello"), snap, new PlanContext(), noActions));
        Assert.Equal("Cannot execute “Type “hello”” without action permission.", typed.Reason);

        var moved = new PlanLoopGuard(expectedFrontBundle: "notepad");
        Assert.Equal("The active app changed to Paint. Try again.", Assert.IsType<LoopGuardVerdict.Pause>(
            moved.Evaluate(new Step("click", X: 0.5, Y: 0.5), new WorkspaceSnapshot(3, "Paint", "mspaint"), new PlanContext(), caps)).Reason);
        moved.ResetTarget(3, "mspaint");
        Assert.IsType<LoopGuardVerdict.Allow>(
            moved.Evaluate(new Step("click", X: 0.5, Y: 0.5), new WorkspaceSnapshot(3, "Paint", "mspaint"), new PlanContext(), caps));
    }

    [Fact]
    public void GrammarsMatchTheSameTextAsTheMac()
    {
        var caps = new PlannerCapabilities();
        PlanDecision Ask(string input, PlanContext? context = null) => IntentPlanner.Plan(input, context ?? new PlanContext(), caps);

        // Empty input, and cancellation behind a parallel cue.
        Assert.Equal("What would you like me to do?", Assert.IsType<PlanDecision.Clarify>(Ask("  \n ")).Request.Question);
        Assert.Equal("Meanwhile, cancel!", Assert.IsType<PlanDecision.DeferCancellation>(Ask("Meanwhile, cancel!")).RawInput);
        Assert.IsType<PlanDecision.DeferCancellation>(Ask("¡Quit!"));
        Assert.IsNotType<PlanDecision.DeferCancellation>(Ask("stop the video"));

        // Stopping criteria: any case, an optional "no", and one line only.
        var seek = Assert.IsType<PlanDecision.Revise>(Ask("SEEK where the logo appears!?")).Revision;
        Assert.Equal("where the logo appears", seek.UpdatedConstraints["stoppingCriterion"]);
        Assert.Empty(seek.RemovedConstraints);
        Assert.Equal(ToolSurface.MovieEdit, seek.Plan.Tool);
        Assert.IsNotType<PlanDecision.Revise>(Ask("pause it when he is\non stage"));
        Assert.IsNotType<PlanDecision.Revise>(Ask("pause it whenever"));

        // Relative follow-ups: digits of any script, a closed list of words, nothing after the direction.
        var scale = new PlanContext();
        scale.Referents[ReferentKind.TargetObject] = "clip";
        var lower = Assert.IsType<PlanDecision.Revise>(Ask("٣ lower.", scale)).Revision;
        Assert.Equal("lower ٣", lower.UpdatedConstraints["relativeDelta"]);
        Assert.Equal("Adjust clip lower ٣", scale.ActiveGoal);
        Assert.Equal("clip", lower.ResolvedReferent);
        var ask = Assert.IsType<PlanDecision.Clarify>(Ask("Go 20 Bigger")).Request;
        Assert.Equal("Which property should I adjust by go 20 bigger?", ask.Question);
        Assert.IsNotType<PlanDecision.Revise>(Ask("go six more", scale));
        Assert.IsNotType<PlanDecision.Revise>(Ask("go ten more please", scale));

        // Recipients: the name is at most 41 characters and starts with a letter.
        var andrew = new[] { new CandidateOption("c", "Andrew Hanly", "a.hanly@example.com", CandidateKind.Contact) };
        Assert.IsType<PlanDecision.HoldForReview>(IntentPlanner.Plan("please SEND a message to a.hanly?!", new PlanContext(), caps, candidates: andrew));
        Assert.IsType<PlanDecision.HoldForReview>(IntentPlanner.Plan("Draft to hanly", new PlanContext(), caps, candidates: andrew));
        Assert.IsNotType<PlanDecision.HoldForReview>(IntentPlanner.Plan("Write it to 4ndrew", new PlanContext(), caps, candidates: andrew));
        Assert.IsNotType<PlanDecision.HoldForReview>(IntentPlanner.Plan("Write it to Andrew, then send", new PlanContext(), caps, candidates: andrew));
        var unknown = new PlanContext();
        Assert.IsType<PlanDecision.Execute>(IntentPlanner.Plan("Write it to Zed", unknown, caps, candidates: andrew));
        Assert.True(unknown.DraftOnly);
        Assert.Equal("email draft", unknown.Referents[ReferentKind.TargetObject]);

        // Source queries lose their lead-in whichever way it was said.
        string Query(string input)
        {
            var context = new PlanContext();
            Ask(input, context);
            return context.Referents[ReferentKind.SourceQuery];
        }
        Assert.Equal("the EU price", Query("No, I asked about the EU price."));
        Assert.Equal("the EU price", Query("You misheard me — check the EU price"));
        Assert.Equal("the EU price", Query("I meant look up the EU price"));
        Assert.Equal("the EU price", Query("Please VERIFY  the EU price!"));
        var heard = Assert.IsType<PlanDecision.RecoverMishearing>(Ask("You misheard, please check the EU price")).Recovery;
        Assert.Equal("I misheard — checking the EU price.", heard.Acknowledgement);
        Assert.Equal("", heard.OriginalReply);
        Assert.Null(heard.SourceExtraction);

        // Whole words decide a mishearing, and "pro" inside "process" is not a plan.
        Assert.True(IntentPlanner.IsLikelyMishearing("Is it available in Europe?", "Filled the canvas."));
        Assert.False(IntentPlanner.IsLikelyMishearing("Is it available in Europe?", "The repainted canvases are ready."));
        Assert.False(IntentPlanner.IsLikelyMishearing("Is it available in Europe?", "The canvas is available on the Pro plan."));
        Assert.True(IntentPlanner.IsLikelyMishearing("Summarize the process", "I used the brush."));
        Assert.False(IntentPlanner.IsLikelyMishearing("", "I used the brush."));

        // The best section wins, the first one on a tie, and nothing when no section relates.
        var source = new SourceCandidate("s", "Guide", "https://example.com", new[] { "Pricing: Team seats.", "Pricing: Team seats for Edu." });
        Assert.Equal("Pricing: Team seats.", IntentPlanner.ExtractSourceAnswer("team pricing", source)?.RelevantParagraph);
        Assert.Equal(new[] { "Team", "Edu" }, IntentPlanner.ExtractSourceAnswer("edu seats pricing", source)?.Distinctions);
        Assert.Null(IntentPlanner.ExtractSourceAnswer("weather", source));
        Assert.Null(IntentPlanner.ExtractSourceAnswer("team", new SourceCandidate("e", "Empty")));

        // Ordinals and a bare number choose among the candidates on offer.
        var windows = new[]
        {
            new CandidateOption("w1", "Budget", null, CandidateKind.Window),
            new CandidateOption("w2", "Forecast", null, CandidateKind.Window),
            new CandidateOption("w3", "Notes", null, CandidateKind.Window)
        };
        string Pick(string answer)
        {
            var context = new PlanContext();
            var asked = Assert.IsType<PlanDecision.Clarify>(IntentPlanner.Plan("Close the window", context, caps, candidates: windows)).Request;
            Assert.Equal("Which option did you mean? Several windows match.", asked.Question);
            return Assert.IsType<PlanDecision.Revise>(IntentPlanner.Plan(answer, context, caps)).Revision.SelectedCandidate!.Id;
        }
        Assert.Equal("w2", Pick("2"));
        Assert.Equal("w3", Pick("the last one"));
        Assert.Equal("w3", Pick("option 3"));
        Assert.Equal("w1", Pick("#1"));
        Assert.Equal("w2", Pick("forecast"));
    }

    [Fact]
    public void RequestsShiftBetweenGuidanceExecutionAndWaiting()
    {
        var caps = new PlannerCapabilities();
        var context = new PlanContext();

        var open = Assert.IsType<PlanDecision.Execute>(IntentPlanner.Plan("Open Notepad", context, caps)).Plan;
        Assert.Equal(ToolSurface.DirectApp, open.Tool);
        Assert.Equal(PlanModeShift.None, open.ModeShift);

        var guide = Assert.IsType<PlanDecision.Guide>(IntentPlanner.Plan("Where is the save button?", context, caps)).Plan;
        Assert.Equal(PlanModeShift.ExecutionToGuidance, guide.ModeShift);
        Assert.Equal(ToolSurface.Vision, guide.Tool);
        Assert.StartsWith("Mode: GUIDE ONLY (point/highlight only, never click or type)\nActive goal: Where is the save button?",
            IntentPlanner.PromptDirective(context, new PlanDecision.Guide(guide)));

        var revise = Assert.IsType<PlanDecision.Revise>(IntentPlanner.Plan("Actually hide the legend", context, caps)).Revision;
        Assert.Equal(PlanModeShift.GuidanceToExecution, revise.Plan.ModeShift);
        Assert.True(revise.Plan.ClearGuidanceOverlay);
        Assert.Equal("hidden", context.Constraints["legend"]);

        // A wait in the background sends any new request around it, and the wait stays as it was.
        var waiting = new PlanContext { WaitingOn = new PendingWait("Installer", "download running", "Install the update") };
        var around = Assert.IsType<PlanDecision.RedirectAroundWait>(IntentPlanner.Plan("Rename the file", waiting, caps));
        Assert.Null(around.Redirect.IncrementalPlan);
        Assert.Equal("Installer", waiting.WaitingOn?.App);
        Assert.Equal("Browser", waiting.Referents[ReferentKind.TargetApp]);
        Assert.False(waiting.Referents.ContainsKey(ReferentKind.TargetObject));
        Assert.EndsWith("Background wait: Installer (download running). Focus on Rename the file.",
            IntentPlanner.PromptDirective(waiting, around));

        // Speaking of a wait starts one when nothing is tracked yet.
        var fresh = new PlanContext { ActiveGoal = "Update the game" };
        var painted = Assert.IsType<PlanDecision.RedirectAroundWait>(
            IntentPlanner.Plan("While it updates, draw a tree", fresh, caps)).Redirect;
        Assert.Equal(new PendingWait("Background app", "update pending", "Update the game"), painted.WaitingOn);
        Assert.Equal("canvas", fresh.Referents[ReferentKind.TargetObject]);
        Assert.Null(IntentPlanner.MarkWaitReady(new PlanContext()));

        // Without action permission only local fallbacks run.
        var readOnly = new PlannerCapabilities(accessibilityGranted: false, availableTools: new[] { ToolSurface.DirectApp, ToolSurface.Tools });
        Assert.IsType<PlanDecision.Execute>(IntentPlanner.Plan("Open Calculator", new PlanContext(), readOnly));
        Assert.Equal(ToolSurface.Tools,
            Assert.IsType<PlanDecision.Execute>(IntentPlanner.Plan("Make it a pie chart", new PlanContext(), readOnly)).Plan.Tool);
        var denied = Assert.IsType<PlanDecision.DenyAccess>(IntentPlanner.Plan("Rename the file", new PlanContext(), readOnly));
        Assert.Equal("Enable Desktop Control and allow actions in Doom's Magic settings to perform this edit.", denied.Requirement);
        Assert.Equal(new FallbackHint(ExecutionMode.Guidance, "Switch to guidance mode to point at the control."), denied.Fallback);

        var blind = new PlannerCapabilities(hasModel: false, usesScreen: false, availableTools: Array.Empty<ToolSurface>());
        Assert.Equal("Enable Screen Capture and screen context to show where controls are.",
            Assert.IsType<PlanDecision.DenyAccess>(IntentPlanner.Plan("Point to the menu", new PlanContext(), blind)).Requirement);
        Assert.Equal("Enable a model or browser search access to consult sources.",
            Assert.IsType<PlanDecision.DenyAccess>(IntentPlanner.Plan("Check the EU price", new PlanContext(), blind)).Requirement);
    }

    [Fact]
    public void WrongTargetWithoutCandidatesAsksAndRemembersTheRejection()
    {
        var caps = new PlannerCapabilities();
        var context = new PlanContext();
        IntentPlanner.Plan("Turn this into a line chart", context, caps);

        var ask = Assert.IsType<PlanDecision.Clarify>(IntentPlanner.Plan("Wrong chart", context, caps)).Request;
        Assert.Equal("Which chart did you want instead?", ask.Question);
        Assert.Empty(ask.Candidates);
        Assert.False(ask.RemovedPreliminary);
        Assert.Contains("chart", context.RejectedLabels);
        Assert.Contains("Rejected targets (do not select): chart", IntentPlanner.PromptDirective(context, new PlanDecision.Clarify(ask)));

        // Candidates offered with the correction replace the remembered ones.
        var charts = new[]
        {
            new CandidateOption("k1", "Revenue chart", null, CandidateKind.Document),
            new CandidateOption("k2", "Costs chart", null, CandidateKind.Document),
            new CandidateOption("k3", "Margin chart", null, CandidateKind.Document)
        };
        var picking = new PlanContext { LastSelectedCandidate = charts[0] };
        var two = Assert.IsType<PlanDecision.Clarify>(IntentPlanner.Plan("Not that one", picking, caps, candidates: charts)).Request;
        Assert.Equal("Which target? 2 documents remain.", two.Question);
        Assert.Equal(charts[0], two.Preliminary);
        Assert.True(two.RemovedPreliminary);
        var third = Assert.IsType<PlanDecision.Revise>(IntentPlanner.Plan("Margin", picking, caps)).Revision;
        Assert.Equal("k3", third.SelectedCandidate?.Id);
        Assert.Equal(charts[0], third.RejectedCandidate);
        Assert.Equal("Margin chart", picking.Referents[ReferentKind.TargetObject]);
    }

    [Fact]
    public void AssignmentsSplitParallelAndKeepGoingCues()
    {
        var plain = new Assignment("  Open Notes ");
        Assert.Equal(("Open Notes", false, false), (plain.Prompt, plain.Parallel, plain.KeepExistingRunning));

        var also = new Assignment("Hey, while you are doing that, can u calculate 5*7 too?");
        Assert.Equal(("calculate 5*7", true, true), (also.Prompt, also.Parallel, also.KeepExistingRunning));

        var keep = new Assignment("Keep drawing, but check the EU price");
        Assert.Equal(("check the EU price", true, true), (keep.Prompt, keep.Parallel, keep.KeepExistingRunning));

        var keepOnly = new Assignment("Please keep drawing though.");
        Assert.Equal(("Please keep drawing though.", false, true), (keepOnly.Prompt, keepOnly.Parallel, keepOnly.KeepExistingRunning));

        Assert.False(new Assignment("Also").Parallel);
        Assert.False(new Assignment("Alsop, open it").Parallel);
        Assert.False(new Assignment("Tell me what you're doing").Parallel);
        Assert.Equal("open the report", new Assignment("Don’t stop, open the report").Prompt);
    }
}
