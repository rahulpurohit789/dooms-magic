namespace DoomsMagic;

public class Interruptions
{
    // Parsing, double Escape, human takeover, late model result

    [Fact]
    public void TestInterruptionParsingAndFalsePositiveGuards()
    {
        Assert.Equal(new Interruption.EndVoice(), Interruption.Parse("Can we hang up and end the call?"));
        Assert.Equal(new Interruption.EndVoice(), Interruption.Parse("hang up"));
        Assert.Equal(new Interruption.EndVoice(), Interruption.Parse("Stop listening"));
        Assert.Equal(new Interruption.EndVoice(), Interruption.Parse("disconnect"));
        Assert.Equal(new Interruption.StopTask(null), Interruption.Parse("Hey Doom's Magic, stop!"));
        Assert.Equal(new Interruption.StopTask("drawing in Excalidraw"), Interruption.Parse("stop drawing in Excalidraw"));
        Assert.Equal(new Interruption.StopAll(), Interruption.Parse("stop everything"));
        Assert.Equal(new Interruption.StopAll(), Interruption.Parse("cancel all tasks"));
        Assert.Equal(new Interruption.EmergencyStop(), Interruption.Parse("emergency stop"));
        Assert.Equal(new Interruption.Pause(), Interruption.Parse("Hold on a second"));
        Assert.Equal(new Interruption.HandBack(), Interruption.Parse("I'll take over"));
        Assert.Equal(new Interruption.HandBack(), Interruption.Parse("hand control back"));
        Assert.Equal(new Interruption.ContextCheck(), Interruption.Parse("Did you know what we were just talking about?"));

        // Ensure normal commands and host-domain controls do not trigger assistant interruptions.
        Assert.Null(Interruption.Parse("open StopWatch"));
        Assert.Null(Interruption.Parse("stop the music"));
        Assert.Null(Interruption.Parse("pause the video when he's on stage"));
        Assert.Null(Interruption.Parse("cancel the meeting"));
        Assert.Null(Interruption.Parse("write a note saying don't stop"));
        Assert.Null(Interruption.Parse("   "));
    }

    [Fact]
    public void TestInterruptionEffectsDistinguishHangUpStopAndEmergency()
    {
        var hangUp = new Interruption.EndVoice().Effect;
        Assert.True(hangUp.StopVoice);
        Assert.False(hangUp.CancelAllWorkers);
        Assert.True(hangUp.PreserveOverlays);
        Assert.True(hangUp.LeaveFieldAvailable);
        Assert.False(hangUp.UndoesHostActions);
        Assert.Equal("Control computer", hangUp.FieldLabel);

        var stopTask = new Interruption.StopTask(null).Effect;
        Assert.True(stopTask.CancelActiveWorker);
        Assert.False(stopTask.StopVoice);
        Assert.True(stopTask.PreserveOverlays);
        Assert.True(stopTask.LeaveFieldAvailable);
        Assert.False(stopTask.UndoesHostActions);
        Assert.True(stopTask.Durable);

        var emergency = new Interruption.EmergencyStop().Effect;
        Assert.True(emergency.CancelAllWorkers);
        Assert.True(emergency.StopVoice);
        Assert.True(emergency.DismissPendingApproval);
        Assert.False(emergency.UndoesHostActions);
    }

    [Fact]
    public void TestEscapeKeyDoubleTapAndCaretBehavior()
    {
        var handler = new EscapeKeyHandler(doubleTapWindow: 1.0);

        // Single Esc with blinking caret and non-empty draft clears draft and hints toward Stop / double Esc.
        var caretActive = new EscapeKeyHandler.Context(
            Compact: false,
            HasCaretFocus: true,
            DraftIsEmpty: false,
            HasActiveTask: true,
            IsListening: true);
        var first = handler.HandleEscape(10.0, caretActive);
        var cleared = Assert.IsType<EscapeKeyHandler.Decision.ClearDraft>(first);
        Assert.Contains("Stop", cleared.Hint);

        // Second Esc within 1.0s triggers emergencyStop.
        var second = handler.HandleEscape(10.6, new EscapeKeyHandler.Context(
            Compact: false,
            HasCaretFocus: true,
            DraftIsEmpty: true,
            HasActiveTask: true,
            IsListening: true));
        Assert.Equal(new EscapeKeyHandler.Decision.EmergencyStop(), second);

        // After emergencyStop resets state, a fresh Esc after > 1.0s does not immediately emergency-stop.
        var afterWindow = handler.HandleEscape(12.0, new EscapeKeyHandler.Context(
            Compact: false,
            HasCaretFocus: false,
            DraftIsEmpty: true,
            HasActiveTask: false,
            IsListening: false));
        Assert.Equal(new EscapeKeyHandler.Decision.FoldField(), afterWindow);

        // Compact + active -> stopActive; compact + idle (after window) -> hideOverlay.
        handler.Reset();
        Assert.Equal(
            new EscapeKeyHandler.Decision.StopActive(),
            handler.HandleEscape(20.0, new EscapeKeyHandler.Context(Compact: true, HasActiveTask: true)));
        Assert.Equal(
            new EscapeKeyHandler.Decision.HideOverlay(),
            handler.HandleEscape(22.0, new EscapeKeyHandler.Context(Compact: true, HasActiveTask: false)));
    }

    [Fact]
    public void TestHumanTakeoverTemporaryYieldVsDurableStop()
    {
        var tracker = new HumanTakeoverTracker(cooldown: 1.5);
        Assert.True(tracker.CanAssistantAct(0.0));

        // Pointer movement temporarily yields control and resumes after cooldown.
        tracker.RecordUserInput(HumanTakeoverTracker.UserInputKind.PointerMove, 10.0);
        Assert.False(tracker.CanAssistantAct(10.5));
        Assert.False(tracker.CanAssistantAct(11.4));
        Assert.True(tracker.CanAssistantAct(11.5));
        Assert.Equal(new HumanTakeoverTracker.ControlOwner.Assistant(), tracker.Owner);

        // Explicit Stop is durable and does NOT resume after cooldown.
        tracker.RecordExplicitStop();
        Assert.False(tracker.CanAssistantAct(12.0));
        Assert.False(tracker.CanAssistantAct(100.0));
        Assert.Equal(new HumanTakeoverTracker.ControlOwner.UserDurable(), tracker.Owner);

        // Only a new task restores assistant control.
        tracker.BeginNewTask();
        Assert.True(tracker.CanAssistantAct(101.0));
    }

    [Fact]
    public async Task TestLateModelResultAfterStopIsDiscarded()
    {
        var guarder = new OperationGuard();
        var workerID = Guid.NewGuid();
        var token = guarder.Begin(workerID);
        string? appliedResult = null;

        var release = new TaskCompletionSource();
        var inFlight = Task.Run(async () =>
        {
            await release.Task;
            return "Late model action: click Send";
        });

        // User hits Stop before the model returns.
        guarder.Invalidate(workerID, InvalidationReason.Stopped);
        Assert.False(guarder.IsCurrent(token));

        release.SetResult();
        string lateResponse = await inFlight;
        var outcome = guarder.Accept(lateResponse, token);
        if (outcome.IsSuccess)
        {
            appliedResult = outcome.Value;
            Assert.Fail("Late model result must not be accepted after Stop");
        }
        else
        {
            Assert.Equal(InvalidationReason.Stopped, outcome.Error!.Reason);
        }

        Assert.Null(appliedResult);
        Assert.Equal(1, guarder.DiscardedLateResultCount);

        // Global Stop All invalidates all workers' tokens too.
        var token2 = guarder.Begin(workerID);
        Assert.True(guarder.IsCurrent(token2));
        guarder.InvalidateAll(InvalidationReason.EmergencyStop);
        Assert.False(guarder.IsCurrent(token2));
    }

    // Connection loss, stalled feedback, offline stop, duplicate suppression

    [Fact]
    public void TestSlowConnectionBelowTaskAndReconnectingReplacesPrimary()
    {
        var monitor = new ConnectionMonitor(slowThreshold: 4.0, stallTimeout: 18.0);

        var start = monitor.BeginRequest("Paint Starry Night", 0.0);
        Assert.Equal(ConnectionPlacement.None, start.Placement);
        Assert.Equal("Paint Starry Night", start.PrimaryLabel);
        Assert.True(start.StopControlVisible);

        // Slow connection sits on a second row below the task title while Stop stays visible.
        var slow = monitor.Tick(5.0);
        Assert.Equal(ConnectionPlacement.SecondaryRowBelowTask, slow.Placement);
        Assert.Equal("Paint Starry Night", slow.PrimaryLabel);
        Assert.Equal("Slow connection", slow.SecondaryAlert);
        Assert.True(slow.StopControlVisible);
        Assert.False(slow.Stalled);
        Assert.True(slow.RequiresHostStateInspection);

        // Extended gap triggers stalled flag.
        var stalled = monitor.Tick(18.5);
        Assert.True(stalled.Stalled);
        Assert.Equal("Slow connection", stalled.SecondaryAlert);

        // Automatic recovery clears warning without a new command, still requiring host inspection.
        var recovered = monitor.ReportActivity(19.0);
        Assert.Equal(new ConnectionState.Connected(), recovered.State);
        Assert.Null(recovered.SecondaryAlert);
        Assert.True(recovered.RequiresHostStateInspection);

        // Connection drop replaces the primary field with Reconnecting…
        var reconnecting = monitor.ReportConnectionDrop(25.0, attempt: 1);
        Assert.Equal(ConnectionPlacement.ReplacesPrimaryField, reconnecting.Placement);
        Assert.Equal("Reconnecting…", reconnecting.PrimaryLabel);
        Assert.True(reconnecting.StopControlVisible);

        // Local Stop works immediately offline and reports remote cancellation as unverified.
        var stopOutcome = monitor.LocalStop(26.0);
        Assert.True(stopOutcome.StoppedLocally);
        Assert.True(stopOutcome.WasOffline);
        Assert.True(stopOutcome.RemoteCancellationUnverified);
        Assert.Equal("Control computer", stopOutcome.FieldLabel);
    }

    [Fact]
    public void TestDuplicateActionGuardPreventsRepeatedEditsAfterReconnect()
    {
        var guarder = new DuplicateActionGuard();
        var taskID = Guid.NewGuid();

        var stroke = new HostEditFingerprint(
            TaskID: taskID,
            AppBundle: "mspaint",
            ActionSummary: "draw dark sky fill",
            BeforeDigest: "canvas-empty",
            AfterDigest: "canvas-dark-fill");
        guarder.RecordCommitted(stroke);

        // Host already reflects the committed edit -> skip duplicate!
        var alreadyApplied = new HostStateSnapshot(
            AppBundle: "mspaint",
            WindowTitle: "Starry Night",
            ContentDigest: "canvas-dark-fill",
            CapturedAt: 10.0);
        Assert.IsType<RetryHostDecision.SkipAlreadyApplied>(guarder.EvaluateRetry(stroke, alreadyApplied));

        // New edit on a canvas that changed unexpectedly -> inspect before acting.
        var swirl = new HostEditFingerprint(
            TaskID: taskID,
            AppBundle: "mspaint",
            ActionSummary: "draw first swirl",
            BeforeDigest: "canvas-dark-fill",
            AfterDigest: null);
        var unexpectedHost = new HostStateSnapshot(
            AppBundle: "mspaint",
            WindowTitle: "Starry Night",
            ContentDigest: "canvas-user-modified",
            CapturedAt: 12.0);
        Assert.IsType<RetryHostDecision.InspectBeforeActing>(guarder.EvaluateRetry(swirl, unexpectedHost));

        // Unchanged host with uncommitted action -> safe to execute.
        Assert.Equal(new RetryHostDecision.SafeToExecute(), guarder.EvaluateRetry(swirl, alreadyApplied));
    }

    // Reconnection and context repair

    [Fact]
    public void TestContextRepairRecordsUncertaintyAndRequiresDuplicateCheck()
    {
        var repair = new ContextRepairTracker();
        repair.RecordActiveTasks(new[] { "Chess", "Drawing", "Music" });

        repair.MarkContextLost(
            reason: "Reconnected after unresponsive session",
            visibleTaskList: new[] { "Chess", "Drawing", "Music" },
            visibleOverlays: new[] { "Task checklist" });

        var reply = repair.AnswerContextCheck();
        Assert.True(reply.IsUncertain);
        Assert.True(reply.NeedsRestatement);
        Assert.StartsWith("I missed the context—I’m not sure", reply.Text);
        Assert.Equal(new[] { "Chess", "Drawing", "Music" }, reply.PreservedTaskList);
        Assert.Equal(new[] { "Task checklist" }, reply.PreservedOverlays);
        Assert.Equal(reply.Text, repair.LastRecordedUncertainty);

        var repairedState = repair.ApplyRestatement(
            "Alex and Peter: we finished chess, drawing, and music; now generate a greeting.",
            tasks: new[] { "Speech greeting" });
        Assert.Equal(
            new ContextRepairTracker.ContinuityState.Repaired(
                SuppliedContext: "Alex and Peter: we finished chess, drawing, and music; now generate a greeting.",
                RestoredTasks: new[] { "Chess", "Drawing", "Music", "Speech greeting" },
                DuplicateCheckRequired: true),
            repairedState);

        repair.AcknowledgeDuplicateCheckComplete();
        var repaired = Assert.IsType<ContextRepairTracker.ContinuityState.Repaired>(repair.State);
        Assert.False(repaired.DuplicateCheckRequired);

        // Verify field and host operation separately on Stop.
        var partialStop = repair.VerifyStopSeparately(fieldCleared: true, hostOperationActive: true);
        Assert.False(partialStop.FullyStopped);
        Assert.True(partialStop.FieldCleared);
        Assert.True(partialStop.HostOperationActive);

        var fullStop = repair.VerifyStopSeparately(fieldCleared: true, hostOperationActive: false);
        Assert.True(fullStop.FullyStopped);
    }

    // Distinguishing aborted, blocked, timed out, changed target, retries

    [Fact]
    public void TestRecoveryPolicyClassifiesAndDecidesAcrossOutcomes()
    {
        var policy = new RecoveryPolicy(maxRetries: 2, baseBackoff: 0.5, maxBackoff: 4.0);

        // 1. Denied access (Accessibility / Screen Recording) -> Blocked, never retried.
        var denied = policy.Classify(new UserIssue("Enable Accessibility in Doom's Magic → Permissions."));
        Assert.Equal("Blocked", denied.CategoryLabel);
        var deniedNotice = Assert.IsType<RecoveryPolicy.Decision.SurfaceNotice>(policy.Decide(denied, attempt: 0));
        Assert.Equal(FeedbackNotice.LayerKind.AutoReviewBlock, deniedNotice.Notice.Layer);
        Assert.Equal(denied, deniedNotice.Outcome);

        // 2. Auto-review block -> Blocked, never retried.
        var autoReview = policy.Classify(new UserIssue("Action blocked by auto-review"));
        Assert.Equal(new OperationOutcome.Blocked(OutcomeSource.Controller, "Action blocked by auto-review", Dismissible: true), autoReview);
        Assert.IsType<RecoveryPolicy.Decision.SurfaceNotice>(policy.Decide(autoReview, attempt: 0));

        // 3. Host abort -> Aborted (source: host), never retried.
        var hostAbort = policy.Classify(new UserIssue("White aborted the game"));
        Assert.Equal(new OperationOutcome.Aborted(OutcomeSource.Host, "White aborted the game", CommittedHostChanges: false), hostAbort);
        var abortNotice = Assert.IsType<RecoveryPolicy.Decision.SurfaceNotice>(policy.Decide(hostAbort, attempt: 0));
        Assert.Equal(FeedbackNotice.LayerKind.HostAbort, abortNotice.Notice.Layer);

        // 4. User cancellation -> Aborted (source: user), never retried.
        var cancelled = policy.Classify(new OperationCanceledException());
        Assert.Equal("Aborted", cancelled.CategoryLabel);
        Assert.IsType<RecoveryPolicy.Decision.Stop>(policy.Decide(cancelled, attempt: 0, cancelled: true));

        // 5. Network timeout -> retries with exponential backoff and inspectHostFirst, then stops.
        var netTimeout = policy.Classify(
            new TaskCanceledException("The request timed out.", new TimeoutException()),
            new RecoveryPolicy.ClassificationContext(Elapsed: 30.0));
        Assert.Equal("Timed out", netTimeout.CategoryLabel);
        Assert.Equal(
            new RecoveryPolicy.Decision.Retry(Delay: 0.5, Attempt: 1, InspectHostFirst: true),
            policy.Decide(netTimeout, attempt: 0));
        Assert.Equal(
            new RecoveryPolicy.Decision.Retry(Delay: 1.0, Attempt: 2, InspectHostFirst: true),
            policy.Decide(netTimeout, attempt: 1));
        Assert.IsType<RecoveryPolicy.Decision.Stop>(policy.Decide(netTimeout, attempt: 2));

        // 6. Host clock expired -> Timed out (hostClockExpired: true), never retried.
        var hostClock = policy.Classify(
            new UserIssue("White lost on time"),
            new RecoveryPolicy.ClassificationContext(Elapsed: 60.0, Remaining: 0.0));
        Assert.Equal(new OperationOutcome.TimedOut(OutcomeSource.Host, Elapsed: 60.0, Remaining: 0.0, HostClockExpired: true), hostClock);
        var clockNotice = Assert.IsType<RecoveryPolicy.Decision.SurfaceNotice>(policy.Decide(hostClock, attempt: 0));
        Assert.Equal(FeedbackNotice.LayerKind.Timeout, clockNotice.Notice.Layer);

        // 7. Changed target -> replan on fresh snapshot up to maxRetries.
        var targetChanged = policy.Classify(
            new UserIssue("The target window changed. Try again."),
            new RecoveryPolicy.ClassificationContext(ExpectedTarget: "Edge", ObservedTarget: "Notepad"));
        Assert.Equal(new OperationOutcome.TargetChanged(Expected: "Edge", Observed: "Notepad"), targetChanged);
        Assert.Equal(
            new RecoveryPolicy.Decision.ReplanOnFreshSnapshot("Target changed from Edge to Notepad; re-reading screen.", Attempt: 1),
            policy.Decide(targetChanged, attempt: 0));

        // 8. Success -> stop with verified host state.
        var success = new OperationOutcome.Succeeded(VerifiedHostState: "Notepad is in front");
        Assert.Equal(
            new RecoveryPolicy.Decision.Stop(success, "Notepad is in front", PreserveOverlays: true),
            policy.Decide(success, attempt: 0));
    }

    [Fact]
    public void TestLayeredFeedbackDismissDoesNotVerifyHostAndReportUsesSeparateLines()
    {
        var feedback = new LayeredFeedbackState();
        var abortNotice = new FeedbackNotice(FeedbackNotice.LayerKind.HostAbort, "White aborted the game");
        var blockNotice = new FeedbackNotice(FeedbackNotice.LayerKind.AutoReviewBlock, "Action blocked by auto-review");
        var saveSheet = new FeedbackNotice(FeedbackNotice.LayerKind.HostDialog, "Photopea save sheet open", dismissible: false);

        feedback.Add(abortNotice);
        feedback.Add(blockNotice);
        feedback.Add(saveSheet);
        Assert.Equal(3, feedback.ActiveNotices.Count);

        // Dismissing auto-review notice only closes the notice; host state remains unverified.
        var dismissed = feedback.Dismiss(blockNotice.Id);
        Assert.True(dismissed.NoticeDismissed);
        Assert.False(dismissed.HostStateVerified);
        Assert.Equal(2, feedback.ActiveNotices.Count);

        // Non-dismissible host dialog cannot be dismissed by controller notice dismissal.
        var sheetDismiss = feedback.Dismiss(saveSheet.Id);
        Assert.False(sheetDismiss.NoticeDismissed);

        var report = new OutcomeReport(
            HostAbort: "White aborted the game",
            BlockMessage: "Action blocked by auto-review",
            HostStateDetail: "Board orientation: White at bottom",
            TimeRemaining: "0:00 (host clock expired)",
            FinalResult: "White lost on time");
        Assert.Equal(5, report.Lines.Count);
        Assert.Equal("Host abort: White aborted the game", report.Lines[0]);
        Assert.Equal("Block message: Action blocked by auto-review", report.Lines[1]);
        Assert.Equal("Host state: Board orientation: White at bottom", report.Lines[2]);
        Assert.Equal("Time remaining: 0:00 (host clock expired)", report.Lines[3]);
        Assert.Equal("Final result: White lost on time", report.Lines[4]);
    }
}
